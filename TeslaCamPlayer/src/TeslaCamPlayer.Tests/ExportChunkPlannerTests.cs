using System;
using System.Collections.Generic;
using System.Linq;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportChunkPlannerTests
{
    private static readonly DateTime ClipStart = new(2026, 7, 25, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ShorterCamera_StartsLateByTheDifference_AndHoldsItsFirstFrame()
    {
        var clip = OneSegment(front: 60, back: 59.4);

        var front = Assert.Single(Build(clip, Cameras.Front, (0, 60)));
        var back = Assert.Single(Build(clip, Cameras.Back, (0, 60)));

        AssertChunk(front, start: 0, duration: 60, hold: 0);
        AssertChunk(back, start: 0, duration: 60, hold: 0.6);
    }

    [Fact]
    public void FrontCameraStartingLate_HoldsItsFirstFrame_LikeInThePlayer()
    {
        var clip = OneSegment(front: 59.4, back: 60);

        AssertChunk(Assert.Single(Build(clip, Cameras.Back, (0, 60))), start: 0, duration: 60, hold: 0);
        AssertChunk(Assert.Single(Build(clip, Cameras.Front, (0, 60))), start: 0, duration: 60, hold: 0.6);
    }

    [Fact]
    public void IntervalStartingInsideTheSegment_ShiftsTheSeekInsteadOfHolding()
    {
        var back = Assert.Single(Build(OneSegment(front: 60, back: 59.4), Cameras.Back, (20, 30)));

        AssertChunk(back, start: 19.4, duration: 10, hold: 0);
    }

    [Fact]
    public void IntervalStartingInsideTheLateStart_HoldsOnlyWhatIsLeftOfIt()
    {
        var back = Assert.Single(Build(OneSegment(front: 60, back: 59.4), Cameras.Back, (0.2, 10)));

        AssertChunk(back, start: 0, duration: 9.8, hold: 0.4);
    }

    [Fact]
    public void IntervalEndingBeforeTheCameraStarted_HoldsTheFirstFrameThroughout()
    {
        var back = Assert.Single(Build(OneSegment(front: 60, back: 59.4), Cameras.Back, (0, 0.3)));

        AssertChunk(back, start: 0, duration: 0.3, hold: 0.3);
    }

    [Fact]
    public void DamagedFile_StaysStartAligned_AndGoesBlackWhereItStops()
    {
        var chunks = Build(OneSegment(front: 60, back: 20), Cameras.Back, (0, 60));

        Assert.Equal(2, chunks.Count);
        AssertChunk(chunks[0], start: 0, duration: 20, hold: 0);
        Assert.True(chunks[1].IsFiller);
        Assert.Equal(40, chunks[1].Duration, 3);
    }

    [Fact]
    public void DamagedFile_IsBlackWhenTheIntervalStartsAfterItsEnd()
    {
        var chunk = Assert.Single(Build(OneSegment(front: 60, back: 20), Cameras.Back, (30, 40)));

        Assert.True(chunk.IsFiller);
        Assert.Equal(10, chunk.Duration, 3);
    }

    [Fact]
    public void SegmentWithoutFrontCamera_AlignsToTheSegmentLength()
    {
        var segment = new ClipVideoSegment
        {
            StartDate = ClipStart,
            EndDate = ClipStart.AddSeconds(60),
            CameraBack = File(Cameras.Back, 60),
            CameraLeftRepeater = File(Cameras.LeftRepeater, 59.5)
        };

        var left = Assert.Single(Build(ClipOf(segment), Cameras.LeftRepeater, (0, 60)));

        AssertChunk(left, start: 0, duration: 60, hold: 0.5);
    }

    [Fact]
    public void FileOfUnknownLength_StaysStartAligned()
    {
        var back = Assert.Single(Build(OneSegment(front: 60, back: 0, end: 60), Cameras.Back, (5, 15)));

        AssertChunk(back, start: 5, duration: 10, hold: 0);
    }

    [Fact]
    public void TheSecondBetweenTwoMinutes_HoldsTheLastPicture_ALongerHoleIsBlack()
    {
        var clip = ClipOf(
            Segment(0, end: 60.2, front: 60.2, back: 59.4),
            Segment(61, end: 121, front: 60, back: 60),
            Segment(124, end: 184, front: 60, back: 60));

        foreach (var camera in new[] { Cameras.Front, Cameras.Back })
        {
            var chunks = Build(clip, camera, (0, 184));

            Assert.Equal(new[] { 61d, 60, 3, 60 }, Durations(chunks));
            Assert.Equal(new[] { false, false, true, false }, chunks.Select(c => c.IsFiller));
        }
    }

    [Fact]
    public void IntervalStartingBetweenTwoMinutes_StartsWithTheLastPicture()
    {
        var clip = ClipOf(
            Segment(0, end: 60.2, front: 60.2, back: 59.4),
            Segment(61, end: 121, front: 60, back: 60));

        var chunks = Build(clip, Cameras.Back, (60.5, 70));

        Assert.Equal(new[] { 0.5, 9 }, Durations(chunks));
        AssertChunk(chunks[0], start: 59.3, duration: 0.5, hold: 0);
    }

    [Fact]
    public void FrontCameraLongerThanTheSegment_KeepsItsLastFootage_UpToTheNextSegment()
    {
        // The segment length comes from the back camera, which started 0.6 s late.
        var clip = ClipOf(
            Segment(0, end: 59.4, front: 60, back: 59.4),
            Segment(61, end: 121, front: 60, back: 60));
        var crowded = ClipOf(
            Segment(0, end: 59.4, front: 60, back: 59.4),
            Segment(59.7, end: 119.7, front: 60, back: 60));

        Assert.Equal(new[] { 61d, 60 }, Durations(Build(clip, Cameras.Front, (0, 121))));
        Assert.Equal(new[] { 59.7, 60 }, Durations(Build(crowded, Cameras.Front, (0, 119.7))));
    }

    [Fact]
    public void EveryCameraGetsTheSameTimeline_AcrossSeamsIntervalsAndMissingFiles()
    {
        var clip = ClipOf(
            Segment(0, end: 60.2, front: 59.7, back: 60.2, left: 59.9),
            Segment(61, end: 120.9, front: 59.9, back: 59.9),
            Segment(122, end: 181.3, front: 59.6, back: 59.3, left: 59.4));
        (double, double)[] intervals = { (30, 90), (100, 130) };

        var front = Build(clip, Cameras.Front, intervals);

        Assert.Equal(90, front.Sum(c => c.Duration), 3);
        foreach (var camera in new[] { Cameras.Back, Cameras.LeftRepeater, Cameras.Cabin })
        {
            Assert.Equal(Durations(front), Durations(Build(clip, camera, intervals)));
        }
    }

    [Fact]
    public void MinutesThatOverlap_KeepAllTheirFootage()
    {
        // File names have whole seconds, so a 60.2 s minute can run past the name of the next one.
        var clip = ClipOf(Segment(0, end: 60.2, front: 60.2, back: 60.2), Segment(60, end: 120, front: 60, back: 60));

        Assert.Equal(new[] { 60.2, 60 }, Durations(Build(clip, Cameras.Front, (0, 120))));
        Assert.Equal(Durations(Build(clip, Cameras.Front, (0, 120))), Durations(Build(clip, Cameras.Back, (0, 120))));
    }

    [Fact]
    public void CellFilter_CountsFrames_HoldsTheFirstOneOfALateCamera_AndFillsUpAShortFile()
    {
        var late = ExportChunkPlanner.CellFilter(new ExportChunk("/a.mp4", 0, 60, 0, 0, HoldSeconds: 0.506), 1800, "[2:v]", 960, 540, ",drawtext=x");
        var filler = ExportChunkPlanner.CellFilter(new ExportChunk(null, 0, 1.5, 0, null), 45, "", 960, 540, "");

        Assert.StartsWith("[2:v]scale=960:540:", late);
        Assert.Contains("decrease,drawtext=x,pad=960:540:", late); // the label sits in the picture, not on the bars
        Assert.EndsWith(",fps=30:start_time=0,tpad=start_mode=clone:start_duration=0.506:stop_mode=clone:stop=-1,trim=end_frame=1800,setpts=PTS-STARTPTS", late);
        Assert.Equal("color=c=black:size=960x540:rate=30,setsar=1,format=yuv420p,trim=end_frame=45", filler);
    }

    [Fact]
    public void JoinFilter_PutsEveryCameraOnTheSameFrameGrid_WhateverItsNumberOfChunks()
    {
        Assert.Equal("[a]settb=1/30,setpts=N", ExportChunkPlanner.JoinFilter(["[a]"]));
        Assert.Equal("[a][b]concat=n=2:v=1:a=0,settb=1/30,setpts=N", ExportChunkPlanner.JoinFilter(["[a]", "[b]"]));
    }

    private static List<ExportChunk> Build(Clip clip, Cameras camera, params (double Start, double End)[] intervals)
        => ExportChunkPlanner.Build(
            clip,
            intervals.Select(i => new ExportInterval
            {
                StartTimeUtc = ClipStart.AddSeconds(i.Start),
                EndTimeUtc = ClipStart.AddSeconds(i.End)
            }).ToList(),
            camera);

    private static void AssertChunk(ExportChunk chunk, double start, double duration, double hold)
    {
        Assert.False(chunk.IsFiller);
        Assert.Equal(start, chunk.Start, 3);
        Assert.Equal(duration, chunk.Duration, 3);
        Assert.Equal(hold, chunk.HoldSeconds, 3);
    }

    private static double[] Durations(IEnumerable<ExportChunk> chunks)
        => chunks.Select(c => Math.Round(c.Duration, 3)).ToArray();

    private static Clip OneSegment(double front, double back, double? end = null)
        => ClipOf(Segment(0, end ?? Math.Max(front, back), front, back));

    private static Clip ClipOf(params ClipVideoSegment[] segments) => new(ClipType.Saved, segments);

    private static ClipVideoSegment Segment(double start, double end, double front, double back, double? left = null)
        => new()
        {
            StartDate = ClipStart.AddSeconds(start),
            EndDate = ClipStart.AddSeconds(end),
            CameraFront = File(Cameras.Front, front),
            CameraBack = File(Cameras.Back, back),
            CameraLeftRepeater = left is { } seconds ? File(Cameras.LeftRepeater, seconds) : null
        };

    private static VideoFile File(Cameras camera, double seconds)
        => new() { FilePath = $"/media/{camera}.mp4", Camera = camera, Duration = TimeSpan.FromSeconds(seconds) };
}
