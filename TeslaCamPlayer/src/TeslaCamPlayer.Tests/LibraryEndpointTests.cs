using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;
using TeslaCamPlayer.BlazorHosted.Server.Controllers;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

/// <summary>Opening and deleting single events by their folder, on a throwaway library.</summary>
public sealed class LibraryEndpointTests : IDisposable
{
    private readonly TempDirectory _directory = new();
    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = 16 });
    private readonly SqliteClipIndexRepository _repository;
    private readonly ApiController _controller;
    private readonly string _media;
    private readonly string _decrypted;

    public LibraryEndpointTests()
    {
        _media = Path.Combine(_directory.FullPath, "media");
        _decrypted = Path.Combine(_directory.FullPath, "decrypted");
        var settings = new FakeSettingsProvider(new Settings
        {
            ClipsRootPath = _media,
            CacheDatabasePath = Path.Combine(_directory.FullPath, "clips.db"),
            DecryptedCachePath = _decrypted,
            EnableDelete = true
        });
        _repository = new SqliteClipIndexRepository(settings);
        var routes = new MinimapRouteStore(settings);
        var decryption = new ClipDecryptionService(settings, null);
        _controller = new ApiController(
            settings, new ClipsService(settings, null, null, _repository, decryption, routes), null, null, null, decryption, null,
            new MinimapRouteService(null, _cache, routes), null, null, _cache);
    }

    public void Dispose()
    {
        _cache.Dispose();
        SqliteConnection.ClearAllPools();
        _directory.Dispose();
    }

    [Fact]
    public async Task Delete_RefusesEveryFolderThatIsNotAnEvent()
    {
        var file = await AddEventAsync(_media, "SavedClips", "2026-06-20_14-20-00");
        var foreign = Write(Path.Combine(_media, "Holiday", "photo.jpg"));
        var outside = Write(Path.Combine(_directory.FullPath, "outside", "photo.jpg"));

        foreach (var folder in new[] { _media, _media + "/", _media + "/SavedClips", _media + "/SavedClips/", _media + "/Holiday", _media + "/SavedClips/2026-01-01_00-00-00" })
            Assert.IsType<NotFoundObjectResult>(await _controller.DeleteEvent(folder));
        foreach (var folder in new[] { Path.GetDirectoryName(outside), _media + "/../outside", "" })
            Assert.IsType<BadRequestObjectResult>(await _controller.DeleteEvent(folder));

        Assert.All(new[] { file, foreign, outside }, path => Assert.True(File.Exists(path)));
    }

    [Theory]
    [InlineData("SavedClips")]
    [InlineData("A+B/SavedClips")]
    [InlineData("a%20b/SavedClips")]
    public async Task Delete_RemovesTheEventAndNothingElse(string clipFolder)
    {
        var file = await AddEventAsync(_media, clipFolder, "2026-06-20_14-20-00");
        var other = await AddEventAsync(_media, clipFolder, "2026-06-21_14-20-00");
        var sameNameInTheCache = Write(CachedCopyOf(file));

        Assert.IsType<OkResult>(await _controller.DeleteEvent(Path.GetDirectoryName(file)));

        Assert.False(Directory.Exists(Path.GetDirectoryName(file)));
        Assert.True(File.Exists(other));
        Assert.True(File.Exists(sameNameInTheCache)); // this event was never decrypted, so the file is somebody else's
        Assert.Equal(1, (await _controller.GetClipsPaged()).TotalCount);
    }

    [Fact]
    public async Task Delete_OfALinkedEvent_KeepsTheFilesBehindTheLink()
    {
        if (OperatingSystem.IsWindows())
            return; // creating links needs special rights there

        const string name = "2026-06-20_14-20-00";
        var target = Write(Path.Combine(_directory.FullPath, "elsewhere", name, "2026-06-20_14-19-00-front.mp4"));
        Directory.CreateDirectory(Path.Combine(_media, "SavedClips"));
        var link = Path.Combine(_media, "SavedClips", name);
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(target));
        await AddEventAsync(_media, "SavedClips", name);

        Assert.IsType<OkResult>(await _controller.DeleteEvent(link + "/"));

        Assert.False(Directory.Exists(link));
        Assert.True(File.Exists(target));
    }

    [Fact]
    public async Task Delete_OfAnEncryptedEvent_RemovesItsDecryptedCopyToo()
    {
        var file = await AddEventAsync(_media, "EncryptedClips/SavedClips", "2026-06-20_14-20-00", encrypted: true);
        var other = await AddEventAsync(_media, "EncryptedClips/SavedClips", "2026-06-21_14-20-00", encrypted: true);
        var copy = Write(CachedCopyOf(file));
        var otherCopy = Write(CachedCopyOf(other));

        Assert.IsType<OkResult>(await _controller.DeleteEvent(Path.GetDirectoryName(file)));

        Assert.False(Directory.Exists(Path.GetDirectoryName(copy)));
        Assert.True(File.Exists(otherCopy));
    }

    [Fact]
    public async Task ARecentClipsDrive_CanBeOpened_ButNotDeleted()
    {
        var start = new DateTime(2026, 6, 20, 14, 19, 0);
        var files = new[] { 0, 1, 60 }.Select(minute => Write(Path.Combine(_media, "RecentClips", $"{start.AddMinutes(minute):yyyy-MM-dd_HH-mm-ss}-front.mp4"))).ToArray();
        await _repository.UpsertVideoFilesAsync(files.Select((file, i) => new VideoFile
        {
            FilePath = file, ClipType = ClipType.Recent, StartDate = start.AddMinutes(new[] { 0, 1, 60 }[i]), Camera = Cameras.Front, Duration = TimeSpan.FromMinutes(1)
        }));
        var drives = (await _controller.GetClipsPaged()).Items;
        Assert.Equal([1, 2], drives.Select(drive => drive.Segments.Length));

        foreach (var drive in drives)
        {
            Assert.IsType<OkObjectResult>(await _controller.GetClip(drive.DirectoryPath));
            Assert.IsType<NotFoundObjectResult>(await _controller.DeleteEvent(drive.DirectoryPath));
        }

        Assert.IsType<NotFoundObjectResult>(await _controller.DeleteEvent(Path.Combine(_media, "RecentClips")));
        Assert.All(files, file => Assert.True(File.Exists(file)));
    }

    [Fact]
    public async Task GetClip_FindsAnEventByItsFolder_AsTheListShowsIt()
    {
        await AddEventAsync(_media, "SavedClips", "2026-06-21_14-20-00");
        var file = await AddEventAsync(_media, "Model 3+Y/SentryClips", "2026-06-20_14-20-00");
        var listed = (await _controller.GetClipsPaged()).Items[1];

        var found = Assert.IsType<OkObjectResult>(await _controller.GetClip(Path.GetDirectoryName(file)));

        Assert.Equal(JsonConvert.SerializeObject(listed), JsonConvert.SerializeObject(found.Value));
        Assert.IsType<NotFoundObjectResult>(await _controller.GetClip(Path.Combine(_media, "SavedClips", "2026-01-01_00-00-00")));
        foreach (var path in new[] { null, "", "SavedClips", _directory.FullPath, _media + "/../decrypted" })
            Assert.IsType<BadRequestObjectResult>(await _controller.GetClip(path));
    }

    [Fact]
    public async Task EventLocations_NameTheFolderThatGetClipOpens()
    {
        var file = await AddEventAsync(_media, "Model 3+Y/SentryClips", "2026-06-20_14-20-00");
        await AddEventAsync(_media, "SavedClips", "2026-06-21_14-20-00");
        await _repository.SaveReasonsAsync([(Path.GetDirectoryName(file), new Event { Reason = "sentry_aware_object_detection", EstLat = "10.5", EstLon = "-20.25" })]);

        var locations = await _controller.EventLocations();

        Assert.Equal(1, locations.WithoutLocation);
        var clip = Assert.IsType<OkObjectResult>(await _controller.GetClip(Assert.Single(locations.Items).Path));
        Assert.Equal(Path.GetDirectoryName(file), ((Clip)clip.Value)!.DirectoryPath);
        Assert.Empty((await _controller.EventLocations([ClipType.Saved])).Items);
        Assert.Empty((await _controller.EventLocations(kinds: [EventKind.SentryOther])).Items);
    }

    private string CachedCopyOf(string file) => Path.Combine(_decrypted, Path.GetRelativePath(_media, file));

    private async Task<string> AddEventAsync(string root, string clipFolder, string name, bool encrypted = false)
    {
        var path = Write(Path.Combine(root, Path.Combine(clipFolder.Split('/')), name, name[..^2] + "00-front.mp4"));
        await _repository.UpsertVideoFilesAsync(
        [
            new VideoFile
            {
                FilePath = path,
                EventFolderName = name,
                ClipType = clipFolder.EndsWith("SentryClips") ? ClipType.Sentry : ClipType.Saved,
                StartDate = DateTime.ParseExact(name, "yyyy-MM-dd_HH-mm-ss", null),
                Camera = Cameras.Front,
                Duration = TimeSpan.FromMinutes(1),
                IsEncrypted = encrypted
            }
        ]);
        return path;
    }

    private static string Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllBytes(path, new byte[1]);
        return path;
    }
}
