using System;
using System.Linq;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>
/// Picture, overlays and cameras are separate streams that only stay together because they count the same frames.
/// </summary>
public class ExportTimingTests
{
    // Chunk durations that actually occur: whole frames, awkward fractions, and many small pieces.
    public static TheoryData<double[]> ChunkSets => new()
    {
        new[] { 10.0, 10.0, 15.0 },
        new[] { 8.117, 8.117, 8.117 },
        new[] { 25.41, 25.41, 25.41 },
        Enumerable.Repeat(60.01, 11).ToArray(),
        Enumerable.Repeat(0.1, 25).ToArray(),
        new[] { 5.0, 0.01 }, // an interval that ends right after a minute starts
        new[] { 178.0 },
        new[] { 0.021 },
    };

    [Theory]
    [MemberData(nameof(ChunkSets))]
    public void NoChunkStartsMoreThanHalfAFrameFromItsTime(double[] chunks)
    {
        var frames = ExportTiming.ChunkFrames(chunks);

        for (var i = 0; i <= chunks.Length; i++)
        {
            var offBy = frames.Take(i).Sum() - chunks.Take(i).Sum() * ExportTiming.FrameRate;
            Assert.InRange(offBy, -0.501, 0.501);
        }
    }

    [Fact]
    public void ACameraWithOtherChunkBoundaries_HasTheSameLength()
    {
        // A camera that is missing for a minute gets other pieces than the rest.
        var whole = ExportTiming.ChunkFrames([60.01, 60.01, 60.01]);
        var pieces = ExportTiming.ChunkFrames([60.01, 20.005, 40.005, 60.01]);

        Assert.Equal(whole.Sum(), pieces.Sum());
        Assert.Equal(whole[0], pieces[0]);
        Assert.Equal(whole[2], pieces[3]);
    }

    [Fact]
    public void AChunkWithoutAWholeFrame_GetsNone()
        => Assert.Equal([150, 0], ExportTiming.ChunkFrames([5.0, 0.01]));

    [Theory]
    [MemberData(nameof(ChunkSets))]
    public void OverlayIsNeverShorterThanTheVideo(double[] chunks)
        => Assert.True(
            Math.Ceiling(ExportTiming.HudDurationSeconds(chunks.Sum()) * ExportTiming.FrameRate) >= ExportTiming.ChunkFrames(chunks).Sum(),
            "shortest=1 would cut the export");
}
