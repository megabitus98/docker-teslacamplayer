using System;
using System.Collections.Generic;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public enum ExportMapOverlay
{
    None,
    LegacyLocation,
    Minimap
}

public sealed record ExportOverlayPlan(
    ExportMapOverlay MapOverlay,
    bool RenderSeiHud,
    bool ResampleSei,
    IReadOnlyList<double> RouteHistoryResetSeconds)
{
    public bool RenderMinimap => MapOverlay == ExportMapOverlay.Minimap;
    public bool RenderLegacyLocation => MapOverlay == ExportMapOverlay.LegacyLocation;
}

public static class ExportOverlayPlanner
{
    public static ExportOverlayPlan Create(
        bool includeMinimap,
        bool tilesAvailable,
        bool includeLocationOverlay,
        bool includeSeiHud,
        bool hasFrontTelemetry,
        IReadOnlyList<ExportInterval> intervals)
    {
        var mapOverlay = SelectMapOverlay(
            includeMinimap,
            tilesAvailable,
            includeLocationOverlay,
            hasFrontTelemetry);

        var resampleSei = hasFrontTelemetry &&
                          (includeSeiHud || mapOverlay == ExportMapOverlay.Minimap);

        return new ExportOverlayPlan(
            mapOverlay,
            includeSeiHud,
            resampleSei,
            GetRouteHistoryResetSeconds(intervals));
    }

    private static ExportMapOverlay SelectMapOverlay(
        bool includeMinimap,
        bool tilesAvailable,
        bool includeLocationOverlay,
        bool hasFrontTelemetry)
    {
        if (includeMinimap)
        {
            if (tilesAvailable && hasFrontTelemetry)
            {
                return ExportMapOverlay.Minimap;
            }

            // A requested minimap always degrades to the legacy location box.
            // IncludeLocationOverlay controls the normal, non-minimap mode; it
            // is not permission to leave a failed minimap request blank.
            return ExportMapOverlay.LegacyLocation;
        }

        return includeLocationOverlay
            ? ExportMapOverlay.LegacyLocation
            : ExportMapOverlay.None;
    }

    private static IReadOnlyList<double> GetRouteHistoryResetSeconds(
        IReadOnlyList<ExportInterval> intervals)
    {
        if (intervals == null || intervals.Count < 2)
        {
            return Array.Empty<double>();
        }

        var resets = new List<double>(intervals.Count - 1);
        var outputSeconds = 0d;

        for (var index = 0; index < intervals.Count; index++)
        {
            if (index > 0)
            {
                resets.Add(outputSeconds);
            }

            outputSeconds += Math.Max(0d, intervals[index]?.DurationSeconds ?? 0d);
        }

        return resets;
    }
}
