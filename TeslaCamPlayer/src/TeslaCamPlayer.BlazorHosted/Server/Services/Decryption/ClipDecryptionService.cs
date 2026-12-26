using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;

/// <summary>
/// Decrypts encrypted TeslaCam clips on demand into a plaintext cache that mirrors the source tree,
/// so the rest of the app (ffprobe, serving, export) works on ordinary MP4s. Fetches FEKs in one
/// batch per event and decrypts locally.
/// </summary>
public sealed partial class ClipDecryptionService : IClipDecryptionService
{
    private readonly ISettingsProvider _settingsProvider;
    private readonly ITeslaKeyService _keyService;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _eventLocks = new(StringComparer.OrdinalIgnoreCase);

    public ClipDecryptionService(ISettingsProvider settingsProvider, ITeslaKeyService keyService)
    {
        _settingsProvider = settingsProvider;
        _keyService = keyService;
    }

    // The names of the files in the cache, finished or not. The clean-up deletes nothing else, so only clips
    // with the names the car gives them are decrypted.
    [GeneratedRegex(@"^20\d{2}-\d{2}-\d{2}_\d{2}-\d{2}-\d{2}-\w+\.mp4(\.tmp-[0-9a-f]{32})?$")]
    internal static partial Regex CachedFileName();

    /// <summary>
    /// Tells a decrypted copy in the cache folder from a recording with the same name: the cache may lie among the
    /// clips, or in a folder with a backup of them. A copy belongs to an encrypted clip and is not encrypted itself.
    /// </summary>
    internal static bool IsDecryptedCopy(string path, string cacheRoot, string clipsRoot)
    {
        if (!path.EndsWith(".mp4"))
            return true; // unfinished, with a name that only this app uses

        var original = Path.Combine(clipsRoot, Path.GetRelativePath(cacheRoot, path));
        var isOfEncryptedClip = File.Exists(original)
            ? EcryptfsDecryptor.IsEncryptedFile(original)
            : original.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains("EncryptedClips"); // deleted since
        return isOfEncryptedClip && !EcryptfsDecryptor.IsEncryptedFile(path);
    }

    private string CacheRoot => Path.GetFullPath(_settingsProvider.Settings.DecryptedCachePath);
    private string ClipsRoot => Path.GetFullPath(_settingsProvider.Settings.ClipsRootPath);

    public bool IsCachePath(string fullPath)
        => PathSafety.IsUnder(CacheRoot, fullPath);

    public string GetCachePathFor(string sourcePath)
    {
        var root = ClipsRoot;
        var full = Path.GetFullPath(sourcePath);
        var rel = Path.GetRelativePath(root, full);
        return Path.GetFullPath(Path.Combine(CacheRoot, rel));
    }

    public void RemoveCachedEvent(string eventDir)
    {
        var cachedEvent = GetCachePathFor(eventDir);
        if (!IsCachePath(cachedEvent) || PathSafety.AreEqual(cachedEvent, eventDir) || !Directory.Exists(cachedEvent))
            return;

        try
        {
            // Only the copies: the cache may be a folder with a backup of the clips.
            foreach (var file in Directory.GetFiles(cachedEvent))
            {
                if (CachedFileName().IsMatch(Path.GetFileName(file)) && !EcryptfsDecryptor.IsEncryptedFile(file))
                    File.Delete(file);
            }

            if (!Directory.EnumerateFileSystemEntries(cachedEvent).Any())
                Directory.Delete(cachedEvent);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Failed to delete the decrypted copies in {Path}", cachedEvent);
        }
    }

