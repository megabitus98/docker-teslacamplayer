using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Memory;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class MinimapRouteServiceTests
{
    [Fact]
    public async Task Route_OneMinuteSegments_StitchContiguously()
    {
        var start = new DateTime(2026, 6, 20, 14, 11, 15, DateTimeKind.Local);
        var first = CreateSegment(start, start.AddMinutes(1), "first-front.mp4");
        var second = CreateSegment(start.AddMinutes(1), start.AddMinutes(2), "second-front.mp4");
        var parser = new FakeSeiParserService
        {
            ["first-front.mp4"] = Telemetry(44.4000, 26.2000, 90, 5),
            ["second-front.mp4"] = Telemetry(44.4004, 26.2004, 91, 5)
        };
        var timing = new FakeMp4TimingService
        {
            ["first-front.mp4"] = Timeline(0, 15_000, 30_000, 45_000, 59_900),
            ["second-front.mp4"] = Timeline(0, 15_000, 30_000, 45_000, 59_900)
        };
        var service = CreateService(parser, timing);

        var result = await service.BuildRouteAsync(CreateClip(first, second));

        Assert.Contains(result.Points, point => Math.Abs(point.Seconds - 60) < 0.001);
        Assert.DoesNotContain(result.Points.Skip(1), point => point.BreakBefore);
        Assert.Equal(result.Points.OrderBy(point => point.Seconds).Select(point => point.Seconds), result.Points.Select(point => point.Seconds));
    }

    [Fact]
    public async Task Route_NormalTeslaFileSeam_DoesNotResetHistory()
    {
        var start = new DateTime(2026, 6, 20, 14, 11, 15, DateTimeKind.Local);
        var first = CreateSegment(start, start.AddSeconds(59.6), "first-front.mp4");
        var second = CreateSegment(start.AddSeconds(61), start.AddSeconds(120), "second-front.mp4");
        var parser = new FakeSeiParserService
        {
            ["first-front.mp4"] = Telemetry(44.4000, 26.2000, 90, 2),
            ["second-front.mp4"] = Telemetry(44.4001, 26.2001, 91, 2)
        };
        var timing = new FakeMp4TimingService
        {
            ["first-front.mp4"] = Timeline(0, 59_500),
            ["second-front.mp4"] = Timeline(0, 58_900)
        };

        var result = await CreateService(parser, timing)
            .BuildRouteAsync(CreateClip(first, second));

        Assert.DoesNotContain(result.Points.Skip(1), point => point.BreakBefore);
    }

    [Fact]
    public async Task Route_ActualMultiSecondGap_ResetsHistory()
    {
        var start = DateTime.UtcNow;
        var first = CreateSegment(start, start.AddSeconds(10), "first-front.mp4");
        var second = CreateSegment(start.AddSeconds(13), start.AddSeconds(20), "second-front.mp4");
        var parser = new FakeSeiParserService
        {
            ["first-front.mp4"] = Telemetry(44.4000, 26.2000, 90, 2),
            ["second-front.mp4"] = Telemetry(44.4001, 26.2001, 91, 2)
        };
        var timing = new FakeMp4TimingService
        {
            ["first-front.mp4"] = Timeline(0, 9_900),
            ["second-front.mp4"] = Timeline(0, 6_900)
        };

        var result = await CreateService(parser, timing)
            .BuildRouteAsync(CreateClip(first, second));

        Assert.True(result.Points.First(point => point.Seconds >= 13).BreakBefore);
    }

    [Fact]
    public async Task Route_MissingFrontSegment_SetsBreakBefore()
    {
        var start = DateTime.UtcNow;
        var first = CreateSegment(start, start.AddSeconds(1), "first.mp4");
        var missing = new ClipVideoSegment
        {
            StartDate = start.AddSeconds(1),
            EndDate = start.AddSeconds(2)
        };
        var third = CreateSegment(start.AddSeconds(2), start.AddSeconds(3), "third.mp4");
        var parser = new FakeSeiParserService
        {
            ["first.mp4"] = Telemetry(44.4, 26.2, 90, 2),
            ["third.mp4"] = Telemetry(44.4001, 26.2001, 90, 2)
        };
        var timing = new FakeMp4TimingService
        {
            ["first.mp4"] = Timeline(0, 900),
            ["third.mp4"] = Timeline(0, 900)
        };
        var service = CreateService(parser, timing);

        var result = await service.BuildRouteAsync(CreateClip(first, missing, third));

        var firstPointAfterGap = result.Points.First(point => point.Seconds >= 2);
        Assert.True(firstPointAfterGap.BreakBefore);
    }

    [Fact]
    public async Task Route_InvalidGps_IsRejected()
    {
        var start = DateTime.UtcNow;
        var segment = CreateSegment(start, start.AddSeconds(2), "front.mp4");
        var parser = new FakeSeiParserService
        {
            ["front.mp4"] =
            [
                Point(double.NaN, 26.2),
                Point(0, 0),
                Point(85.2, 26.2),
                Point(44.4, 181),
                Point(44.4, 26.2)
            ]
        };
        var timing = new FakeMp4TimingService
        {
            ["front.mp4"] = Timeline(0, 250, 500, 750, 1_000)
        };
        var service = CreateService(parser, timing);

        var result = await service.BuildRouteAsync(CreateClip(segment));

        var only = Assert.Single(result.Points);
        Assert.Equal(44.4, only.Latitude, 6);
        Assert.Equal(26.2, only.Longitude, 6);
    }

    [Fact]
    public async Task Route_GpsJump_SetsBreakBefore()
    {
        var start = DateTime.UtcNow;
        var segment = CreateSegment(start, start.AddSeconds(1), "front.mp4");
        var parser = new FakeSeiParserService
        {
            ["front.mp4"] =
            [
                Point(44.4, 26.2),
                Point(45.4, 27.2)
            ]
        };
        var timing = new FakeMp4TimingService
        {
            ["front.mp4"] = Timeline(0, 250)
        };
        var service = CreateService(parser, timing);

        var result = await service.BuildRouteAsync(CreateClip(segment));

        Assert.Equal(2, result.Points.Count);
        Assert.True(result.Points[1].BreakBefore);
    }

    [Fact]
    public async Task Cache_FrontFileLengthOrMtimeChange_Invalidates()
    {
        var tempDirectory = Path.Combine(Path.GetTempPath(), $"teslacam-minimap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDirectory);
        try
        {
            var path = Path.Combine(tempDirectory, "front.mp4");
            await File.WriteAllTextAsync(path, "a");
            var start = DateTime.UtcNow;
            var segment = CreateSegment(start, start.AddSeconds(1), path);
            var parser = new FakeSeiParserService
            {
                [path] = Telemetry(44.4, 26.2, 90, 2)
            };
            var timing = new FakeMp4TimingService
            {
                [path] = Timeline(0, 500)
            };
            var service = CreateService(parser, timing);
            var clip = CreateClip(segment);

            await service.BuildRouteAsync(clip);
            await service.BuildRouteAsync(clip);
            Assert.Equal(1, parser.ExtractCount);

            await File.WriteAllTextAsync(path, "changed-length");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddSeconds(2));
            await service.BuildRouteAsync(clip);

            Assert.Equal(2, parser.ExtractCount);
        }
        finally
        {
            Directory.Delete(tempDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task Fallback_EventStreetCity_Returned()
    {
        var start = DateTime.UtcNow;
        var segment = CreateSegment(start, start.AddSeconds(1), "front.mp4");
        var parser = new FakeSeiParserService
        {
            ["front.mp4"] = Telemetry(44.4, 26.2, 90, 2)
        };
        var timing = new FakeMp4TimingService
        {
            ["front.mp4"] = Timeline(0, 500)
        };
        var service = CreateService(parser, timing);
        var clip = new Clip(ClipType.Saved, [segment])
        {
            DirectoryPath = "/clips/event",
            Event = new Event { Street = "Bulevardul Theodor Pallady", City = "București" }
        };

        var result = await service.BuildRouteAsync(clip);

        Assert.Equal("Bulevardul Theodor Pallady, București", result.FallbackLocation);
    }

    [Fact]
    public void Path_OutsideClipsRoot_IsRejected()
    {
        var clipsRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "teslacam-clips"));
        var outsidePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "somewhere-else", "event"));

        var allowed = MinimapRoutePathPolicy.IsAllowed(
            clipsRoot,
            outsidePath,
            _ => false);

        Assert.False(allowed);
    }

    [Fact]
    public void Path_DecryptedCache_IsAccepted()
    {
        var clipsRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "teslacam-clips"));
        var cachePath = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "teslacam-decrypted", "front.mp4"));

        var allowed = MinimapRoutePathPolicy.IsAllowed(
            clipsRoot,
            cachePath,
            candidate => candidate == cachePath);

        Assert.True(allowed);
    }

    private static MinimapRouteService CreateService(
        ISeiParserService parser,
        IMp4TimingService timing)
        => new(
            parser,
            timing,
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 }));

    private static Clip CreateClip(params ClipVideoSegment[] segments)
        => new(ClipType.Saved, segments)
        {
            DirectoryPath = "/clips/event"
        };

    private static ClipVideoSegment CreateSegment(DateTime start, DateTime end, string path)
        => new()
        {
            StartDate = start,
            EndDate = end,
            CameraFront = new VideoFile
            {
                FilePath = path,
                Camera = Cameras.Front,
                StartDate = start,
                Duration = end - start
            }
        };

    private static List<SeiMetadata> Telemetry(
        double latitude,
        double longitude,
        double heading,
        int count)
        => Enumerable.Range(0, count)
            .Select(index => Point(
                latitude + index * 0.00001,
                longitude + index * 0.00001,
                heading))
            .ToList();

    private static SeiMetadata Point(
        double latitude,
        double longitude,
        double heading = 90)
        => new()
        {
            LatitudeDeg = latitude,
            LongitudeDeg = longitude,
            HeadingDeg = heading,
            VehicleSpeedMps = 10
        };

    private static Mp4FrameTimeline Timeline(params double[] starts)
        => new()
        {
            FrameStartsMs = starts,
            TotalDurationMs = starts.Length == 0 ? 0 : starts[^1] + 250,
            Timescale = 1_000
        };

    private sealed class FakeSeiParserService : ISeiParserService
    {
        private readonly Dictionary<string, List<SeiMetadata>> _messages = new(StringComparer.Ordinal);

        public int ExtractCount { get; private set; }

        public List<SeiMetadata> this[string path]
        {
            set => _messages[path] = value;
        }

        public List<SeiMetadata> ExtractSeiMessages(string videoFilePath)
        {
            ExtractCount++;
            return _messages.TryGetValue(videoFilePath, out var messages)
                ? messages
                : new List<SeiMetadata>();
        }

        public SeiMetadata GetSeiForTime(
            List<SeiMetadata> messages,
            double timeSeconds,
            double frameRate = 30.0)
            => messages.Count == 0
                ? null
                : messages[Math.Min((int)(timeSeconds * frameRate), messages.Count - 1)];
    }

    private sealed class FakeMp4TimingService : IMp4TimingService
    {
        private readonly Dictionary<string, Mp4FrameTimeline> _timelines = new(StringComparer.Ordinal);

        public Mp4FrameTimeline this[string path]
        {
            set => _timelines[path] = value;
        }

        public Task<Mp4FrameTimeline> GetFrameTimelineAsync(string videoFilePath)
            => Task.FromResult(
                _timelines.TryGetValue(videoFilePath, out var timeline)
                    ? timeline
                    : null);
    }
}
