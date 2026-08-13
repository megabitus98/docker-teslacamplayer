using Microsoft.JSInterop;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

public partial class ClipViewer
{
    private SeiHud _seiHudRef;
    private SeiMinimap _seiMinimapRef;
    private bool _showSeiHud = true;
    private bool _showMinimap = true;
    private bool _minimapDiscontinuityPending = true;
    private bool _seiMetadataAvailable = false;
    private IJSObjectReference _seiParserModule;
    private string _currentSeiHandle;
    private string _currentSeiVideoPath;
    private Dictionary<string, string> _seiCache = new();
    private Task _seiInitTask = Task.CompletedTask;

    private async Task InitializeSeiParsingAsync()
    {
        if (_seiParserModule != null)
        {
            return;
        }

        try
        {
            _seiParserModule = await JsRuntime.InvokeAsync<IJSObjectReference>(
                "import", "./js/dashcam/sei-parser-interop.js?v=0.6.0");

            Console.WriteLine("SEI parsing initialized successfully");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SEI parsing initialization failed: {ex.Message}");
        }
    }

    private async Task ParseVideoSeiMetadataAsync(string videoFilePath)
    {
        if (!string.Equals(videoFilePath, _currentSeiVideoPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await ClearSeiHudAsync();

        if (string.IsNullOrEmpty(videoFilePath))
        {
            return;
        }

        await _seiInitTask;

        if (!string.Equals(videoFilePath, _currentSeiVideoPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_seiParserModule == null)
        {
            return;
        }

        // Check cache first
        if (_seiCache.TryGetValue(videoFilePath, out var cached))
        {
            if (!string.IsNullOrEmpty(cached))
            {
                if (!string.Equals(videoFilePath, _currentSeiVideoPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _currentSeiHandle = cached;
                _seiMetadataAvailable = true;
                await InvokeAsync(StateHasChanged);
            }
            return;
        }

        try
        {
            // Fetches the server-parsed SEI telemetry JSON for this video (/Api/SeiData)
            var result = await _seiParserModule.InvokeAsync<string>(
                "parseVideoSeiFromUrl", videoFilePath);

            if (!string.IsNullOrEmpty(result))
            {
                if (!string.Equals(videoFilePath, _currentSeiVideoPath, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }

                _currentSeiHandle = result;
                _seiCache[videoFilePath] = result;
                _seiMetadataAvailable = true;
                await InvokeAsync(StateHasChanged);

                Console.WriteLine($"SEI metadata parsed successfully for {videoFilePath}");
            }
            else
            {
                Console.WriteLine($"No SEI metadata found in {videoFilePath}");
                _seiMetadataAvailable = false;
                _seiCache[videoFilePath] = string.Empty;
                await InvokeAsync(StateHasChanged);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"SEI parsing failed for {videoFilePath}: {ex.Message}");
            _seiMetadataAvailable = false;
            _seiCache[videoFilePath] = string.Empty;
            await InvokeAsync(StateHasChanged);
        }
    }

    private async Task UpdateHudWithCurrentFrameAsync(double currentTimeSeconds)
    {
        if (string.IsNullOrEmpty(_currentSeiHandle) || (!_showSeiHud && !_showMinimap))
        {
            return;
        }

        try
        {
            // Get SEI data for current frame based on time
            var seiData = await _seiParserModule.InvokeAsync<object>(
                "getSeiForTime", _currentSeiHandle, currentTimeSeconds);

            if (seiData != null)
            {
                if (_showSeiHud && _seiHudRef != null)
                {
                    await _seiHudRef.UpdateSeiDataAsync(seiData);
                }

                if (_showMinimap && _seiMinimapRef != null && _clip != null && _currentSegment != null)
                {
                    var eventSeconds =
                        (_currentSegment.StartDate - _clip.StartDate).TotalSeconds +
                        currentTimeSeconds;
                    var discontinuity = _minimapDiscontinuityPending;
                    _minimapDiscontinuityPending = false;
                    await _seiMinimapRef.UpdateTelemetryAsync(
                        seiData,
                        eventSeconds,
                        discontinuity);
                }
            }
            else
            {
                _minimapDiscontinuityPending = true;
                if (_showSeiHud && _seiHudRef != null)
                {
                    await _seiHudRef.UpdateSeiDataAsync(null);
                }
                if (_showMinimap && _seiMinimapRef != null)
                {
                    await _seiMinimapRef.ClearTelemetryAsync();
                }
            }
        }
        catch { }
    }

    private Task ToggleSeiHud()
    {
        _showSeiHud = !_showSeiHud;
        StateHasChanged();
        return Task.CompletedTask;
    }

    private Task OnSeiHudVisibilityChanged(bool visible)
    {
        _showSeiHud = visible;
        StateHasChanged();
        return Task.CompletedTask;
    }

    private Task ToggleMinimap()
    {
        _showMinimap = !_showMinimap;
        if (_showMinimap)
        {
            _minimapDiscontinuityPending = true;
        }
        StateHasChanged();
        return Task.CompletedTask;
    }

    private async Task ClearSeiHudAsync()
    {
        _currentSeiHandle = null;
        _seiMetadataAvailable = false;
        _minimapDiscontinuityPending = true;

        if (_seiHudRef != null)
        {
            await _seiHudRef.UpdateSeiDataAsync(null);
        }

        if (_seiMinimapRef != null)
        {
            await _seiMinimapRef.ClearTelemetryAsync();
        }

        await InvokeAsync(StateHasChanged);
    }
}
