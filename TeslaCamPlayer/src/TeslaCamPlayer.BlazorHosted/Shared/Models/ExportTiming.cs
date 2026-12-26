using System;
using System.Collections.Generic;
using System.Linq;

namespace TeslaCamPlayer.BlazorHosted.Shared.Models;

/// <summary>
/// Frame-grid arithmetic for the export pipeline. ffmpeg emits whole frames, and rounding every chunk by itself
/// adds up: after ten one-minute chunks the overlays were 0.2 s away from the picture. So all cameras and the
/// overlays share one grid, on which only the running position is rounded.
/// </summary>
public static class ExportTiming
{
    public const int FrameRate = 30;

    /// <summary>Whole frames for every chunk, in output order. A chunk shorter than half a frame can get none.</summary>
    public static int[] ChunkFrames(IEnumerable<double> durations)
    {
        double elapsed = 0;
        var framesSoFar = 0;
        return durations.Select(duration =>
        {
            elapsed += duration;
            var frames = (int)Math.Round(elapsed * FrameRate) - framesSoFar;
            framesSoFar += frames;
            return frames;
        }).ToArray();
    }

    /// <summary>
    /// How long the overlay sequence must be for a video of <paramref name="outputSeconds"/>. The overlay is applied
    /// with shortest=1: if it came out shorter than the video, ffmpeg would cut the video and still exit 0.
    /// </summary>
    public static double HudDurationSeconds(double outputSeconds)
        => outputSeconds + 1d / FrameRate;
}
