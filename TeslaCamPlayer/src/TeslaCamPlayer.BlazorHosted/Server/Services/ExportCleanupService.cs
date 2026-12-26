using System.Text.RegularExpressions;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public partial class ExportCleanupService : PeriodicFileCleanupService
{
    private readonly ISettingsProvider _settingsProvider;

    // The names ExportService gives. The folder can hold anything else of the user, and that is not ours to delete.
    [GeneratedRegex(@"^[0-9a-f]{32}(\.part)?\.(mp4|mov)$")]
    private static partial Regex ExportName();

    [GeneratedRegex(@"^[0-9a-f]{32}(\.part\.(mp4|mov)|_hud_frames)$")]
    private static partial Regex UnfinishedExportName();

    public ExportCleanupService(ISettingsProvider settingsProvider)
        : base(TimeSpan.FromHours(1), "Export cleanup failed")
    {
        _settingsProvider = settingsProvider;

        var retentionHours = _settingsProvider.Settings.ExportRetentionHours;
        if (retentionHours <= 0)
        {
            Log.Information("Export cleanup disabled; ExportRetentionHours is {Hours}.", retentionHours);
        }
        else
        {
            Log.Information("Export cleanup retention set to {Hours} hour(s).", retentionHours);
        }
    }

    /// <summary>Takes away what a server that stopped during an export has left. No export runs yet at this point.</summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var exportDir = _settingsProvider.Settings.ExportRootPath;
        try
        {
            if (Directory.Exists(exportDir))
            {
                foreach (var entry in new DirectoryInfo(exportDir).EnumerateFileSystemInfos().Where(e => UnfinishedExportName().IsMatch(e.Name)))
                {
                    if (entry is DirectoryInfo folder) folder.Delete(recursive: true);
                    else entry.Delete();
                    Log.Information("Deleted unfinished export: {Path}", entry.FullName);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Removing unfinished exports in {Path} failed", exportDir);
        }

        return base.StartAsync(cancellationToken);
    }

    protected override void CleanupOnce()
    {
        var settings = _settingsProvider.Settings;
        var exportDir = settings.ExportRootPath;
        if (string.IsNullOrWhiteSpace(exportDir)) return;
        if (!Directory.Exists(exportDir)) return;

        var retentionHours = settings.ExportRetentionHours;
        if (retentionHours <= 0) return;

        var now = DateTime.UtcNow;
        var keepFor = TimeSpan.FromHours(Math.Max(1, retentionHours));
        foreach (var file in Directory.EnumerateFiles(exportDir).Where(f => ExportName().IsMatch(Path.GetFileName(f))))
        {
            try
            {
                var info = new FileInfo(file);
                var age = now - info.LastWriteTimeUtc;
                if (age > keepFor)
                {
                    info.Delete();
                    Log.Information("Deleted old export: {Path}", file);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Failed to delete export {Path}", file);
            }
        }
    }
}
