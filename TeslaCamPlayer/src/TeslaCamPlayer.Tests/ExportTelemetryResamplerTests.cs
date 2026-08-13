using System.Collections.Generic;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportTelemetryResamplerTests
{
    [Fact]
    public void Resample_PreservesLeadingAndInteriorTelemetryGaps()
    {
        var first = Point(10);
        var second = Point(20);
        var timeline = new List<(
            double outputSeconds,
            SeiMetadata message,
            double? routeSeconds,
            bool routeDiscontinuity)>
        {
            (0, null, null, true),
            (1, first, 101, false),
            (2, null, null, true),
            (3, second, 103, false)
        };

        var frames = ExportTelemetryResampler.Resample(timeline, 1, 4);

        Assert.Equal(4, frames.Count);
        Assert.Null(frames[0].Telemetry);
        Assert.Same(first, frames[1].Telemetry);
        Assert.Null(frames[2].Telemetry);
        Assert.Same(second, frames[3].Telemetry);
        Assert.True(frames[1].RouteDiscontinuity);
        Assert.True(frames[3].RouteDiscontinuity);
    }

    [Fact]
    public void Resample_DoesNotBackfillFutureTelemetryBeforeFirstSample()
    {
        var first = Point(10);
        var frames = ExportTelemetryResampler.Resample(
            new List<(
                double outputSeconds,
                SeiMetadata message,
                double? routeSeconds,
                bool routeDiscontinuity)>
            {
                (1, first, 51, true)
            },
            1,
            3);

        Assert.Null(frames[0].Telemetry);
        Assert.Same(first, frames[1].Telemetry);
        Assert.Same(first, frames[2].Telemetry);
    }

    [Fact]
    public void Resample_CarriesOriginalEventSeconds()
    {
        var first = Point(10);
        var second = Point(20);
        var frames = ExportTelemetryResampler.Resample(
            new List<(
                double outputSeconds,
                SeiMetadata message,
                double? routeSeconds,
                bool routeDiscontinuity)>
            {
                (0, first, 120, true),
                (1, second, 121, false)
            },
            targetFrameRate: 1,
            expectedDurationSeconds: 2);

        Assert.Equal(120d, frames[0].RouteSeconds);
        Assert.True(frames[0].RouteDiscontinuity);
        Assert.Equal(121d, frames[1].RouteSeconds);
        Assert.False(frames[1].RouteDiscontinuity);
    }

    [Fact]
    public void Resample_DiscontinuityIsEmittedOnlyOnFirstValidFrame()
    {
        var point = Point(10);
        var frames = ExportTelemetryResampler.Resample(
            new List<(
                double outputSeconds,
                SeiMetadata message,
                double? routeSeconds,
                bool routeDiscontinuity)>
            {
                (0, point, 300, true)
            },
            targetFrameRate: 2,
            expectedDurationSeconds: 1);

        Assert.True(frames[0].RouteDiscontinuity);
        Assert.False(frames[1].RouteDiscontinuity);
    }

    private static SeiMetadata Point(double speed)
        => new() { VehicleSpeedMps = (float)speed };
}
