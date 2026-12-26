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

    [Theory]
    [InlineData(true, false, true)] // the box shows where the car is, also without the HUD
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    public void Plan_MinimapOff_TelemetryIsReadForWhatShowsIt(bool includeLocation, bool includeSeiHud, bool resampled)
        => Assert.Equal(resampled, Plan(includeMinimap: false, includeLocation: includeLocation, includeSeiHud: includeSeiHud).ResampleSei);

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

    [Fact]
    public void HudFilter_CutsTheStackedRegionsAndPlacesEachOne()
    {
        var filter = ExportOverlayPlanner.HudFilter(
            "ts",
            hudInputIndex: 8,
            HudFrameStream.ParseRegions("700,0,520,65 4,842,192,207"),
            "hud_overlay");

        Assert.Equal(
            ";[8:v]fps=30,setpts=N/(30*TB),split=2[hud_0][hud_1]" +
            ";[hud_0]crop=520:65:0:0[hud_part_0];[ts][hud_part_0]overlay=700:0:shortest=1:format=rgb[hud_on_0]" +
            ";[hud_1]crop=192:207:0:65[hud_part_1];[hud_on_0][hud_part_1]overlay=4:842:shortest=1:format=rgb[hud_overlay]",
            filter);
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
