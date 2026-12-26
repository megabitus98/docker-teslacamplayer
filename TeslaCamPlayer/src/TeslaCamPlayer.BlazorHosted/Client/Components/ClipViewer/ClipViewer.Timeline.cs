using System;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

public partial class ClipViewer
{
    private string GetCurrentScrubTime()
    {
        if (_clip == null)
        {
            return string.Empty;
        }

        var currentTime = _clip.StartDate.AddSeconds(_timelineValue);
        return currentTime.ToString(TimeFormats.TimePattern(TimeFormat));
    }

    private async Task TimelineSliderPointerDown()
    {
        _isScrubbing = true;
        _wasPlayingBeforeScrub = _isPlaying;
        await SetPlayingAsync(false);
    }

    private async Task TimelineSliderPointerUp()
    {
        _isScrubbing = false;
        var resume = _wasPlayingBeforeScrub && _timelineValue < _timelineMaxSeconds - 0.05; // at the end, play starts over
        _wasPlayingBeforeScrub = false;
        if (resume)
        {
            await SetPlayingAsync(true);
        }
    }

    /// <summary>
    /// Mouse, touch and keyboard all arrive here. The slider also echoes the values the player reports,
    /// which are no request to seek.
    /// </summary>
    private Task TimelineSliderChanged(double value)
        => value == _timelineValue ? Task.CompletedTask : SeekAsync(value);

    private async Task JumpToEventMarker()
    {
        if (_clip?.Event?.Timestamp == null)
        {
            return;
        }

        await SeekAsync((_clip.Event.Timestamp - _clip.StartDate).TotalSeconds - 5);
        await SetPlayingAsync(true);
    }
}
