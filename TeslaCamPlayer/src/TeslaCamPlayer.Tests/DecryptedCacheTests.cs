using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>The folder with decrypted copies: the app may only ever delete what it wrote there itself.</summary>
public sealed class DecryptedCacheTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly Settings _settings;
    private readonly FakeKeys _keys = new();
    private readonly ClipDecryptionService _service;

    public DecryptedCacheTests()
    {
        _settings = new Settings
        {
            ClipsRootPath = Path.Combine(_directory.FullPath, "media"),
            DecryptedCachePath = Path.Combine(_directory.FullPath, "cache"),
            DecryptedCacheMaxGb = 1
        };
        _service = new ClipDecryptionService(new FakeSettingsProvider(_settings), _keys);
    }

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task CleanUp_RemovesTheOldestCopiesOnly_AndNoOtherFile()
    {
        var foreign = new[] { "clips.db", "holiday.mov", "backup/wedding.mp4", "backup/2024-01-01_10-00-00-front.mp4.zip" }
            .Select(name => Big("cache/" + name, daysOld: 900)).ToList();
        var oldest = Big("cache/EncryptedClips/SavedClips/2024-01-01_10-10-00/2024-01-01_10-00-00-front.mp4", daysOld: 30);
        var unfinished = Big($"cache/EncryptedClips/SavedClips/2024-01-01_10-10-00/2024-01-01_10-00-00-back.mp4.tmp-{Guid.NewGuid():N}", daysOld: 20);
        var latest = Big("cache/EncryptedClips/SavedClips/2024-01-01_10-10-00/2024-01-01_10-01-00-front.mp4", daysOld: 1);

        await CleanUpAsync();

        Assert.All(foreign, file => Assert.True(File.Exists(file), file));
        Assert.False(File.Exists(oldest));
        Assert.False(File.Exists(unfinished));
        Assert.True(File.Exists(latest));
    }

    [Theory]
    [InlineData("media")] // the clips folder itself
    [InlineData("")] // a folder that contains it
    public async Task CleanUp_NeverRunsOverTheClipsFolder(string cache)
    {
        _settings.DecryptedCachePath = Path.Combine(_directory.FullPath, cache);
        var recordings = Enumerable.Range(0, 3) // decrypted by hand, so they look like copies
            .Select(minute => Big($"media/EncryptedClips/SavedClips/2024-01-01_10-10-00/2024-01-01_10-0{minute}-00-front.mp4", daysOld: 900)).ToList();

        await CleanUpAsync();

        Assert.All(recordings, file => Assert.True(File.Exists(file), file));
    }

    [Fact]
    public async Task CleanUp_WorksForACacheInsideTheClipsFolder()
    {
        _settings.DecryptedCachePath = Path.Combine(_settings.ClipsRootPath, "decrypted");
        var recording = Big("media/SavedClips/2024-01-01_10-10-00/2024-01-01_10-00-00-front.mp4", daysOld: 900);
        var copies = Enumerable.Range(0, 2)
            .Select(minute => Big($"media/decrypted/EncryptedClips/SavedClips/2024-01-01_10-10-00/2024-01-01_10-0{minute}-00-front.mp4", daysOld: 30 - minute)).ToList();

        await CleanUpAsync();

        Assert.True(File.Exists(recording));
        Assert.Equal([false, true], copies.Select(File.Exists));
    }

    [Theory]
    [InlineData("media/SavedClips", "")] // inside the clips folder, where recordings have the names of copies
    [InlineData("backup", "SavedClips/")] // a folder with a backup of the clips, some of them deleted in the library
    public async Task CleanUp_TellsRecordingsFromCopies(string cache, string folder)
    {
        _settings.DecryptedCachePath = Path.Combine(_directory.FullPath, cache);
        Write("media/SavedClips/2024-01-01_10-10-00/2024-01-01_10-00-00-front.mp4", [1]);
        var recordings = Enumerable.Range(0, 3)
            .Select(minute => Big($"{cache}/{folder}2024-01-01_10-10-00/2024-01-01_10-0{minute}-00-front.mp4", daysOld: 900)).ToList();
        recordings.Add(Write($"{cache}/EncryptedClips/SavedClips/2024-01-02_10-10-00/2024-01-02_10-00-00-front.mp4", FakeKeys.Encrypt([1, 2, 3])));
        File.SetLastAccessTimeUtc(recordings[^1], DateTime.UtcNow.AddDays(-900));

        Encrypted("EncryptedClips/SavedClips/2026-07-01_10-10-00");
        var copy = Big($"{cache}/EncryptedClips/SavedClips/2026-07-01_10-10-00/2026-07-01_10-00-00-front.mp4", daysOld: 30);
        var copyOfDeletedEvent = Big($"{cache}/EncryptedClips/SavedClips/2026-07-02_10-10-00/2026-07-02_10-00-00-front.mp4", daysOld: 20);
        var latest = Big($"{cache}/EncryptedClips/SavedClips/2026-07-03_10-10-00/2026-07-03_10-00-00-front.mp4", daysOld: 1);

        await CleanUpAsync();

        Assert.All(recordings, file => Assert.True(File.Exists(file), file));
        Assert.Equal([false, false, true], new[] { copy, copyOfDeletedEvent, latest }.Select(File.Exists));
    }

    [Fact]
    public async Task CleanUp_DoesNotFollowLinksOutOfTheCache()
    {
        var recordings = Enumerable.Range(0, 3) // decrypted by hand, so they look like copies
            .Select(minute => Big($"media/EncryptedClips/SavedClips/2024-01-01_10-10-00/2024-01-01_10-0{minute}-00-front.mp4", daysOld: 900)).ToList();
        Directory.CreateDirectory(_settings.DecryptedCachePath);
        Directory.CreateSymbolicLink(Path.Combine(_settings.DecryptedCachePath, "teslacam"), _settings.ClipsRootPath);

        await CleanUpAsync();

        Assert.All(recordings, file => Assert.True(File.Exists(file), file));
    }

    [Theory]
    [InlineData("media")] // the clips folder itself, as when it is mounted under two names
    [InlineData("backup")]
    public async Task AnEncryptedRecording_IsNeverReplacedByItsCopy(string cache)
    {
        _settings.DecryptedCachePath = Path.Combine(_directory.FullPath, cache);
        const string folder = "EncryptedClips/SavedClips/2026-07-01_10-10-00";
        var recording = Write($"{cache}/{folder}/2026-07-01_10-00-00-front.mp4", FakeKeys.Encrypt([1, 2, 3]));
        var before = File.ReadAllBytes(recording);

        var result = await _service.EnsureEventDecryptedAsync(cache == "media" ? Path.GetDirectoryName(recording) : Encrypted(folder));

        Assert.Contains(recording, Assert.Single(result.Errors).Message);
        Assert.Equal(before, File.ReadAllBytes(recording));
        Assert.Equal([recording], Directory.GetFiles(Path.GetDirectoryName(recording)!));
    }

    [Fact]
    public async Task ADeletedEvent_LosesItsDecryptedCopies_AndNoOtherEventDoes()
    {
        var deleted = Encrypted("EncryptedClips/SavedClips/2026-07-01_10-10-00");
        var kept = Encrypted("EncryptedClips/SavedClips/2026-07-02_10-10-00");
        var deletedCopy = Assert.Single((await _service.EnsureEventDecryptedAsync(deleted)).DecryptedBySource).Value;
        var keptCopy = Assert.Single((await _service.EnsureEventDecryptedAsync(kept)).DecryptedBySource).Value;
        var backup = Write("cache/EncryptedClips/SavedClips/2026-07-03_10-10-00/2026-07-03_10-00-00-front.mp4", FakeKeys.Encrypt([1, 2, 3]));

        _service.RemoveCachedEvent(Encrypted("EncryptedClips/SavedClips/2026-07-03_10-10-00"));
        _service.RemoveCachedEvent(deleted);
        _service.RemoveCachedEvent(Path.Combine(_settings.ClipsRootPath, "SavedClips", "never-decrypted"));

        Assert.False(Directory.Exists(Path.GetDirectoryName(deletedCopy)));
        Assert.True(File.Exists(keptCopy));
        Assert.True(File.Exists(backup));
        Assert.True(Directory.Exists(deleted)); // the recording itself is the caller's business
    }

    [Theory]
    [InlineData("media", "media")] // everything in the cache
    [InlineData("media", "elsewhere/2026-07-01_10-10-00")] // not in the clips folder
    [InlineData("media/SavedClips", "media/SavedClips/2026-07-01_10-10-00")] // cache = clips folder: the copy is the recording
    public void RemoveCachedEvent_TouchesNothingElse(string clipsAndCache, string eventDir)
    {
        _settings.ClipsRootPath = Path.Combine(_directory.FullPath, clipsAndCache);
        if (clipsAndCache != "media")
            _settings.DecryptedCachePath = _settings.ClipsRootPath;
        var file = Write("cache/SavedClips/2026-07-01_10-10-00/2026-07-01_10-00-00-front.mp4", [1]);
        var recording = Write("media/SavedClips/2026-07-01_10-10-00/2026-07-01_10-00-00-front.mp4", [1]);
        var outside = Write("elsewhere/2026-07-01_10-10-00/2026-07-01_10-00-00-front.mp4", [1]);

        _service.RemoveCachedEvent(Path.Combine(_directory.FullPath, eventDir));

        Assert.All([file, recording, outside], path => Assert.True(File.Exists(path), path));
    }

    private string Write(string name, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(_directory.FullPath, name))!);
        return _directory.Write(name, content);
    }

    private string Encrypted(string folder)
    {
        var file = Write($"media/{folder}/{Path.GetFileName(folder)[..10]}_10-00-00-front.mp4", FakeKeys.Encrypt([1, 2, 3]));
        return Path.GetDirectoryName(file);
    }

    // Sparse, so that it costs no disk space
    private string Big(string name, int daysOld)
    {
        var path = Write(name, [1]);
        using (var stream = File.OpenWrite(path))
            stream.SetLength(700L * 1024 * 1024);
        File.SetLastAccessTimeUtc(path, DateTime.UtcNow.AddDays(-daysOld));
        return path;
    }

    private async Task CleanUpAsync()
    {
        using var service = new DecryptedCacheCleanupService(new FakeSettingsProvider(_settings));
        await service.StartAsync(CancellationToken.None); // the first run ends before the first wait
        await service.StopAsync(CancellationToken.None);
    }
}

