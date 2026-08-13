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
        var timeline = new List<(double timeSeconds, SeiMetadata message)>
        {
            (0, null),
            (1, first),
            (2, null),
            (3, second)
        };

        var frames = ExportTelemetryResampler.Resample(timeline, 1, 4);

        Assert.Equal(4, frames.Count);
        Assert.Null(frames[0]);
        Assert.Same(first, frames[1]);
        Assert.Null(frames[2]);
        Assert.Same(second, frames[3]);
    }

    [Fact]
    public void Resample_DoesNotBackfillFutureTelemetryBeforeFirstSample()
    {
        var first = Point(10);
        var frames = ExportTelemetryResampler.Resample(
            new List<(double timeSeconds, SeiMetadata message)> { (1, first) },
            1,
            3);

        Assert.Null(frames[0]);
        Assert.Same(first, frames[1]);
        Assert.Same(first, frames[2]);
    }

    private static SeiMetadata Point(double speed)
        => new() { VehicleSpeedMps = (float)speed };
}