    public async Task<DecryptEventResult> EnsureEventDecryptedAsync(string eventDir, CancellationToken cancellationToken = default)
    {
        var decryptedBySource = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new List<FekError>();

        if (!Directory.Exists(eventDir))
            return new DecryptEventResult(DecryptStatus.NothingToDecrypt, decryptedBySource, errors);

        // Parse headers once; classify each cloud-keyed encrypted clip as cached or needs-decrypt.
        var pending = new List<(string Source, EncryptedHeader Header, string Cache)>();
        foreach (var file in Directory.EnumerateFiles(eventDir, "*.mp4"))
        {
            if (!CachedFileName().IsMatch(Path.GetFileName(file)) || !EcryptfsDecryptor.IsEncryptedFile(file))
                continue;

            EncryptedHeader header;
            try
            {
                header = EcryptfsDecryptor.ReadHeader(file);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to parse encrypted header for {Path}", file);
                errors.Add(new FekError(file, $"The file cannot be read: {ex.Message}"));
                continue;
            }

            if (!header.HasCloudKey)
            {
                errors.Add(new FekError(file, "A clip without an account key can only be read inside the vehicle."));
                continue;
            }

            var cachePath = GetCachePathFor(file);
            if (IsCachedValid(cachePath, header.PlaintextSize))
            {
                TouchAccessTime(cachePath);
                decryptedBySource[file] = cachePath;
            }
            else
            {
                pending.Add((file, header, cachePath));
            }
        }

        if (pending.Count == 0)
        {
            return new DecryptEventResult(
                errors.Count > 0 ? DecryptStatus.PartialErrors
                    : decryptedBySource.Count > 0 ? DecryptStatus.Success : DecryptStatus.NothingToDecrypt,
                decryptedBySource,
                errors);
        }

        var gate = _eventLocks.GetOrAdd(Path.GetFullPath(eventDir), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // Re-check under the lock: a concurrent request may have decrypted these already.
            var toDecrypt = pending.Where(p => !IsCachedValid(p.Cache, p.Header.PlaintextSize)).ToList();
            foreach (var already in pending.Where(p => IsCachedValid(p.Cache, p.Header.PlaintextSize)))
            {
                TouchAccessTime(already.Cache);
                decryptedBySource[already.Source] = already.Cache;
            }

            if (toDecrypt.Count > 0)
            {
                var requests = toDecrypt.Select(p => new FekRequest(p.Source, p.Header)).ToList();
                var batch = await _keyService.FetchFeksAsync(requests, cancellationToken);
                errors.AddRange(batch.Errors);

                foreach (var (source, header, cache) in toDecrypt)
                {
                    if (!batch.Keys.TryGetValue(source, out var fek))
                    {
                        if (batch.Errors.All(e => e.Id != source))
                            errors.Add(new FekError(source, "No key returned."));
                        continue;
                    }

                    try
                    {
                        DecryptToCache(source, fek, cache);
                        decryptedBySource[source] = cache;
                    }
                    catch (Exception ex)
                    {
                        Log.Error(ex, "Failed to decrypt {Source}", source);
                        errors.Add(new FekError(source, ex.Message));
                    }
                }
            }
        }
        finally
        {
            gate.Release();
        }

        var status = errors.Count == 0 ? DecryptStatus.Success : DecryptStatus.PartialErrors;
        return new DecryptEventResult(status, decryptedBySource, errors);
    }

    private static void DecryptToCache(string source, byte[] fek, string cachePath)
    {
        // The same folder under another name, or a backup of it
        if (EcryptfsDecryptor.IsEncryptedFile(cachePath))
            throw new IOException($"The decrypted cache holds a recording with the same name: {cachePath}. Choose another folder in the settings.");

        var dir = Path.GetDirectoryName(cachePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var tmp = cachePath + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            EcryptfsDecryptor.DecryptFile(source, fek, tmp);
            File.Move(tmp, cachePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
                TryDelete(tmp);
        }
    }

    private static bool IsCachedValid(string cachePath, ulong plaintextSize)
    {
        try
        {
            var info = new FileInfo(cachePath);
            return info.Exists && info.Length == (long)plaintextSize;
        }
        catch
        {
            return false;
        }
    }

    private static void TouchAccessTime(string path)
    {
        try
        {
            File.SetLastAccessTimeUtc(path, DateTime.UtcNow);
        }
        catch
        {
            // best-effort LRU hint; ignore failures
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch
        {
            // ignore
        }
    }
}
