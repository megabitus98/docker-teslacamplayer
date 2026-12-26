using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class EventVideoTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private static readonly DateTime Start = new(2026, 7, 26, 10, 0, 0);

    public void Dispose() => _directory.Dispose();

    [Fact]
    public void CamerasOfOneMinute_AreLinedUpAtTheirEnds()
    {
        // front, back, left and right of a real driving minute: verified against their telemetry frame numbers
        var offsets = CameraAlignment.StartOffsets([59.682, 60.182, 59.874, 60.188]);

        Assert.Equal([0.506, 0.006, 0.314, 0], offsets.Select(o => Math.Round(o, 3)));
    }

    [Fact]
    public void ATruncatedFile_StaysAtTheStart_AndDoesNotMoveTheOthers()
    {
        var offsets = CameraAlignment.StartOffsets([59.7, 60.0, 59.9, 12.0]);

        Assert.Equal([0.3, 0, 0.1, 0], offsets.Select(o => Math.Round(o, 3)));
    }

    [Theory]
    [InlineData(false, int.MaxValue, false, 0)] // the car's own layout
    [InlineData(true, int.MaxValue, false, 0)]
    [InlineData(false, 2, true, 7)] // re-muxed: several chunks with foreign data in between
    public async Task JoinedVideo_ContainsEveryFrameUnchanged(bool moovFirst, int framesPerChunk, bool co64, int gap)
    {
        string Write(string name, int seed, uint[] durations) => _directory.Write(name, SyntheticMp4.Build(
            Frames(seed, durations.Length), durations, framesPerChunk, moovFirst, co64, chunkGap: gap,
            syncSamples: [1, 3], compositionOffsets: Enumerable.Range(1, durations.Length).Select(i => (uint)(i * 100)).ToArray()));
        var first = Write("a.mp4", 1, [400, 500, 300]);
        var second = Write("b.mp4", 2, [400, 400, 400, 400]);

        var joined = await JoinAsync([(first, 0.05), (second, 0.2)], 0.4);

        var frames = joined.Table.Offsets.Select((offset, i) => joined.Bytes.AsSpan((int)offset, (int)joined.Table.Sizes[i]).ToArray());
        Assert.Equal(Frames(1, 3).Concat(Frames(2, 4)), frames);
        Assert.Equal([1u, 3u, 4u, 6u], joined.Table.SyncSamples); // seeking needs them
        Assert.Equal([100, 200, 300, 100, 200, 300, 400], joined.Table.CompositionOffsets);
    }

    [Fact]
    public async Task JoinedVideo_HasChunksOfAboutASecond_BecauseSafariStopsInLongOnes()
    {
        var file = Write("a.mp4", Enumerable.Repeat(278u, 100).ToArray()); // one chunk, as the car writes it

        var joined = await JoinAsync([(file, 0), (file, 2.78)], 5.56);

        var frames = joined.Table.Offsets.Select((offset, i) => joined.Bytes.AsSpan((int)offset, (int)joined.Table.Sizes[i]).ToArray());
        Assert.Equal(Frames(1, 100).Concat(Frames(1, 100)), frames);
        var table = joined.Bytes[(joined.Bytes.AsSpan().IndexOf("stsc"u8) + 8)..];
        for (var i = 0; i < BinaryPrimitives.ReadInt32BigEndian(table); i++)
            Assert.InRange(BinaryPrimitives.ReadInt32BigEndian(table.AsSpan(4 + i * 12 + 4)), 1, 60);
    }

    [Fact]
    public async Task JoinedVideo_StartsEveryFileAtItsPlace_AndHoldsTheFrameBeforeAHole()
    {
        var first = Write("a.mp4", [400, 500, 300]); // 0.12 s
        var second = Write("b.mp4", [400, 400], timescale: 20_000); // 0.04 s

        var joined = await JoinAsync([(first, 0.05), (second, 0.2)], 0.3);

        // 0.05 s late start shown on frame 1; frame 3 held until 0.2 s; last frame held until 0.3 s
        Assert.Equal([900u, 500u, 600u, 200u, 800u], joined.Table.Durations);
        Assert.Equal(3000, joined.Table.Durations.Sum(d => d));
    }

    [Fact]
    public async Task JoinedVideo_IsTrimmed_WhenTheIndexKnowsAShorterFile()
    {
        var first = Write("a.mp4", [400, 400, 400]);
        var second = Write("b.mp4", [400]);

        var joined = await JoinAsync([(first, 0), (second, 0.05)], 0.09);

        Assert.Equal(500, joined.Table.Durations.Take(3).Sum(d => d));
        Assert.Equal(900, joined.Table.Durations.Sum(d => d));
    }

    [Fact]
    public async Task Timeline_PutsAllCamerasOnOneClock_AndSkipsRecordingGaps()
    {
        var clip = new Clip(ClipType.Saved,
        [
            Segment(0, front: 59.5, back: 60.0),
            Segment(61, front: 60.0, back: 59.0),
            Segment(122, front: 30.0, back: null)
        ]) { DirectoryPath = _directory.FullPath };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 });
        var service = new EventVideoService(cache);

        var timeline = service.BuildTimeline(clip);

        Assert.Equal([0, 61, 122], timeline.Segments.Select(s => s.ClipStart));
        Assert.Equal([0, 60, 120], timeline.Segments.Select(s => s.Start));
        Assert.Equal(150, timeline.Length);
        Assert.Equal(0.5, timeline.Segments[0].Cameras["front"].Offset, 3);
        Assert.Equal(1, timeline.Segments[1].Cameras["back"].Offset, 3);
        Assert.Equal(["front"], timeline.Segments[2].Cameras.Keys);

        var front = await ReadAsync((await service.GetVideoAsync(clip, "front")).Parts);
        var back = await ReadAsync((await service.GetVideoAsync(clip, "back")).Parts);
        Assert.Equal(1_500_000, front.Table.Durations.Sum(d => d));
        Assert.Equal(1_500_000, back.Table.Durations.Sum(d => d)); // same length although its last minute is missing
        Assert.Null(await service.GetVideoAsync(clip, "left-pillar"));
    }

    [Fact]
    public async Task AnUnreadableFile_LeavesTheRestPlayable()
    {
        var clip = new Clip(ClipType.Saved, [Segment(0, 60, 60), Segment(61, 60, 60)]) { DirectoryPath = _directory.FullPath };
        await File.WriteAllBytesAsync(clip.Segments[0].CameraFront.FilePath, new byte[100]);
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 });

        var front = await ReadAsync((await new EventVideoService(cache).GetVideoAsync(clip, "front")).Parts);

        Assert.Equal(2, front.Table.Sizes.Length);
        Assert.Equal(1_200_000, front.Table.Durations.Sum(d => d));
    }

    [Fact]
    public async Task AnOddFirstFile_IsTheOneThatIsLeftOut()
    {
        var odd = SyntheticMp4.Build([new byte[10], new byte[10], new byte[10]]);
        odd[odd.AsSpan().IndexOf("avc1"u8) + 28] = 2; // another picture width
        var files = new[] { odd, SyntheticMp4.Build([new byte[11], new byte[11]]), SyntheticMp4.Build([new byte[12], new byte[12]]) };
        var clip = new Clip(ClipType.Saved, files.Select((content, i) => new ClipVideoSegment
        {
            StartDate = Start.AddMinutes(i),
            EndDate = Start.AddMinutes(i + 1),
            CameraFront = new VideoFile { FilePath = _directory.Write($"{i}.mp4", content), Duration = TimeSpan.FromSeconds(0.06) }
        }).ToArray());
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 16 });

        var video = await new EventVideoService(cache).GetVideoAsync(clip, "front");

        Assert.Equal(["1.mp4", "2.mp4"], video.Parts.Where(part => part.FilePath != null).Select(part => Path.GetFileName(part.FilePath)));
    }

    [Fact]
    public async Task AFileThatCannotBeReadForAMoment_IsTriedAgain()
    {
        var clip = new Clip(ClipType.Saved, [Segment(0, 60, 60), Segment(61, 60, 60)]) { DirectoryPath = _directory.FullPath };
        var path = clip.Segments[1].CameraFront.FilePath;
        File.Move(path, path + ".away");
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 });
        var service = new EventVideoService(cache);
        var without = await service.GetVideoAsync(clip, "front");
        File.Move(path + ".away", path);

        // The browser has the header of the first answer: it stays valid as long as the event is open.
        Assert.False(without.IsComplete);
        Assert.Same(without, await service.GetVideoAsync(clip, "front"));

        var openedAgain = new Clip(ClipType.Saved, clip.Segments) { DirectoryPath = clip.DirectoryPath };
        var video = await service.GetVideoAsync(openedAgain, "front");
        Assert.True(video.IsComplete);
        Assert.Equal(4, (await ReadAsync(video.Parts)).Table.Sizes.Length);
        Assert.Same(video, await service.GetVideoAsync(openedAgain, "front"));
    }

    [Fact]
    public async Task ACameraWithoutAnyReadableFile_IsTriedAgainByTheNextRequest()
    {
        var clip = new Clip(ClipType.Saved, [Segment(0, 60, 60)]) { DirectoryPath = _directory.FullPath };
        var path = clip.Segments[0].CameraFront.FilePath;
        File.Move(path, path + ".away");
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 });
        var service = new EventVideoService(cache);

        Assert.Null(await service.GetVideoAsync(clip, "front"));
        File.Move(path + ".away", path);
        Assert.NotNull(await service.GetVideoAsync(clip, "front"));
    }

    [Fact]
    public async Task AnAbandonedRequest_StopsReading_AndDoesNotSpoilTheVideoForTheNextOne()
    {
        var clip = new Clip(ClipType.Saved, [Segment(0, 60, 60)]) { DirectoryPath = _directory.FullPath };
        using var cache = new MemoryCache(new MemoryCacheOptions { SizeLimit = 8 });
        var service = new EventVideoService(cache);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.GetVideoAsync(clip, "front", new CancellationToken(canceled: true)));

        Assert.NotNull(await service.GetVideoAsync(clip, "front"));
    }

    private ClipVideoSegment Segment(int second, double front, double? back)
    {
        VideoFile Video(string camera, double seconds)
        {
            var half = (uint)Math.Round(seconds * 5_000);
            var path = Write($"{second}-{camera}.mp4", [half, half]);
            return new VideoFile { FilePath = path, Url = path, Duration = TimeSpan.FromSeconds(seconds) };
        }

        return new ClipVideoSegment
        {
            StartDate = Start.AddSeconds(second),
            EndDate = Start.AddSeconds(second + front),
            CameraFront = Video("front", front),
            CameraBack = back is { } seconds ? Video("back", seconds) : null
        };
    }

    private string Write(string name, uint[] durations, uint timescale = SyntheticMp4.Timescale)
        => _directory.Write(name, SyntheticMp4.Build(Frames(1, durations.Length), durations, timescale: timescale));

    // Every frame has its own length and content, so a mix-up shows.
    private static byte[][] Frames(int seed, int count)
        => Enumerable.Range(0, count).Select(i => Enumerable.Repeat((byte)(seed * 40 + i), 10 + i).ToArray()).ToArray();

    private async Task<(byte[] Bytes, Mp4SampleTable Table)> JoinAsync((string Path, double Start)[] files, double total)
    {
        var inputs = new List<Mp4Concatenator.Input>();
        foreach (var (path, start) in files)
            inputs.Add(new Mp4Concatenator.Input(await Mp4SampleTable.ReadAsync(path), start));
        return await ReadAsync(Mp4Concatenator.Build(inputs, total));
    }

    // Reads the virtual file like a browser does (whole, and once more from the middle) and parses it again.
    private async Task<(byte[] Bytes, Mp4SampleTable Table)> ReadAsync(IReadOnlyList<SegmentedFileStream.Part> parts)
    {
        await using var stream = new SegmentedFileStream(parts);
        var whole = new MemoryStream();
        await stream.CopyToAsync(whole);
        var bytes = whole.ToArray();
        Assert.Equal(stream.Length, bytes.Length);

        stream.Position = bytes.Length / 2;
        var tail = new MemoryStream();
        await stream.CopyToAsync(tail);
        Assert.Equal(bytes[(bytes.Length / 2)..], tail.ToArray());

        return (bytes, await Mp4SampleTable.ReadAsync(_directory.Write("joined.mp4", bytes)));
    }
}
