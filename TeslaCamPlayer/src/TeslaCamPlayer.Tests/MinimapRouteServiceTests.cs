using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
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

    // A car that is busy saving starts the next file up to ten seconds late.
    [Theory]
    [InlineData(13, false)]
    [InlineData(19.5, false)]
    [InlineData(21, true)]
    public async Task Route_PauseBetweenFiles_IsABreakOnlyWhenItIsLong(double secondStart, bool isBreak)
    {
        var start = DateTime.UtcNow;
        var first = CreateSegment(start, start.AddSeconds(10), "first-front.mp4");
        var second = CreateSegment(start.AddSeconds(secondStart), start.AddSeconds(secondStart + 7), "second-front.mp4");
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

        Assert.Equal(isBreak, result.Points.First(point => point.Seconds >= secondStart).BreakBefore);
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
    public async Task Route_FramesWithoutTelemetry_BreakTheRouteAndKeepTheirTime()
    {
        var start = DateTime.UtcNow;
        var segment = CreateSegment(start, start.AddSeconds(2), "front.mp4");
        var parser = new FakeSeiParserService
        {
            ["front.mp4"] = [null, null, Point(44.4, 26.2), Point(44.40001, 26.2), null, Point(44.40002, 26.2)]
        };
        var timing = new FakeMp4TimingService
        {
            ["front.mp4"] = Timeline(0, 250, 500, 750, 1_000, 1_250)
        };

        var result = await CreateService(parser, timing).BuildRouteAsync(CreateClip(segment));

        Assert.Equal([0.5, 0.75, 1.25], result.Points.Select(point => point.Seconds));
        Assert.Equal([true, false, true], result.Points.Select(point => point.BreakBefore));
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
    public async Task Persisted_NewProcess_ReusesRouteUntilAFileChanges()
    {
        using var directory = new TempDirectory();
        var parser = new FakeSeiParserService();
        var clip = CreateStoredClip(directory, parser, out var frontPath);

        var scanned = await CreateStoredService(directory, parser).BuildRouteAsync(clip);
        var reloaded = await CreateStoredService(directory, parser).BuildRouteAsync(clip);

        Assert.Equal(1, parser.ExtractCount);
        Assert.NotEmpty(scanned.Points);
        Assert.Equal(JsonSerializer.Serialize(scanned), JsonSerializer.Serialize(reloaded));

        File.SetLastWriteTimeUtc(frontPath, DateTime.UtcNow.AddSeconds(2));
        await CreateStoredService(directory, parser).BuildRouteAsync(clip);
        Assert.Equal(2, parser.ExtractCount);
        Assert.Single(Directory.GetFiles(Path.Combine(directory.FullPath, "minimap-routes")));
    }

    [Fact]
    public async Task Persisted_UnreadableVideo_IsScannedAgainNextTime()
    {
        using var directory = new TempDirectory();
        var parser = new FakeSeiParserService { ReadFailure = new IOException("disk") };
        var clip = CreateStoredClip(directory, parser, out _);

        Assert.Empty((await CreateStoredService(directory, parser).BuildRouteAsync(clip)).Points);

        parser.ReadFailure = null;
        Assert.NotEmpty((await CreateStoredService(directory, parser).BuildRouteAsync(clip)).Points);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Persisted_BrokenStore_FallsBackToScanning(bool corruptFile)
    {
        using var directory = new TempDirectory();
        var parser = new FakeSeiParserService();
        var clip = CreateStoredClip(directory, parser, out _);
        var storePath = Path.Combine(directory.FullPath, "minimap-routes");
        if (corruptFile)
        {
            await CreateStoredService(directory, parser).BuildRouteAsync(clip);
            await File.WriteAllTextAsync(Assert.Single(Directory.GetFiles(storePath)), "not a route");
        }
        else
        {
            await File.WriteAllTextAsync(storePath, "a file where the directory should be");
        }

        Assert.NotEmpty((await CreateStoredService(directory, parser).BuildRouteAsync(clip)).Points);
    }

    [Fact]
    public async Task Persisted_DecryptedOrDeletedEvent_LeavesNoRouteBehind()
    {
        using var directory = new TempDirectory();
        using var decryptedCache = new TempDirectory();
        var parser = new FakeSeiParserService();
        var storePath = Path.Combine(directory.FullPath, "minimap-routes");

        // The decrypted copies of an encrypted event are temporary; its route must not outlive them.
        var decrypted = CreateStoredClip(decryptedCache, parser, out _);
        decrypted.DirectoryPath = Path.Combine(directory.FullPath, "event");
        await CreateStoredService(directory, parser).BuildRouteAsync(decrypted);
        Assert.False(Directory.Exists(storePath));

        var clip = CreateStoredClip(directory, parser, out _);
        var service = CreateStoredService(directory, parser);
        await service.BuildRouteAsync(clip);
        Assert.Single(Directory.GetFiles(storePath));
        service.RemoveRoute(clip.DirectoryPath);
        Assert.Empty(Directory.GetFiles(storePath));
    }

    [Fact]
    public async Task Persisted_FullStore_DropsTheOldestRoute()
    {
        using var directory = new TempDirectory();
        var parser = new FakeSeiParserService();
        var clip = CreateStoredClip(directory, parser, out _);
        var storePath = Directory.CreateDirectory(Path.Combine(directory.FullPath, "minimap-routes")).FullName;
        for (var i = 0; i < MinimapRouteStore.MaxRoutes; i++)
        {
            File.Create(Path.Combine(storePath, $"{i}.json.gz")).Dispose();
        }

        var oldest = Path.Combine(storePath, "17.json.gz");
        File.SetLastWriteTimeUtc(oldest, DateTime.UtcNow.AddDays(-1));

        await CreateStoredService(directory, parser).BuildRouteAsync(clip);

        Assert.Equal(MinimapRouteStore.MaxRoutes, Directory.GetFiles(storePath).Length);
        Assert.False(File.Exists(oldest));
    }

    [Fact]
    public async Task ConcurrentRequests_ShareOneScan()
    {
        using var directory = new TempDirectory();
        var parser = new FakeSeiParserService { Gate = new TaskCompletionSource() };
        var clip = CreateStoredClip(directory, parser, out _);
        var service = CreateStoredService(directory, parser);

        var requests = Enumerable.Range(0, 4).Select(_ => service.BuildRouteAsync(clip)).ToArray();
        parser.Gate.SetResult();
        await Task.WhenAll(requests);

        Assert.Equal(1, parser.ExtractCount);
    }

    [Fact]
    public async Task CancelledRequest_StopsItsScanAndLeavesItToTheNextOne()
    {
        using var directory = new TempDirectory();
        var parser = new FakeSeiParserService { Gate = new TaskCompletionSource() };
        var clip = CreateStoredClip(directory, parser, out _);
        var service = CreateStoredService(directory, parser);
        using var cancellation = new CancellationTokenSource();

        var abandoned = service.BuildRouteAsync(clip, cancellation.Token);
        var waiting = service.BuildRouteAsync(clip);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
        parser.Gate.SetResult();

        Assert.NotEmpty((await waiting).Points);
        Assert.Equal(2, parser.ExtractCount);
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
        FakeSeiParserService parser,
        FakeMp4TimingService timing)
    {
        parser.Timing = timing;
        return new(
            parser,
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 }),
            new MinimapRouteStore(new FakeSettingsProvider()));
    }

    // A new service on the same directory is what a restarted server sees.
    private static MinimapRouteService CreateStoredService(TempDirectory directory, FakeSeiParserService parser)
        => new(
            parser,
            new MemoryCache(new MemoryCacheOptions { SizeLimit = 64 }),
            new MinimapRouteStore(new FakeSettingsProvider
            {
                Settings = { CacheDatabasePath = Path.Combine(directory.FullPath, "clips.db") }
            }));

    private static Clip CreateStoredClip(TempDirectory directory, FakeSeiParserService parser, out string frontPath)
    {
        var eventPath = Directory.CreateDirectory(Path.Combine(directory.FullPath, "event")).FullName;
        frontPath = Path.Combine(eventPath, "front.mp4");
        File.WriteAllText(frontPath, "video");
        parser[frontPath] = Telemetry(44.4, 26.2, 90, 5);
        parser.Timing = new FakeMp4TimingService { [frontPath] = Timeline(0, 250, 500, 750, 1_000) };
        var start = new DateTime(2026, 6, 20, 14, 11, 15, DateTimeKind.Local);
        return new Clip(ClipType.Saved, [CreateSegment(start, start.AddSeconds(2), frontPath)]) { DirectoryPath = eventPath };
    }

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

        public FakeMp4TimingService Timing { get; set; }

        public IOException ReadFailure { get; set; }

        public TaskCompletionSource Gate { get; init; }

        public List<SeiMetadata> this[string path]
        {
            set => _messages[path] = value;
        }

        public async Task<SeiTelemetry> ReadTelemetryAsync(string videoFilePath, CancellationToken cancellationToken = default)
        {
            ExtractCount++;
            if (Gate != null)
            {
                await Gate.Task.WaitAsync(cancellationToken);
            }

            if (ReadFailure != null)
            {
                throw ReadFailure;
            }

            return _messages.TryGetValue(videoFilePath, out var messages)
                ? new SeiTelemetry(messages, await Timing.GetFrameTimelineAsync(videoFilePath))
                : new SeiTelemetry([], null);
        }
    }

    private sealed class FakeMp4TimingService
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
