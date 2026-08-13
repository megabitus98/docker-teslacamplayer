using System.Collections.Generic;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportMinimapRouteTests
{
    [Fact]
    public void Build_DisjointInterval_MarksFirstPointAfterGap()
    {
        var frames = new List<SeiMetadata>
        {
            Point(44.4100, 26.1600, 90),
            Point(44.4101, 26.1601, 91),
            Point(44.4200, 26.1700, 110),
            Point(44.4201, 26.1701, 111)
        };

        var route = ExportMinimapRouteBuilder.Build(
            frames,
            frameRate: 1,
            routeHistoryResetSeconds: new[] { 2d },
            fallbackLocation: "Bulevardul Theodor Pallady, Sectorul 3");

        Assert.Equal(4, route.Points.Count);
        Assert.True(route.Points[0].BreakBefore);
        Assert.False(route.Points[1].BreakBefore);
        Assert.True(route.Points[2].BreakBefore);
        Assert.False(route.Points[3].BreakBefore);
        Assert.Equal(2d, route.Points[2].Seconds);
        Assert.Equal("Bulevardul Theodor Pallady, Sectorul 3", route.FallbackLocation);
    }

    [Fact]
    public void Build_NullTelemetryGap_MarksNextCoordinateAsNewSegment()
    {
        var frames = new List<SeiMetadata>
        {
            Point(44.4100, 26.1600, 90),
            null,
            Point(44.4102, 26.1602, 92)
        };

        var route = ExportMinimapRouteBuilder.Build(frames, 1, new double[0], "");

        Assert.Equal(2, route.Points.Count);
        Assert.True(route.Points[0].BreakBefore);
        Assert.True(route.Points[1].BreakBefore);
    }

    [Fact]
    public void Build_FinalUnsampledPointAfterGap_PreservesPendingBreak()
    {
        var frames = new List<SeiMetadata>();
        for (var index = 0; index < 10; index++)
        {
            frames.Add(index == 8
                ? null
                : Point(44.4100 + index * 0.000001, 26.1600, 90));
        }

        var route = ExportMinimapRouteBuilder.Build(frames, 30, new double[0], "");

        Assert.Equal(2, route.Points.Count);
        Assert.True(route.Points[^1].BreakBefore);
    }

    private static SeiMetadata Point(double latitude, double longitude, double heading)
        => new()
        {
            LatitudeDeg = latitude,
            LongitudeDeg = longitude,
            HeadingDeg = heading
        };
}
