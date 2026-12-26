using System;
using MudBlazor;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using System.Collections.Generic;

namespace TeslaCamPlayer.BlazorHosted.Client.Pages;

public partial class Index
{
    private bool _isExportMode;
    private string _exportFormat = "mp4";
    private string _exportResolution = "original"; // or "1280x720", "1920x1080"
    private string _exportQuality = "medium";
    private bool _exportIncludeTimestamp = true;
    private bool _exportIncludeLabels = true;
    private bool _exportIncludeMinimap = true;
    private bool _exportIncludeMinimapCoordinates;
    private bool _exportIncludeLocation = true;
    private bool _exportIncludeSeiHud = true;
    private string _exportJobId;
    private ExportStatus _exportStatus;
    private bool _showExportPanel;

    private async Task HandleExportStatusAsync(ExportStatus status)
    {
        if (status == null)
            return;

        if (!string.Equals(status.JobId, _exportJobId, StringComparison.OrdinalIgnoreCase))
            return;

        _exportStatus = status;
        await InvokeAsync(StateHasChanged);

        if (status.State is ExportState.Completed or ExportState.Failed or ExportState.Canceled)
        {
            await StatusHubClient.UnsubscribeFromExportAsync(status.JobId);
        }
    }

    private async Task StopExportMonitoringAsync(bool requestRender = true)
    {
        var jobId = _exportJobId;
        if (!string.IsNullOrWhiteSpace(jobId))
        {
            try
            {
                await StatusHubClient.UnsubscribeFromExportAsync(jobId);
            }
            catch
            {
                // Ignore errors during cleanup
            }
        }

        _exportJobId = null;
        _exportStatus = null;
        if (requestRender)
        {
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task ToggleExportMode()
    {
        _isExportMode = !_isExportMode;
        if (!_isExportMode)
        {
            await StopExportMonitoringAsync();
            _showExportPanel = false;
        }
    }

    private void ToggleExportPanel() => _showExportPanel = !_showExportPanel;
    private async Task OpenExportDialog()
    {
        if (!_isExportMode || _activeClip == null)
            return;

        if (IsExportRunning)
        {
            await ShowExportProgressAsync();
            return;
        }

        var parameters = new DialogParameters
        {
            [nameof(ExportSettingsDialog.Format)] = _exportFormat,
            [nameof(ExportSettingsDialog.Resolution)] = _exportResolution,
            [nameof(ExportSettingsDialog.Quality)] = _exportQuality,
            [nameof(ExportSettingsDialog.IncludeTimestamp)] = _exportIncludeTimestamp,
            [nameof(ExportSettingsDialog.IncludeLabels)] = _exportIncludeLabels,
            [nameof(ExportSettingsDialog.IncludeMinimap)] = _exportIncludeMinimap,
            [nameof(ExportSettingsDialog.IncludeMinimapCoordinates)] = _exportIncludeMinimapCoordinates,
            [nameof(ExportSettingsDialog.IncludeLocation)] = _exportIncludeLocation,
            [nameof(ExportSettingsDialog.IncludeSeiHud)] = _exportIncludeSeiHud,
        };

        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Medium,
            FullWidth = true,
            CloseButton = true,
            DisableBackdropClick = false,
            CloseOnEscapeKey = true
        };

        var dlg = DialogService.Show<ExportSettingsDialog>("Export Settings", parameters, options);
        var result = await dlg.Result;
        if (result.Cancelled || result.Data is not ExportSettingsDialog.Result res)
            return;

        _exportFormat = res.Format;
        _exportResolution = res.Resolution;
        _exportQuality = res.Quality;
        _exportIncludeTimestamp = res.IncludeTimestamp;
        _exportIncludeLabels = res.IncludeLabels;
        _exportIncludeMinimap = res.IncludeMinimap;
        _exportIncludeMinimapCoordinates = res.IncludeMinimapCoordinates;
        _exportIncludeLocation = res.IncludeLocation;
        _exportIncludeSeiHud = res.IncludeSeiHud;

        await StartExport();
    }

    private bool IsExportRunning => !string.IsNullOrWhiteSpace(_exportJobId) && _exportStatus is { State: ExportState.Running or ExportState.Pending };

    private (int? w, int? h) ParseResolution()
    {
        if (_exportResolution == "original") return (null, null);
        var parts = _exportResolution.Split('x');
        if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
            return (w, h);
        return (null, null);
    }

    private async Task StartExport()
    {
        if (_activeClip == null) return;

        var intervals = _clipViewer.GetSelectedIntervals()
            .Where(i => i.EndUtc > i.StartUtc)
            .ToList();
        if (intervals.Count == 0)
            return;

        var (cams, cols) = _clipViewer.GetVisibleCamerasAndColumns();
        if (cams == null || cams.Count == 0)
        {
            await DialogService.ShowMessageBox("The export was not started", "There is no video of the selected cameras in this range.");
            return;
        }

        var (w, h) = ParseResolution();
        var clipPath = _activeClip.DirectoryPath;
        if (string.IsNullOrWhiteSpace(clipPath))
            return;

        var request = new ExportRequest
        {
            ClipDirectoryPath = clipPath,
            // First/last kept for the single-range wire contract; Intervals is what actually drives it.
            StartTimeUtc = intervals[0].StartUtc,
            EndTimeUtc = intervals[^1].EndUtc,
            Intervals = intervals
                .Select(i => new ExportInterval { StartTimeUtc = i.StartUtc, EndTimeUtc = i.EndUtc })
                .ToList(),
            OrderedCameras = cams.ToList(),
            GridColumns = cols,
            Format = _exportFormat,
            Width = w,
            Height = h,
            Quality = _exportQuality,
            IncludeTimestamp = _exportIncludeTimestamp,
            IncludeCameraLabels = _exportIncludeLabels,
            IncludeMinimap = _exportIncludeMinimap,
            IncludeMinimapCoordinates = _exportIncludeMinimap && _exportIncludeMinimapCoordinates,
            IncludeLocationOverlay = _exportIncludeLocation,
            IncludeSeiHud = _exportIncludeSeiHud
        };

        string jobId = null;
        string error = null;
        try
        {
            using var resp = await HttpClient.PostAsNewtonsoftJsonAsync("Api/StartExport", request);
            if (resp.IsSuccessStatusCode)
                jobId = (await resp.ReadFromNewtonsoftJsonAsync<Dictionary<string, string>>())?.GetValueOrDefault("jobId");
            else
                error = await resp.ReadErrorAsync();
        }
        catch (HttpRequestException)
        {
            error = "The server cannot be reached.";
        }

        if (error != null)
        {
            await DialogService.ShowMessageBox("The export was not started", error);
            return;
        }

        if (string.IsNullOrWhiteSpace(jobId))
            return;

        if (!string.IsNullOrWhiteSpace(_exportJobId) && !string.Equals(_exportJobId, jobId, StringComparison.OrdinalIgnoreCase))
        {
            await StatusHubClient.UnsubscribeFromExportAsync(_exportJobId);
        }

        _exportJobId = jobId;
        _exportStatus = new ExportStatus { JobId = jobId, State = ExportState.Pending };
        _ = StatusHubClient.SubscribeToExportAsync(jobId);
        await InvokeAsync(StateHasChanged);
        await ShowExportProgressAsync();
    }

    private async Task ShowExportProgressAsync()
    {
        if (string.IsNullOrWhiteSpace(_exportJobId))
            return;

        var parameters = new DialogParameters
        {
            [nameof(ExportProgressDialog.JobId)] = _exportJobId
        };

        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Small,
            FullWidth = true,
            DisableBackdropClick = false,
            CloseOnEscapeKey = true
        };

        var dlg = DialogService.Show<ExportProgressDialog>("Export Progress", parameters, options);
        await dlg.Result; // wait until user closes
    }

    private async Task OpenExportHistoryDialog()
    {
        var options = new DialogOptions
        {
            MaxWidth = MaxWidth.Large,
            FullWidth = true,
            CloseButton = true,
            DisableBackdropClick = false,
            CloseOnEscapeKey = true
        };

        var dlg = DialogService.Show<ExportHistoryDialog>("Export History", options);
        await OpenPickedEventAsync(await dlg.Result);
    }

    /// <summary>Opens the event that was picked in a dialog. When none was, the dialog did not return a path.</summary>
    private async Task OpenPickedEventAsync(DialogResult result)
    {
        if (result != null && !result.Canceled && result.Data is string eventPath && !string.IsNullOrWhiteSpace(eventPath))
        {
            try
            {
                await OpenEventAsync(eventPath);
            }
            catch (HttpRequestException)
            {
                Snackbar.Add("The server cannot be reached.", Severity.Error);
            }
        }
    }
}
