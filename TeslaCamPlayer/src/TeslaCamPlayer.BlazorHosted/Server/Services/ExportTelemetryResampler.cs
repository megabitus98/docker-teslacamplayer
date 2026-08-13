using System;
using System.Collections.Generic;
using System.Linq;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public static class ExportTelemetryResampler
{
    public static List<HudTelemetryFrame> Resample(
        IReadOnlyList<(
            double outputSeconds,
            SeiMetadata message,
            double? routeSeconds,
            bool routeDiscontinuity)> timeline,
        double targetFrameRate,
        double expectedDurationSeconds)
    {
        var result = new List<HudTelemetryFrame>();
        if (timeline == null || timeline.Count == 0 || targetFrameRate <= 0)
        {
            return result;
        }

        var ordered = timeline
            .Select((entry, index) => (
                entry.outputSeconds,
                entry.message,
                entry.routeSeconds,
                entry.routeDiscontinuity,
                index))
            .OrderBy(entry => entry.outputSeconds)
            .ThenBy(entry => entry.index)
            .ToArray();
        var frameCount = Math.Max(
            1,
            (int)Math.Ceiling(expectedDurationSeconds * targetFrameRate));
        var frameDuration = 1.0 / targetFrameRate;
        var timelineIndex = -1;
        var pendingDiscontinuity = false;

        for (var frameIndex = 0; frameIndex < frameCount; frameIndex++)
        {
            var targetTime = frameIndex * frameDuration;
            while (timelineIndex + 1 < ordered.Length &&
                   ordered[timelineIndex + 1].outputSeconds <= targetTime + 1e-9)
            {
                timelineIndex++;
                pendingDiscontinuity |= ordered[timelineIndex].routeDiscontinuity;
            }

            if (timelineIndex < 0)
            {
                result.Add(new HudTelemetryFrame(null));
                continue;
            }

            var selected = ordered[timelineIndex];
            var emitDiscontinuity = selected.message != null && pendingDiscontinuity;
            result.Add(new HudTelemetryFrame(
                selected.message,
                selected.routeSeconds,
                emitDiscontinuity));
            if (emitDiscontinuity)
            {
                pendingDiscontinuity = false;
            }
        }

        return result;
    }
}
