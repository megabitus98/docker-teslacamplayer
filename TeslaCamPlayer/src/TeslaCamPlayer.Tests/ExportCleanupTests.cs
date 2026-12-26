using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>The export folder can be any folder of the user: a share with his own videos, or /config.</summary>
public sealed class ExportCleanupTests : IDisposable
{
    private const string JobId = "0123456789abcdef0123456789abcdef";
    private readonly TempDirectory _directory = new();

    public void Dispose() => _directory.Dispose();

    [Fact]
    public async Task OnlyOldExportsAreDeleted()
    {
        string[] foreign = ["Holiday 2025.mp4", "taxes.pdf", "clips.db", "teslacamplayer.settings.json", "accident.mov", JobId + ".srt", "x" + JobId + ".mp4"];
        foreach (var name in foreign.Append(JobId + ".mp4").Append(JobId[..31] + "0.mov"))
            WriteOld(name);
        _directory.Write(JobId[..31] + "1.mp4", [1]);

        await RunOnceAsync(retentionHours: 24);

        Assert.Equal(foreign.Append(JobId[..31] + "1.mp4").Order(), Left());
    }

    [Fact]
    public async Task AnExportThatWasJustWritten_IsKept_WhateverDateTheFileWasCreated()
    {
        var path = WriteOld(JobId + ".mp4");
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow);

        await RunOnceAsync(retentionHours: 1);

        Assert.Equal([JobId + ".mp4"], Left());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(24)]
    public async Task TheStart_RemovesWhatAStoppedServerLeft_AlsoWithoutRetention(int retentionHours)
    {
        _directory.Write(JobId + ".part.mp4", [1]);
        _directory.Write(JobId[..31] + "0.part.mov", [1]);
        Directory.CreateDirectory(Path.Combine(_directory.FullPath, JobId + "_hud_frames", "frames"));
        _directory.Write(JobId + "_hud_frames/minimap-route.json", [1]);
        string[] kept = [JobId[..31] + "1.mp4", "movie.part.mp4", "my_hud_frames"];
        _directory.Write(kept[0], [1]);
        _directory.Write(kept[1], [1]);
        Directory.CreateDirectory(Path.Combine(_directory.FullPath, kept[2]));

        await RunOnceAsync(retentionHours);

        Assert.Equal(kept.Order(), Left());
    }

    private string WriteOld(string name)
    {
        var path = _directory.Write(name, [1]);
        File.SetCreationTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-3));
        return path;
    }

    private string[] Left() => Directory.EnumerateFileSystemEntries(_directory.FullPath).Select(Path.GetFileName).Order().ToArray();

    // The first clean-up runs before StartAsync returns.
    private async Task RunOnceAsync(int retentionHours)
    {
        var settings = new Settings { ExportRootPath = _directory.FullPath, ExportRetentionHours = retentionHours };
        using var service = new ExportCleanupService(new FakeSettingsProvider(settings));
        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);
    }
}
