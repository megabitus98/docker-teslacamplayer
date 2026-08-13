using System;
using System.Collections.Generic;
using System.Linq;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public static class ExportTelemetryResampler
{
    public static List<SeiMetadata> Resample(
        IReadOnlyList<(double timeSeconds, SeiMetadata message)> timeline,
        double targetFrameRate,
        double expectedDurationSeconds)
    {
        var result = new List<SeiMetadata>();
        if (timeline == null || timeline.Count == 0 || targetFrameRate <= 0)
        {
            return result;
        }

        var ordered = timeline
            .Select((entry, index) => (entry.timeSeconds, entry.message, index))
            .OrderBy(entry => entry.timeSeconds)
            .ThenBy(entry => entry.index)
            .ToArray();
        var frameCount = Math.Max(
            1,
            (int)Math.Ceiling(expectedDurationSeconds * targetFrameRate));
        var frameDuration = 1.0 / targetFrameRate;
        var timelineIndex = -1;

        for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            var targetTime = frameIndex * frameDuration;
            while (timelineIndex + 1 < ordered.Length &&
                   ordered[timelineIndex + 1].timeSeconds <= targetTime + 1e-9)
            {
                timelineIndex++;
            }

            result.Add(timelineIndex >= 0 ? ordered[timelineIndex].message : null);
        }

        return result;
    }
}
