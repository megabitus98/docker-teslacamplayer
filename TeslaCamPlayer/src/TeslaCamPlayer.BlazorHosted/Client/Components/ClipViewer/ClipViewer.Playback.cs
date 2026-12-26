using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.JSInterop;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

/// <summary>
/// The videos themselves are driven by event-player.js: keeping six of them in step takes decisions every
/// frame, which cannot wait for a round trip through .NET. This side sends commands and shows the state.
/// </summary>
public partial class ClipViewer
{
    private readonly TaskCompletionSource<IJSObjectReference> _player = new();
    private double _playbackSpeed = 1.0;
    private MudBlazor.MudMenu _speedMenu;

    private async Task CreatePlayerAsync()
    {
        try
        {
            var module = await JsRuntime.InvokeAsync<IJSObjectReference>("import", "./js/dashcam/event-player.js?v=1.0.0");
            _player.TrySetResult(await module.InvokeAsync<IJSObjectReference>("createEventPlayer", _gridElement, _objRef));
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Player initialization failed: {ex.Message}");
            _player.TrySetResult(null);
        }
    }

    private async Task CallPlayerAsync(string method, params object[] arguments)
    {
        var player = await _player.Task;
        if (player == null)
        {
            return;
        }

        try
        {
            await player.InvokeVoidAsync(method, arguments);
        }
        catch (JSException ex)
        {
            Console.WriteLine($"Player call {method} failed: {ex.Message}");
        }
    }

    /// <summary>Called by the player about five times a second, and right away when something changes.</summary>
    [JSInvokable]
    public void OnPlayerState(double clipSeconds, double segmentStartSeconds, bool isPlaying, bool isBuffering)
    {
        if (_clip == null)
        {
            return;
        }

        var (wasPlaying, wasBuffering, lastSegment) = (_isPlaying, _isBuffering, _currentSegment);
        _isBuffering = isBuffering;
        _currentSegment = _clip.Segments.MinBy(s =>
            Math.Abs((s.StartDate - _clip.StartDate).TotalSeconds - segmentStartSeconds)) ?? _currentSegment;

        // While the user drags the slider, the slider leads and the player follows.
        if (!_isScrubbing)
        {
            _isPlaying = isPlaying;
            _timelineValue = Math.Clamp(clipSeconds, 0, _timelineMaxSeconds);
        }

        // Mostly it is only the slider that moves. Drawing the buttons as well took a sixth of the time of a browser without JIT compiler.
        if (!IsExportMode && _timelinePart != null && (wasPlaying, wasBuffering, lastSegment) == (_isPlaying, _isBuffering, _currentSegment))
            _timelinePart.Render();
        else
            StateHasChanged();
    }

    private Task SetPlaybackSpeedAsync(double speed)
    {
        // Not AutoClose: on a touch screen that closes the menu before the click, which then hits the video below
        _speedMenu?.CloseMenu();
        _playbackSpeed = speed;
        return CallPlayerAsync("setRate", speed);
    }

    public bool IsPlaying => _isPlaying;

    public Task SetPlayingAsync(bool play)
    {
        _isPlaying = play;
        return CallPlayerAsync(play ? "play" : "pause");
    }

    private Task PlayPauseClicked()
        => SetPlayingAsync(!_isPlaying);

    private Task SkipBackwardTenSeconds()
        => SeekAsync(_timelineValue - 10);

    private Task SkipForwardTenSeconds()
        => SeekAsync(_timelineValue + 10);

    private Task SeekAsync(double timelineSeconds)
    {
        _timelineValue = Math.Clamp(timelineSeconds, 0, _timelineMaxSeconds);
        return CallPlayerAsync("seek", _timelineValue);
    }

    /// <summary>Only cameras that can be seen are loaded and played, so fullscreen costs one stream instead of six.</summary>
    private Task UpdateVisibleCamerasAsync(Tile? onlyTile = null)
    {
        var visible = _tiles
            .Where(t => onlyTile.HasValue ? t.Tile == onlyTile : t.IsEnabled(CameraFilter))
            .Select(t => t.DataCamera)
            .ToArray();
        return CallPlayerAsync("setVisible", new object[] { visible });
    }
}
