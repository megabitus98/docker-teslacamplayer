using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using TeslaCamPlayer.BlazorHosted.Server.Hubs;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>
/// Whole export jobs with shell scripts in the place of ffmpeg and ffprobe, so these do not run on Windows.
/// The scripts are the files ffmpeg.sh and ffprobe.sh in the export folder of the test.
/// </summary>
public sealed class ExportServiceTests : IDisposable
{
    private const string EventPath = "/media/SavedClips/2026-12-08_14-38-11";
    private static readonly DateTime ClipStart = new(2026, 12, 8, 14, 30, 0);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private readonly TempDirectory _directory = new();
    private readonly ServiceProvider _signalR = new ServiceCollection().AddLogging().AddSignalR().Services.BuildServiceProvider();
    private readonly ApplicationLifetime _lifetime = new(NullLogger<ApplicationLifetime>.Instance);
    private readonly Settings _settings;
    private readonly ExportService _service;

    private SeiTelemetry _telemetry = new([], null);
    private Clip _clip = new(ClipType.Saved, [Segment(0, Cameras.Front, Cameras.Back)]) { DirectoryPath = EventPath };

    static ExportServiceTests()
    {
        if (OperatingSystem.IsWindows()) return;

        var tools = Directory.CreateTempSubdirectory("teslacam-tools-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(tools, true);
        foreach (var tool in new[] { "ffmpeg", "ffprobe" })
        {
            var path = Path.Combine(tools, tool);
            File.WriteAllText(path, $"#!/bin/sh\nfor file; do :; done\n. \"$(dirname \"$file\")/{tool}.sh\"\n");
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        Environment.SetEnvironmentVariable("PATH", tools + ":" + Environment.GetEnvironmentVariable("PATH"));
    }

    public ExportServiceTests()
    {
        _settings = new Settings { ExportRootPath = _directory.FullPath, ExportHwaccel = "off" };
        // $file is the last argument: the output file, or the file to look at.
        Script("ffmpeg", "case \"$*\" in *pipe:0*) cat > /dev/null;; esac; printf '%s\\n' \"$@\" > \"$file.args\"; echo video > \"$file\"");
        Script("ffprobe", "echo '{\"format\":{\"tags\":{\"comment\":\"EventTimeUTC=x; Location=Somewhere; EventPath=/media/a\"}}}'");
        _service = new ExportService(
            new FakeSettingsProvider(_settings),
            Fake.Of<IClipsService>((method, arguments) => method switch
            {
                nameof(IClipsService.GetClipByDirectoryAsync) => Task.FromResult((string)arguments[0] == _clip.DirectoryPath ? _clip : null),
                _ => throw new NotSupportedException(method)
            }),
            _signalR.GetRequiredService<IHubContext<StatusHub>>(),
            Fake.Of<ISeiParserService>((_, _) => Task.FromResult(_telemetry)),
            Fake.Of<IHudRendererService>((_, arguments) => StartRendererAsync((List<HudTelemetryFrame>)arguments[0])),
            Fake.Of<IFfmpegCapabilities>((_, _) => ExportEncoder.Software),
            null,
            _lifetime);
    }

    public void Dispose()
    {
        _signalR.Dispose();
        _directory.Dispose();
    }

    [Fact]
    public async Task OnlyVideos_AreListedAndDeleted_WhateverElseIsInTheFolder()
    {
        if (OperatingSystem.IsWindows()) return;

        foreach (var name in new[] { "accident.mp4", "accident.srt", "accident.json", "clips.db", "cut.MOV", "running.part.mp4" })
            _directory.Write(name, [1]);

        Assert.Equal(["accident.mp4", "cut.MOV"], (await _service.ListExportsAsync()).Select(item => item.FileName).Order());
        Assert.False(_service.DeleteExport("clips", out _));
        Assert.True(_service.DeleteExport("accident", out _));
        Assert.Equal(
            ["accident.json", "accident.srt", "clips.db", "cut.MOV", "running.part.mp4"],
            Directory.EnumerateFiles(_directory.FullPath).Select(Path.GetFileName).Where(name => !name.EndsWith(".sh")).Order());
    }

    [Fact]
    public async Task StoppingTheServer_StopsFfmpeg_AndTakesTheUnfinishedFileAway()
    {
        if (OperatingSystem.IsWindows()) return;

        Script("ffmpeg", "echo half > \"$file\"; exec sleep 30");
        var jobId = await _service.StartExportAsync(Request());
        var unfinished = Path.Combine(_directory.FullPath, jobId + ".part.mp4");
        await WaitUntilAsync(() => File.Exists(unfinished));

        _lifetime.StopApplication();

        var status = await FinishAsync(jobId);
        Assert.Equal(ExportState.Failed, status.State);
        Assert.Contains("server", status.ErrorMessage);
        await WaitUntilAsync(() => !File.Exists(unfinished));
    }

    [Fact]
    public async Task CancelledByTheUser_IsCancelled()
    {
        if (OperatingSystem.IsWindows()) return;

        Script("ffmpeg", "echo half > \"$file\"; exec sleep 30");
        var jobId = await _service.StartExportAsync(Request());
        await WaitUntilAsync(() => File.Exists(Path.Combine(_directory.FullPath, jobId + ".part.mp4")));

        Assert.True(_service.Cancel(jobId));

        Assert.Equal(ExportState.Canceled, (await FinishAsync(jobId)).State);
    }

    [Theory]
    [InlineData(true, "65+")]
    [InlineData(false, "0+")] // parked: no HUD appears, so the labels stay side by side
    public async Task TheLabelUnderTheHud_MovesBelowIt(bool driving, string hudBottom)
    {
        if (OperatingSystem.IsWindows()) return;

        if (driving)
            _telemetry = new SeiTelemetry([new SeiMetadata()], new Mp4FrameTimeline { FrameStartsMs = [0] });
        var request = Request();
        request.IncludeSeiHud = true;

        var filter = await ExportAndGetArgumentAsync(request, "-filter_complex");

        Assert.Contains("text='Front':fontcolor=white:fontsize=20:box=1:boxcolor=black@0.55:boxborderw=8:x=12:y='12'", filter);
        Assert.Contains($"text='Back':fontcolor=white:fontsize=20:box=1:boxcolor=black@0.55:boxborderw=8:x=12:y='max(12,{hudBottom}11-(1080-h)/2)'", filter);
    }

    [Fact]
    public async Task AMovWithAMap_KeepsItsEventInTheComment_BecauseItCannotHoldADescription()
    {
        if (OperatingSystem.IsWindows()) return;

        var request = Request();
        request.IncludeMinimap = true;
        Assert.DoesNotContain("EventPath", await ExportAndGetArgumentAsync(request, "copyright=© OpenMapTiles © OpenStreetMap contributors", skip: 2));

        request.Format = "mov";
        var comment = await ExportAndGetArgumentAsync(request, "copyright=© OpenMapTiles © OpenStreetMap contributors", skip: 2);

        Assert.StartsWith("comment=Map tiles from OpenFreeMap; https://www.openstreetmap.org/copyright; EventTimeUTC=", comment);
        Assert.EndsWith("; EventPath=" + EventPath, comment);
    }

    [Fact]
    public async Task AFullDiskAndMissingMemory_AreNamed()
    {
        if (OperatingSystem.IsWindows()) return;

        Script("ffmpeg", "exit 228");
        Assert.Equal("No space left in the export folder.", (await FinishAsync(await _service.StartExportAsync(Request()))).ErrorMessage);

        Script("ffmpeg", "kill -9 $$");
        Assert.StartsWith("The server ran out of memory.", (await FinishAsync(await _service.StartExportAsync(Request()))).ErrorMessage);

        Script("ffmpeg", "exit 1");
        Assert.Equal("ffmpeg exited with 1", (await FinishAsync(await _service.StartExportAsync(Request()))).ErrorMessage);
    }

    [Fact]
    public async Task ListingAgain_DoesNotReadUnchangedExportsAgain()
    {
        if (OperatingSystem.IsWindows()) return;

        Script("ffprobe", "echo x >> \"$(dirname \"$file\")/reads.txt\"; " + File.ReadAllText(Path.Combine(_directory.FullPath, "ffprobe.sh")));
        for (var i = 0; i < 6; i++)
            _directory.Write($"{i}.mp4", [1]);
        int Reads() => File.ReadAllLines(Path.Combine(_directory.FullPath, "reads.txt")).Length;

        var items = await _service.ListExportsAsync();
        Assert.Equal(6, items.Count);
        Assert.All(items, item => Assert.Equal(("Somewhere", "/media/a"), (item.Location, item.EventPath)));
        Assert.Equal(6, Reads());

        _directory.Write("3.mp4", [1, 2]);
        Assert.Equal("/media/a", (await _service.ListExportsAsync()).Single(item => item.FileName == "3.mp4").EventPath);
        Assert.Equal(7, Reads());
    }

    [Fact]
    public async Task ADriveOfRecentClips_IsExportedByItsMadeUpFolder()
    {
        if (OperatingSystem.IsWindows()) return;

        _clip = new Clip(ClipType.Recent, _clip.Segments) { DirectoryPath = "/media/RecentClips/recent_2026-12-08_14-30-00" };
        var request = Request();
        request.ClipDirectoryPath = _clip.DirectoryPath;
        request.IncludeSeiHud = request.IncludeLocationOverlay = true; // there is no event.json with a place

        Assert.EndsWith("EventPath=" + _clip.DirectoryPath, await ExportAndGetArgumentAsync(request, "title=TeslaCamPlayer Export", skip: 2));
    }

    [Fact]
    public void AVideoThatCouldNotBeDecrypted_IsNamed()
        => Assert.Equal(
            ["0-Front.mp4"],
            ExportService.MissingVideos(
                new Clip(ClipType.Saved, [Segment(0, Cameras.Front, Cameras.Back)]),
                new Clip(ClipType.Saved, [Segment(0, Cameras.Back)])));

    [Fact]
    public void AfterARestart_AFinishedExportIsStillKnown_AnUnfinishedOneIsNot()
    {
        _directory.Write("0123.mp4", [1]);
        _directory.Write("4567.part.mp4", [1]);

        var finished = _service.GetStatus("0123");

        Assert.Equal((ExportState.Completed, "0123"), (finished.State, finished.JobId));
        Assert.Contains(Uri.EscapeDataString("0123.mp4"), finished.OutputUrl);
        Assert.Null(_service.GetStatus("4567"));
    }

    private async Task<string> ExportAndGetArgumentAsync(ExportRequest request, string argument, int skip = 1)
    {
        var jobId = await _service.StartExportAsync(request);
        var status = await FinishAsync(jobId);
        Assert.True(status.State == ExportState.Completed, status.ErrorMessage);
        var arguments = File.ReadAllLines(Path.Combine(_directory.FullPath, $"{jobId}.part.{request.Format}.args")).ToList();
        return arguments[arguments.IndexOf(argument) + skip];
    }

    // A strip of 2x2 pixels: 16 bytes for every frame
    private static Task<HudFrameStream> StartRendererAsync(List<HudTelemetryFrame> frames)
        => HudFrameStream.StartAsync(
            new ProcessStartInfo("/bin/sh", ["-c", $"echo 0,0,2,2; head -c {frames.Count * 16} /dev/zero"])
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true
            },
            CancellationToken.None);

    private static ExportRequest Request() => new()
    {
        ClipDirectoryPath = EventPath,
        StartTimeUtc = ClipStart.AddSeconds(5),
        EndTimeUtc = ClipStart.AddSeconds(15),
        OrderedCameras = [Cameras.Front, Cameras.Back],
        GridColumns = 2,
        IncludeMinimap = false,
        IncludeLocationOverlay = false,
        IncludeSeiHud = false
    };

    private static ClipVideoSegment Segment(double start, params Cameras[] cameras)
    {
        VideoFile File(Cameras camera) => cameras.Contains(camera)
            ? new VideoFile { FilePath = $"{EventPath}/{start}-{camera}.mp4", Camera = camera, Duration = TimeSpan.FromSeconds(60) }
            : null;
        return new ClipVideoSegment
        {
            StartDate = ClipStart.AddSeconds(start),
            EndDate = ClipStart.AddSeconds(start + 60),
            CameraFront = File(Cameras.Front),
            CameraBack = File(Cameras.Back)
        };
    }

    private void Script(string tool, string script) => File.WriteAllText(Path.Combine(_directory.FullPath, tool + ".sh"), script);

    private async Task<ExportStatus> FinishAsync(string jobId)
    {
        await WaitUntilAsync(() => _service.GetStatus(jobId).State >= ExportState.Completed);
        return _service.GetStatus(jobId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var end = DateTime.UtcNow + Patience; !condition(); await Task.Delay(20))
            Assert.True(DateTime.UtcNow < end, "took too long");
    }
}
