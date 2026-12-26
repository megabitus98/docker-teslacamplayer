using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class SeiParserServiceTests : IDisposable
{
    // One frame per second: a one-minute file.
    private const int FrameCount = 60;

    private readonly TempDirectory _directory = new();
    private readonly SeiParserService _parser = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task Telemetry_EveryFrame_ReturnedInFrameOrderWithTimeline()
    {
        var path = WriteClip(_ => true);

        var telemetry = await _parser.ReadTelemetryAsync(path);

        Assert.Equal(Enumerable.Range(0, FrameCount).Select(Telemetry), telemetry.Frames);
        Assert.Equal(FrameCount, telemetry.Timeline.FrameCount);
        Assert.Equal(1_000, telemetry.Timeline.FrameStartsMs[1], 6);
    }

    // The car can drive off or park inside a file: telemetry stays with its own frame, the others have none.
    [Theory]
    [InlineData(40, FrameCount)]
    [InlineData(0, 5)]
    [InlineData(20, 40)]
    public async Task Telemetry_PartOfTheFile_StaysOnItsFrames(int firstFrame, int endFrame)
    {
        var path = WriteClip(frame => frame >= firstFrame && frame < endFrame);

        var telemetry = await _parser.ReadTelemetryAsync(path);

        Assert.Equal(
            Enumerable.Range(0, FrameCount).Select(frame => frame >= firstFrame && frame < endFrame ? Telemetry(frame) : null),
            telemetry.Frames);
        Assert.Equal(FrameCount, telemetry.Timeline.FrameCount);
    }

    [Fact]
    public async Task Telemetry_OfADroppedFrame_DoesNotShiftTheRest()
    {
        var dropped = new SeiMetadata { FrameSeqNo = 1 };
        var path = _directory.Write("front.mp4", SyntheticMp4.Build(
            Enumerable.Range(0, FrameCount)
                .Select(frame => SyntheticMp4.Frame(Telemetry(frame), droppedTelemetry: frame == 10 ? dropped : null))
                .ToArray(),
            samplesPerChunk: 7));

        var telemetry = await _parser.ReadTelemetryAsync(path);

        Assert.Equal(Enumerable.Range(0, FrameCount).Select(Telemetry), telemetry.Frames);
    }

    // Happens in real drives; without this the HUD would blink.
    [Fact]
    public async Task Telemetry_MissingInASingleFrame_KeepsTheLastValue()
    {
        var telemetry = await _parser.ReadTelemetryAsync(WriteClip(frame => frame is not (20 or 21) && frame < 50));

        Assert.Equal(Telemetry(19), telemetry.Frames[20]);
        Assert.Equal(Telemetry(19), telemetry.Frames[21]);
        Assert.Equal(Telemetry(22), telemetry.Frames[22]);
        Assert.Null(telemetry.Frames[50]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FiveSecondDrive_IsFoundWhereverItIs(bool unevenFrameRate)
    {
        // Uneven: 30 s at 1 fps, then 30 s at 10 fps. Probes spread by frame count would leave long gaps in the first half.
        var durations = Enumerable.Repeat(SyntheticMp4.Timescale, unevenFrameRate ? 30 : 60)
            .Concat(Enumerable.Repeat(SyntheticMp4.Timescale / 10, unevenFrameRate ? 300 : 0))
            .ToArray();
        for (var startSeconds = 0; startSeconds <= 55; startSeconds++)
        {
            long ticks = 0;
            var samples = durations.Select((duration, frame) =>
            {
                var seconds = ticks / SyntheticMp4.Timescale;
                ticks += duration;
                return SyntheticMp4.Frame(
                    seconds >= startSeconds && seconds < startSeconds + 5 ? Telemetry(frame) : null, sliceSize: 20);
            }).ToArray();

            var telemetry = await _parser.ReadTelemetryAsync(_directory.Write("front.mp4", SyntheticMp4.Build(samples, durations)));

            Assert.True(telemetry.Frames.Count > 0, $"Missed the drive that starts at {startSeconds} s");
        }
    }

    [Fact]
    public async Task ParkedClip_IsNotScanned()
    {
        // Only a scan of the whole file would find telemetry in a single frame that is not probed.
        var path = WriteClip(frame => frame == 1);

        var telemetry = await _parser.ReadTelemetryAsync(path);

        Assert.Empty(telemetry.Frames);
        Assert.Null(telemetry.Timeline);
    }

    [Fact]
    public async Task AFileThatIsCutOff_HasNoTelemetry()
    {
        var content = File.ReadAllBytes(WriteClip(_ => true));

        var telemetry = await _parser.ReadTelemetryAsync(_directory.Write("truncated.mp4", content[..(content.Length / 2)]));

        Assert.Empty(telemetry.Frames);
        Assert.Null(telemetry.Timeline);
    }

    [Fact]
    public async Task Cancelled_StopsReading()
    {
        var path = WriteClip(_ => true);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _parser.ReadTelemetryAsync(path, new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task MissingFile_Throws()
    {
        var path = Path.Combine(_directory.FullPath, "missing.mp4");

        await Assert.ThrowsAnyAsync<IOException>(() => _parser.ReadTelemetryAsync(path));
    }

    private string WriteClip(Func<int, bool> hasTelemetry)
        => _directory.Write("front.mp4", SyntheticMp4.Build(
            Enumerable.Range(0, FrameCount)
                .Select(frame => SyntheticMp4.Frame(hasTelemetry(frame) ? Telemetry(frame) : null, keyframe: frame % 18 == 0))
                .ToArray(),
            Enumerable.Repeat(SyntheticMp4.Timescale, FrameCount).ToArray()));

    // 65536 and 0.5 put runs of zero bytes into the payload, which need emulation prevention.
    private static SeiMetadata Telemetry(int frame) => new()
    {
        Version = 1,
        FrameSeqNo = (ulong)(65_536 + frame),
        LatitudeDeg = 0.5,
        LongitudeDeg = 26.1 + frame * 0.0001,
        HeadingDeg = 2
    };
}
