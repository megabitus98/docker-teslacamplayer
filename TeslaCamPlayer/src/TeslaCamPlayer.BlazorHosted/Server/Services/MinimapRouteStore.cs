using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>
/// Finished minimap routes next to the clip index, one small file per event, so that the videos of an event are
/// scanned once and not again after every restart. Purely an optimization: any failure means "scan again".
/// </summary>
public sealed class MinimapRouteStore
{
    // Raise when the route algorithm or the file format changes; older files are then ignored.
    private const string FormatVersion = "3";

    // A ten-minute drive takes ~50 KB, a parked event ~100 bytes. The oldest go first.
    public const int MaxRoutes = 4_000;

    private readonly ISettingsProvider _settingsProvider;

    public MinimapRouteStore(ISettingsProvider settingsProvider)
    {
        _settingsProvider = settingsProvider;
    }

    private string DirectoryPath => Path.Combine(
        Path.GetDirectoryName(_settingsProvider.Settings.CacheDatabasePath) is { Length: > 0 } databaseDirectory
            ? databaseDirectory
            : AppContext.BaseDirectory,
        "minimap-routes");

    /// <summary>The stored points, or null when there are none for this signature.</summary>
    public List<MinimapRoutePoint> TryLoad(string clipDirectoryPath, string signature)
    {
        try
        {
            var path = GetFilePath(clipDirectoryPath);
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new GZipStream(File.OpenRead(path), CompressionMode.Decompress);
            var stored = JsonSerializer.Deserialize<StoredRoute>(stream);
            return stored?.Signature == Hash(FormatVersion + signature) ? stored.Points : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not read the stored minimap route of {Path}", clipDirectoryPath);
            return null;
        }
    }

    public void Save(string clipDirectoryPath, string signature, List<MinimapRoutePoint> points)
    {
        try
        {
            var directory = Directory.CreateDirectory(DirectoryPath);
            var path = GetFilePath(clipDirectoryPath);
            var temporaryPath = path + ".tmp";
            using (var stream = new GZipStream(File.Create(temporaryPath), CompressionLevel.Fastest))
            {
                JsonSerializer.Serialize(stream, new StoredRoute(Hash(FormatVersion + signature), points));
            }

            File.Move(temporaryPath, path, overwrite: true);

            foreach (var file in directory.GetFiles().OrderByDescending(file => file.LastWriteTimeUtc).Skip(MaxRoutes))
            {
                file.Delete();
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not store the minimap route of {Path}", clipDirectoryPath);
        }
    }

    public void Remove(string clipDirectoryPath)
    {
        try
        {
            if (Directory.Exists(DirectoryPath))
            {
                File.Delete(GetFilePath(clipDirectoryPath));
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not remove the stored minimap route of {Path}", clipDirectoryPath);
        }
    }

    private string GetFilePath(string clipDirectoryPath)
        => Path.Combine(DirectoryPath, Hash(Path.GetFullPath(clipDirectoryPath)) + ".json.gz");

    private static string Hash(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)), 0, 16);

    private sealed record StoredRoute(string Signature, List<MinimapRoutePoint> Points);
}