/// <summary>Files encrypted as the car does it, with the key where only this fake finds it.</summary>
internal sealed class FakeKeys : ITeslaKeyService
{
    public Func<FekRequest, FekError?> Refuse { get; set; } = _ => null;

    public List<string> Asked { get; } = [];

    public Task<FekBatchResult> FetchFeksAsync(IReadOnlyList<FekRequest> requests, CancellationToken cancellationToken = default)
    {
        Asked.AddRange(requests.Select(r => r.Id));
        var errors = requests.Select(Refuse).OfType<FekError>().ToList();
        return Task.FromResult(new FekBatchResult(
            requests.Where(r => errors.All(e => e.Id != r.Id)).ToDictionary(r => r.Id, r => r.Header.WrappedKey[12..28]), errors));
    }

    public static byte[] Encrypt(byte[] plain, bool cloudKey = true)
    {
        var key = RandomNumberGenerator.GetBytes(16);
        var header = new byte[EcryptfsDecryptor.HeaderSize];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(header, (ulong)plain.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12), 0x3C81B7F5);
        if (cloudKey)
        {
            header[EcryptfsDecryptor.PageSize + 4] = 0x04;
            key.CopyTo(header, EcryptfsDecryptor.PageSize + 4 + 65 + 17 + 8 + 12);
        }

        using var aes = Aes.Create();
        aes.Key = key;
        var file = new List<byte>(header);
        for (var page = 0; page * EcryptfsDecryptor.PageSize < plain.Length; page++)
        {
            var block = new byte[EcryptfsDecryptor.PageSize];
            var start = page * EcryptfsDecryptor.PageSize;
            plain.AsSpan(start, Math.Min(block.Length, plain.Length - start)).CopyTo(block);
            var seed = new byte[32];
            MD5.HashData(key).CopyTo(seed, 0);
            System.Text.Encoding.ASCII.GetBytes(page.ToString()).CopyTo(seed, 16);
            file.AddRange(aes.EncryptCbc(block, MD5.HashData(seed), PaddingMode.None));
        }

        return [.. file];
    }
}
