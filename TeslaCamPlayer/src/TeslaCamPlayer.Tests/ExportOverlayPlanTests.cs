using System;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportOverlayPlanTests
{
    private static readonly DateTime ClipStart = new(2026, 7, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Plan_MinimapOnTilesAvailable_MinimapOnly()
    {
        var plan = Plan(includeMinimap: true, tilesAvailable: true, includeLocation: true);

        Assert.Equal(ExportMapOverlay.Minimap, plan.MapOverlay);
        Assert.False(plan.RenderLegacyLocation);
        Assert.True(plan.RenderMinimap);
    }

    [Fact]
    public void Plan_MinimapOnTilesUnavailable_LegacyBox()
    {
        var plan = Plan(includeMinimap: true, tilesAvailable: false, includeLocation: false);

        Assert.Equal(ExportMapOverlay.LegacyLocation, plan.MapOverlay);
        Assert.True(plan.RenderLegacyLocation);
        Assert.False(plan.RenderMinimap);
    }

    [Fact]
    public void Plan_MinimapOnTilesUnavailableAndFallbackOn_LegacyBox()
    {
        var plan = Plan(includeMinimap: true, tilesAvailable: false, includeLocation: true);

        Assert.Equal(ExportMapOverlay.LegacyLocation, plan.MapOverlay);
        Assert.True(plan.RenderLegacyLocation);
    }

    [Fact]
    public void Plan_MinimapOffLocationOn_LegacyBox()
    {
        var plan = Plan(includeMinimap: false, tilesAvailable: true, includeLocation: true);

        Assert.Equal(ExportMapOverlay.LegacyLocation, plan.MapOverlay);
    }

    [Fact]
    public void Plan_MinimapOffLocationOff_NoOverlay()
    {
        var plan = Plan(includeMinimap: false, tilesAvailable: true, includeLocation: false);

        Assert.Equal(ExportMapOverlay.None, plan.MapOverlay);
    }

    [Fact]
    public void Plan_MinimapOnHudOff_SeiStillResampled()
    {
        var plan = Plan(
            includeMinimap: true,
            tilesAvailable: true,
            includeLocation: false,
            includeSeiHud: false);

        Assert.True(plan.ResampleSei);
        Assert.False(plan.RenderSeiHud);
    }

    [Fact]
    public void Plan_NoFrontTelemetry_LegacyBox()
    {
        var plan = Plan(
            includeMinimap: true,
            tilesAvailable: true,
            includeLocation: false,
            hasFrontTelemetry: false);

        Assert.Equal(ExportMapOverlay.LegacyLocation, plan.MapOverlay);
        Assert.True(plan.RenderLegacyLocation);
        Assert.False(plan.ResampleSei);
    }

    [Fact]
    public void Plan_DisjointIntervals_RouteHistoryResets()
    {
        var intervals = new[]
        {
            Interval(0, 60),
            Interval(180, 240),
            Interval(300, 330)
        };

        var plan = Plan(intervals: intervals);

        Assert.Equal(new[] { 60d, 120d }, plan.RouteHistoryResetSeconds);
    }

    private static ExportOverlayPlan Plan(
        bool includeMinimap = true,
        bool tilesAvailable = true,
        bool includeLocation = true,
        bool includeSeiHud = true,
        bool hasFrontTelemetry = true,
        ExportInterval[] intervals = null)
        => ExportOverlayPlanner.Create(
            includeMinimap,
            tilesAvailable,
            includeLocation,
            includeSeiHud,
            hasFrontTelemetry,
            intervals ?? new[] { Interval(0, 60) });

    private static ExportInterval Interval(double startSeconds, double endSeconds)
        => new()
        {
            StartTimeUtc = ClipStart.AddSeconds(startSeconds),
            EndTimeUtc = ClipStart.AddSeconds(endSeconds)
        };
}
