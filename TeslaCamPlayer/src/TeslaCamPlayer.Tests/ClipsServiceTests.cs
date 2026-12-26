using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Newtonsoft.Json;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class ClipsServiceTests : IDisposable
{
    private const string EventName = "2026-06-20_14-20-00";
    private static readonly TimeSpan RefreshTimeout = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "clips-service-" + Guid.NewGuid().ToString("N"));
    private readonly Settings _settings;
    private readonly RecordingRepository _repository;
    private readonly FakeProbe _probe = new();
    private readonly FakeProgress _progress = new();
    private readonly MinimapRouteStore _routes;
    private readonly ClipsService _service;

    public ClipsServiceTests()
    {
        _settings = new Settings
        {
            ClipsRootPath = Path.Combine(_root, "media"),
            CacheDatabasePath = Path.Combine(_root, "clips.db"),
            IndexingMaxMemoryUtilization = 0
        };
        Directory.CreateDirectory(_settings.ClipsRootPath);

        var settingsProvider = new FakeSettingsProvider(_settings);
        _repository = new RecordingRepository(new SqliteClipIndexRepository(settingsProvider)) { CurrentPhase = () => _progress.Phase };
        _routes = new MinimapRouteStore(settingsProvider);
        _service = new ClipsService(settingsProvider, _probe, _progress, _repository, new NoDecryption(), _routes);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task RecentClips_KeepEverySegment()
    {
        var start = new DateTime(2026, 6, 20, 14, 0, 0);
        await _repository.UpsertVideoFilesAsync(Enumerable.Range(0, 7).SelectMany(minute => new[]
        {
            Recent(start.AddMinutes(minute), Cameras.Front),
            Recent(start.AddMinutes(minute), Cameras.Back)
        }));

        var clips = await _service.GetClipsAsync();

        var segments = clips.SelectMany(clip => clip.Segments).ToList();
        Assert.Equal(
            Enumerable.Range(0, 7).Select(minute => start.AddMinutes(minute)),
            segments.Select(segment => segment.StartDate).Order());
        Assert.All(segments, segment => Assert.Equal(2, segment.CameraAnglesCount()));
    }

    [Fact]
    public async Task ConcurrentCalls_LoadTheLibraryOnce()
    {
        await IndexEventAsync();
        _repository.LoadDelay = TimeSpan.FromMilliseconds(100);

        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => _service.GetClipsAsync()));

        Assert.Equal(1, _repository.LibraryLoads);
        Assert.All(results, clips => Assert.Same(results[0], clips));
    }

    [Fact]
    public async Task Refresh_DoesNotProbeOrRewriteFilesAlreadyInTheIndex()
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-back.mp4");
        _probe.Paths.Clear();
        _repository.Upserted.Clear();

        await RefreshAsync();

        Assert.EndsWith("-back.mp4", Assert.Single(_probe.Paths));
        Assert.EndsWith("-back.mp4", Assert.Single(_repository.Upserted));
        Assert.Equal(2, Assert.Single((await _service.GetClipsAsync())).Segments.Single().CameraAnglesCount());
    }

    [Fact]
    public async Task Refresh_RemovesFilesDeletedFromDisk()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        CreateEventFiles("SavedClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");
        await RefreshAsync();
        Directory.Delete(directory, true);

        await RefreshAsync();

        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.EndsWith("2026-06-21_10-00-00", Assert.Single(await _service.GetClipsAsync()).DirectoryPath);
    }

    [Fact]
    public async Task AnUnmountedMediaShare_DoesNotEmptyTheIndex()
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await _repository.UpsertVideoFilesAsync([Recent(new DateTime(2026, 6, 20), Cameras.Front)]);
        await RefreshAsync();
        Directory.Delete(_settings.ClipsRootPath, true);
        Directory.CreateDirectory(_settings.ClipsRootPath); // what a container sees: the bare mount point
        File.WriteAllText(Path.Combine(_settings.ClipsRootPath, ".DS_Store"), "");

        await RefreshAsync();
        await _service.GetClipsAsync();

        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
    }

    [Fact]
    public async Task TheLastEventLeavingTheDisk_LeavesTheIndex_AndItsStoredRouteToo()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        _routes.Save(directory, "signature", []);
        Directory.Delete(directory, true); // SavedClips itself stays

        await RefreshAsync();

        Assert.Equal(0, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.Null(_routes.TryLoad(directory, "signature"));
    }

    [Fact]
    public async Task ANewEmptyClipsFolder_DoesNotKeepTheEventsOfTheOldOne()
    {
        await IndexEventAsync();
        _settings.ClipsRootPath = Path.Combine(_root, "other");
        Directory.CreateDirectory(_settings.ClipsRootPath);

        await RefreshAsync();

        Assert.Equal(0, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
    }

    [Fact]
    public async Task StartRefresh_IndexesNewFilesWithoutLoadingTheLibrary()
    {
        await IndexEventAsync();
        CreateEventFiles("SavedClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");

        await _service.StartRefreshAsync();
        await _progress.WaitForFullRefreshAsync().WaitAsync(RefreshTimeout);

        Assert.Equal(2, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.Equal(0, _repository.LibraryLoads);
    }

    [Fact]
    public async Task EmptyIndex_IsFilledByTheFirstCall()
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");

        Assert.Empty(await _service.GetClipsAsync());
        await _progress.WaitForFullRefreshAsync().WaitAsync(RefreshTimeout);

        Assert.Single(await _service.GetClipsAsync());
    }

    [Theory]
    [InlineData("SavedClips", false)]
    [InlineData("EncryptedClips/SavedClips", true)]
    public async Task ClipByDirectory_FindsTheListedEventWithoutLoadingTheLibrary(string clipFolder, bool encrypted)
    {
        await IndexEventAsync(clipFolder, encrypted);
        var listed = Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items);

        var clip = await _service.GetClipByDirectoryAsync(listed.DirectoryPath + Path.DirectorySeparatorChar);

        Assert.Equal(JsonConvert.SerializeObject(listed), JsonConvert.SerializeObject(clip));
        Assert.Equal(encrypted, clip.IsEncrypted);
        Assert.Equal(0, _repository.LibraryLoads);
    }

    [Fact]
    public async Task ClipByDirectory_IsNullWhenTheFolderIsNotAnEvent()
    {
        var directory = await IndexEventAsync();
        await _repository.UpsertVideoFilesAsync(new[] { Recent(new DateTime(2026, 6, 20, 14, 0, 0), Cameras.Front) });

        Assert.Null(await _service.GetClipByDirectoryAsync(Path.Combine(_settings.ClipsRootPath, "RecentClips")));
        Assert.Null(await _service.GetClipByDirectoryAsync(Path.Combine(_settings.ClipsRootPath, "SentryClips", EventName)));
        Assert.Null(await _service.GetClipByDirectoryAsync(directory + "-other"));
        Assert.Null(await _service.GetClipByDirectoryAsync(null));
    }

    // The threshold is about what the indexer itself uses. Other programs filling the machine must not
    // stop it: before, a host above the threshold paused indexing until the host calmed down.
    [Fact]
    public async Task Refresh_DoesNotPauseBecauseOtherProgramsFillTheMachine()
    {
        GC.Collect();
        var memory = GC.GetGCMemoryInfo();
        var machineLoad = (double)memory.MemoryLoadBytes / memory.TotalAvailableMemoryBytes;
        var ownLoad = (double)Environment.WorkingSet / memory.TotalAvailableMemoryBytes;
        _settings.IndexingMaxMemoryUtilization = (machineLoad + ownLoad) / 2;
        _settings.IndexingMemoryRecoveryDelaySeconds = 3600;
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");

        await RefreshAsync();

        Assert.Single(_probe.Paths);
    }

    [Fact]
    public async Task Refresh_ContinuesWhenMemoryStaysAboveTheThreshold()
    {
        GC.Collect();
        _settings.IndexingMaxMemoryUtilization = 1e-9;
        _settings.IndexingMemoryRecoveryDelaySeconds = 0;
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");

        await RefreshAsync();

        Assert.Single(_probe.Paths);
    }

    [Fact]
    public async Task EventMetadata_IsReadFromDiskOnceUntilTheNextRefresh()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        WriteEventMeta(directory, "Bucharest");
        await RefreshAsync();
        Assert.Equal("Bucharest", await ListedCityAsync());

        WriteEventMeta(directory, "Ploiesti");
        Assert.Equal("Bucharest", await ListedCityAsync());

        await RefreshAsync();
        Assert.Equal("Ploiesti", await ListedCityAsync());
    }

    [Fact]
    public async Task EventMetadata_StillBeingCopied_IsReadAgain()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        Assert.Null(await ListedCityAsync());

        WriteEventMeta(directory, "Bucharest");

        Assert.Equal("Bucharest", await ListedCityAsync());
    }

    [Fact]
    public async Task EventMetadata_IsForgottenWhenTheEventIsDeleted()
    {
        var directory = await IndexEventAsync();
        WriteEventMeta(directory, "Bucharest");
        Assert.Equal("Bucharest", await ListedCityAsync());

        await _service.RemoveEventAsync(directory);
        Assert.Empty((await _service.GetClipsPagedAsync(0, 10)).Items);

        WriteEventMeta(directory, "Ploiesti");
        await IndexEventAsync();
        Assert.Equal("Ploiesti", await ListedCityAsync());
    }

    [Fact]
    public void Segment_IsSerializedWithoutTheDuplicateFileList()
    {
        var clip = new Clip(ClipType.Saved, new[]
        {
            new ClipVideoSegment { CameraFront = new VideoFile { FilePath = "front.mp4", IsEncrypted = true } }
        });

        var json = JsonConvert.SerializeObject(clip);
        var copy = JsonConvert.DeserializeObject<Clip>(json);

        Assert.DoesNotContain("VideoFiles", json);
        Assert.True(copy.IsEncrypted);
        Assert.Equal("front.mp4", copy.Segments.Single().VideoFiles.Single(file => file != null).FilePath);
    }

    // The start script of the container used to create these folders, also in the bare mount point.
    [Fact]
    public async Task AnUnmountedMediaShareWithThreeEmptyFolders_DoesNotEmptyTheIndex()
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        CreateEventFiles("SentryClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");
        await RefreshAsync();
        Directory.Delete(_settings.ClipsRootPath, true);
        foreach (var folder in new[] { "SavedClips", "SentryClips", "RecentClips" })
            Directory.CreateDirectory(Path.Combine(_settings.ClipsRootPath, folder));

        await RefreshAsync();

        Assert.Equal(2, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
    }

    [Fact]
    public async Task AFolderThatCannotBeRead_IsSkipped_AndWhatIsIndexedInItStays()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return; // no such folder there

        CreateEventFiles("SentryClips", "2026-06-19_10-00-00", "2026-06-19_09-59-00-front.mp4");
        await RefreshAsync();
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        var locked = new[] { "SentryClips", "lost+found" }
            .Select(name => Directory.CreateDirectory(Path.Combine(_settings.ClipsRootPath, name)).FullName).ToArray();
        foreach (var folder in locked)
            File.SetUnixFileMode(folder, UnixFileMode.None);
        try
        {
            await RefreshAsync();
            Assert.Equal(2, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
            Assert.Equal(2, (await _service.GetClipsAsync()).Length); // removes events whose folder is gone
            Assert.Equal(2, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        }
        finally
        {
            foreach (var folder in locked)
                File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Theory]
    [InlineData(".Recycle.Bin")]
    [InlineData("#recycle")]
    [InlineData("@Recycle")]
    [InlineData("$RECYCLE.BIN/S-1-5-21")]
    [InlineData("#snapshot/GMT+02-2026.06.22-00.00.01")]
    [InlineData("@Recently-Snapshot/daily")]
    public async Task EventsInTheRecycleBinOfTheShare_AreNotListed(string recycleBin)
    {
        _settings.ClipsRootPath = Path.Combine(_settings.ClipsRootPath, ".library") + Path.DirectorySeparatorChar; // only folders below it count
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        CreateEventFiles(recycleBin + "/SentryClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");

        await RefreshAsync();

        Assert.EndsWith(EventName, Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items).DirectoryPath);
    }

    [Fact]
    public async Task ASmallerLastBatch_DoesNotForgetTheRestOfTheFiles()
    {
        _settings.IndexingBatchSize = 100;
        _settings.IndexingMinBatchSize = 2;
        _settings.IndexingMaxMemoryUtilization = 1e-9;
        _settings.IndexingMemoryRecoveryDelaySeconds = 0;
        CreateEventFiles("SavedClips", EventName, Enumerable.Range(10, 9).Select(minute => $"2026-06-20_14-{minute}-00-front.mp4").ToArray());

        await RefreshAsync();

        Assert.Equal(9, _probe.Paths.Count);
    }

    // 2026-02-31 does not exist, the others have no time or only an hour, on the day of the newest event.
    [Theory]
    [InlineData("2026-06-20")]
    [InlineData("2026-06-20_13")]
    [InlineData("2026-02-31_10-00-00")]
    public async Task AnEventFolderWithoutAFullTime_IsFoundByTheQuickPass(string eventName)
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        _probe.Paths.Clear();
        CreateEventFiles("SentryClips", eventName, "2026-06-21_09-59-00-front.mp4");
        _repository.UpsertPhases.Clear();

        await RefreshAsync();

        Assert.Equal("incremental", Assert.Single(_repository.UpsertPhases));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the second request comes while the full pass is running that follows the quick one
    public async Task ARefreshAskedForWhileOneRuns_FindsTheFilesThatCameInBetween(bool hasIndex)
    {
        if (hasIndex)
        {
            CreateEventFiles("SavedClips", "2026-06-25_10-00-00", "2026-06-25_09-59-00-front.mp4");
            await RefreshAsync();
        }

        var gate = new TaskCompletionSource();
        _probe.Paths.Clear();
        _probe.Gate = gate.Task;
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4"); // too old for the quick pass
        await _service.StartRefreshAsync();
        await WaitUntilAsync(() => _probe.Paths.Count == 1); // the files are listed
        CreateEventFiles("SavedClips", "2026-06-19_10-00-00", "2026-06-19_09-59-00-front.mp4");

        await _service.StartRefreshAsync();
        gate.SetResult();

        await WaitUntilAsync(() => _service.GetClipsPagedAsync(0, 10).Result.TotalCount == (hasIndex ? 3 : 2));
    }

    // A restart while many files were indexed used to leave the rest out for good.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnInterruptedPass_IsRepeatedAtTheNextStart(bool wasCompleteBefore)
    {
        if (wasCompleteBefore)
        {
            CreateEventFiles("SavedClips", "2026-06-25_10-00-00", "2026-06-25_09-59-00-front.mp4");
            await RefreshAsync();
        }

        var before = (await _service.GetClipsPagedAsync(0, 10)).TotalCount;
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        CreateEventFiles("SentryClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");
        _repository.FailAfterUpserts = 1;
        _settings.IndexingBatchSize = _settings.IndexingMinBatchSize = 1;
        await RefreshAsync();
        Assert.Equal(before + 1, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.False((await _service.GetEventLocationsAsync()).IsReading); // or else the map would wait forever
        _repository.FailAfterUpserts = int.MaxValue;

        await _service.CompleteIndexAsync();
        await _progress.WaitForFullRefreshAsync().WaitAsync(RefreshTimeout);
        Assert.Equal(before + 2, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);

        _progress.Starts = 0;
        await _service.CompleteIndexAsync();
        await Task.Delay(200);
        Assert.Equal(0, _progress.Starts);
    }

    [Fact]
    public async Task AnEmptiedIndex_IsFilledAtTheNextStart()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        await _service.RemoveEventAsync(directory);
        CreateEventFiles("SavedClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");
        Directory.Delete(directory, true);

        await _service.CompleteIndexAsync();
        await _progress.WaitForFullRefreshAsync().WaitAsync(RefreshTimeout);

        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
    }

    // The quick pass is the one that reads the files of a big copy.
    [Fact]
    public async Task ARestartDuringTheQuickPass_IsNoticedAtTheNextStart()
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        Assert.True(await _repository.IsCompleteAsync());
        var gate = new TaskCompletionSource();
        _probe.Paths.Clear();
        _probe.Gate = gate.Task;
        CreateEventFiles("SavedClips", "2026-06-25_10-00-00", "2026-06-25_09-59-00-front.mp4");

        await _service.StartRefreshAsync();
        await WaitUntilAsync(() => _probe.Paths.Count == 1);

        Assert.Equal("incremental", _progress.Phase);
        Assert.False(await _repository.IsCompleteAsync());
        gate.SetResult();
        await _progress.WaitForFullRefreshAsync().WaitAsync(RefreshTimeout);
    }

    [Fact]
    public async Task AfterAnotherClipsFolderIsSet_NothingOfTheOldOneStays()
    {
        if (OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess)
            return; // no unreadable folder there

        var oldEvent = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        _settings.ClipsRootPath += "2";
        var newEvent = CreateEventFiles("SavedClips", "2026-06-21_10-00-00", "2026-06-21_09-59-00-front.mp4");
        File.SetUnixFileMode(oldEvent, UnixFileMode.None);
        try
        {
            await RefreshAsync();
        }
        finally
        {
            File.SetUnixFileMode(oldEvent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.Equal(newEvent, Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items).DirectoryPath);
    }

    // Six of the seven boxes of the event filter need the reason in event.json.
    [Fact]
    public async Task Events_CanBeFilteredByTheirReason()
    {
        var kinds = new[] { "user_interaction_honk", "user_interaction_dashcam_icon_tapped", "vehicle_auto_emergency_braking" }
            .Select((reason, i) => (Folder: "SavedClips", Reason: reason, Day: 10 + i))
            .Concat(new[] { "sentry_aware_object_detection", "sentry_aware_accel_0.5", null }.Select((reason, i) => (Folder: "SentryClips", Reason: reason, Day: 13 + i)))
            .Zip([EventKind.DashcamHonk, EventKind.DashcamSaved, EventKind.DashcamOther, EventKind.SentryObjectDetection, EventKind.SentryAcceleration, EventKind.SentryOther])
            .ToList();
        foreach (var ((folder, reason, day), _) in kinds)
        {
            var directory = CreateEventFiles(folder, $"2026-06-{day}_10-00-00", $"2026-06-{day}_09-59-00-front.mp4");
            if (reason != null) // the last one has no event.json
                File.WriteAllText(Path.Combine(directory, "event.json"), JsonConvert.SerializeObject(new { reason }));
        }

        CreateEventFiles("", "RecentClips", "2026-06-20_08-00-00-front.mp4");
        await RefreshAsync();

        foreach (var ((_, _, day), kind) in kinds.Append((("", "", 20), EventKind.Recent)))
        {
            var page = await _service.GetClipsPagedAsync(0, 10, kinds: [kind]);
            Assert.Equal((kind, 1), (kind, page.TotalCount));
            Assert.Equal(day, Assert.Single(page.Items).StartDate.Day);
            Assert.Equal([new DateTime(2026, 6, day)], await _service.GetAvailableDatesAsync(kinds: [kind]));
        }

        Assert.Equal(7, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.Equal(6, (await _service.GetClipsPagedAsync(0, 10, kinds: Enum.GetValues<EventKind>().Except([EventKind.DashcamHonk]).ToArray())).TotalCount);
        Assert.Equal(0, (await _service.GetClipsPagedAsync(0, 10, [ClipType.Sentry], kinds: [EventKind.DashcamHonk])).TotalCount);
        Assert.Equal(1, await _service.GetClipIndexByDateAsync(new DateTime(2026, 6, 10), kinds: [EventKind.DashcamHonk, EventKind.DashcamSaved]));
    }

    // The first indexing of a large library takes hours, and the events are listed after every batch.
    [Fact]
    public async Task WhileTheLibraryIsIndexed_TheFilterKnowsTheEventsThatAreListed()
    {
        foreach (var day in new[] { 20, 21 })
        {
            var directory = CreateEventFiles("SavedClips", $"2026-06-{day}_10-00-00", $"2026-06-{day}_09-59-00-front.mp4");
            File.WriteAllText(Path.Combine(directory, "event.json"), """{"reason":"user_interaction_honk"}""");
        }

        _settings.IndexingBatchSize = _settings.IndexingMinBatchSize = 1;
        _repository.FailAfterUpserts = 1; // stops it after the first batch
        await RefreshAsync();

        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10, kinds: [EventKind.DashcamHonk])).TotalCount);
    }

    [Fact]
    public async Task TheReasonsOfAnIndexThatHasNone_AreReadAtTheStart()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10, kinds: [EventKind.DashcamOther])).TotalCount);
        File.WriteAllText(Path.Combine(directory, "event.json"), """{"reason":"user_interaction_honk"}""");
        _progress.Starts = 0;

        await _service.CompleteIndexAsync();

        Assert.Equal(1, (await _service.GetClipsPagedAsync(0, 10, kinds: [EventKind.DashcamHonk])).TotalCount);
        Assert.Equal(0, _progress.Starts); // without going through all files again
        Assert.Empty(await _repository.GetDirectoriesWithoutReasonAsync());
    }

    [Fact]
    public async Task TheMap_ShowsEveryEventThatNamesAPlace_AndCountsTheOthers()
    {
        string Create(string folder, string name, string eventJson, params string[] videos)
        {
            var directory = CreateEventFiles(folder, name, videos);
            File.WriteAllText(Path.Combine(directory, "event.json"), eventJson);
            return directory;
        }

        var honk = Create("SavedClips", EventName, """{"reason":"user_interaction_honk","est_lat":"10.5","est_lon":"-20.25"}""", "2026-06-20_14-18-00-front.mp4", "2026-06-20_14-19-00-front.mp4");
        var sentry = Create("SentryClips", "2026-06-21_10-00-00", """{"timestamp":"2026-06-21T10:00:42","reason":"sentry_aware_object_detection","est_lat":"0","est_lon":"2"}""", "2026-06-21_09-59-00-front.mp4");
        Create("SentryClips", "2026-06-22_10-00-00", """{"reason":"sentry_aware_object_detection","est_lat":"0","est_lon":"0"}""", "2026-06-22_09-59-00-front.mp4");
        CreateEventFiles("SavedClips", "2026-06-23_10-00-00", "2026-06-23_09-59-00-front.mp4"); // no event.json
        CreateEventFiles("", "RecentClips", "2026-06-24_08-00-00-front.mp4");
        await RefreshAsync();

        var all = await _service.GetEventLocationsAsync();

        Assert.Equal(
            [(sentry, 0, 2, new DateTime(2026, 6, 21, 10, 0, 42), EventKind.SentryObjectDetection), (honk, 10.5, -20.25, new DateTime(2026, 6, 20, 14, 19, 0), EventKind.DashcamHonk)],
            all.Items.Select(item => (item.Path, item.Latitude, item.Longitude, item.Date, item.Kind)));
        Assert.Equal((3, false), (all.WithoutLocation, all.IsReading));

        var saved = await _service.GetEventLocationsAsync([ClipType.Saved]);
        Assert.Equal((honk, 1), (Assert.Single(saved.Items).Path, saved.WithoutLocation));
        var detections = await _service.GetEventLocationsAsync(kinds: [EventKind.SentryObjectDetection]);
        Assert.Equal((sentry, 1), (Assert.Single(detections.Items).Path, detections.WithoutLocation));
    }

    [Fact]
    public async Task WhileThePlacesAreRead_TheMapIsToldSo()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        File.WriteAllText(Path.Combine(directory, "event.json"), """{"est_lat":"10.5","est_lon":"-20.25"}""");
        var gate = new TaskCompletionSource();
        _repository.SaveReasonsGate = gate.Task;

        var start = _service.CompleteIndexAsync();
        await WaitUntilAsync(() => _service.GetEventLocationsAsync().Result is { IsReading: true, WithoutLocation: 1 });
        gate.SetResult();
        await start;

        Assert.True(await _service.GetEventLocationsAsync() is { IsReading: false, WithoutLocation: 0, Items.Length: 1 });
    }

    // The map can be opened before the start gets to the places. It would show none of them, and not ask again.
    [Theory]
    [InlineData(true)]
    [InlineData(false)] // the start does a refresh first
    public async Task UntilTheStartIsThrough_TheMapIsToldThatPlacesAreRead(bool isComplete)
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        await _repository.SetCompleteAsync(isComplete);

        var restarted = new ClipsService(new FakeSettingsProvider(_settings), _probe, _progress, _repository, new NoDecryption(), _routes);
        Assert.True(await restarted.GetEventLocationsAsync() is { IsReading: true, WithoutLocation: 1 });
        await restarted.CompleteIndexAsync();

        await WaitUntilAsync(() => !restarted.GetEventLocationsAsync().Result.IsReading);
    }

    // On a hard disk both together also took every read that the event list needs.
    [Fact]
    public async Task ARefreshWhileThePlacesAreRead_DoesNotReadThemOnceMore()
    {
        var directory = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        File.WriteAllText(Path.Combine(directory, "event.json"), """{"est_lat":"10.5","est_lon":"-20.25"}""");
        var gate = new TaskCompletionSource();
        _repository.SaveReasonsGate = gate.Task;
        var start = _service.CompleteIndexAsync();
        await WaitUntilAsync(() => _repository.ReasonsSaved == 1);

        var refresh = RefreshAsync();
        await Task.Delay(500);
        gate.SetResult();
        await Task.WhenAll(start, refresh);

        Assert.Equal(1, _repository.ReasonsSaved);
    }

    [Fact]
    public async Task AfterAnInterruptedIndexing_TheMapIsToldThatPlacesAreReadUntilAllEventsAreThere()
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        await _repository.SetCompleteAsync(false);
        CreateEventFiles("SavedClips", "2026-01-01_10-00-00", "2026-01-01_09-59-00-front.mp4"); // too old for the quick pass
        var gate = new TaskCompletionSource<bool>();
        _probe.Gate = gate.Task;

        var restarted = new ClipsService(new FakeSettingsProvider(_settings), _probe, _progress, _repository, new NoDecryption(), _routes);
        await restarted.CompleteIndexAsync();
        await WaitUntilAsync(() => _progress.Phase == "full");
        Assert.True((await restarted.GetEventLocationsAsync()).IsReading);

        gate.SetResult(true);
        await WaitUntilAsync(() => restarted.GetEventLocationsAsync().Result is { IsReading: false, WithoutLocation: 2 });
    }

    // After a power loss, for example. The index is only a copy of what is on the disk.
    [Theory]
    [InlineData(0)] // "file is not a database"
    [InlineData(4096)] // "database disk image is malformed"
    public async Task ADamagedDatabase_IsPutAsideAndFilledAgain(int intactBytes)
    {
        CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        SqliteConnection.ClearAllPools(); // closes the file, which empties its write-ahead log
        var database = _settings.CacheDatabasePath;
        var bytes = File.ReadAllBytes(database);
        Array.Fill(bytes, (byte)0xff, intactBytes, bytes.Length - intactBytes);
        File.WriteAllBytes(database, bytes);
        File.WriteAllText(database + ".corrupt", "an earlier one");

        // The next start of the app: a list request is all it takes
        var settings = new FakeSettingsProvider(_settings);
        var restarted = new ClipsService(settings, _probe, _progress, new SqliteClipIndexRepository(settings), new NoDecryption(), _routes);
        await restarted.GetClipsPagedAsync(0, 10);

        await WaitUntilAsync(() => restarted.GetClipsPagedAsync(0, 10).Result.TotalCount == 1);
        Assert.Equal("an earlier one", File.ReadAllText(database + ".corrupt"));
        Assert.Equal(bytes, File.ReadAllBytes(database + ".corrupt2"));
    }

    [Theory]
    [InlineData("decrypted")]
    [InlineData("SavedClips")] // where recordings lie as well, and those stay listed
    public async Task DecryptedCopies_InsideTheClipsFolder_AreNoEvents(string cache)
    {
        _settings.DecryptedCachePath = Path.Combine(_settings.ClipsRootPath, cache);
        var recording = CreateEventFiles("SavedClips", EventName, "2026-06-20_14-19-00-front.mp4");
        const string encryptedName = "2026-07-01_10-10-00";
        var encrypted = CreateEventFiles("EncryptedClips/SavedClips", encryptedName, "2026-07-01_10-00-00-front.mp4");
        File.WriteAllBytes(Path.Combine(encrypted, "2026-07-01_10-00-00-front.mp4"), FakeKeys.Encrypt([1, 2, 3]));
        CreateEventFiles(cache + "/EncryptedClips/SavedClips", encryptedName, "2026-07-01_10-00-00-front.mp4");

        await RefreshAsync();

        var listed = (await _service.GetClipsPagedAsync(0, 10)).Items;
        Assert.Equal([encrypted, recording], listed.Select(clip => clip.DirectoryPath));
    }

    // A decrypted copy next to the locked original, for example, or the same day in SavedClips and SentryClips.
    [Theory]
    [InlineData("EncryptedClips/SavedClips", EventName)]
    [InlineData("SentryClips", "2026-06-20")]
    public async Task TwoFoldersWithTheSameName_AreTwoEvents(string otherFolder, string eventName)
    {
        var first = CreateEventFiles(otherFolder, eventName, "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();
        var second = CreateEventFiles("SavedClips", eventName, "2026-06-20_14-18-00-front.mp4", "2026-06-20_14-19-00-front.mp4");
        await RefreshAsync();

        var listed = (await _service.GetClipsPagedAsync(0, 10)).Items;

        Assert.Equal(new[] { first, second }.Order(), listed.Select(clip => clip.DirectoryPath).Order());
        Assert.Equal(new[] { first, second }.Order(), (await _service.GetClipsAsync()).Select(clip => clip.DirectoryPath).Order());
        Assert.Single((await _service.GetClipByDirectoryAsync(first)).Segments);
        Assert.Equal(2, (await _service.GetClipByDirectoryAsync(second)).Segments.Length);
        await _service.RemoveEventAsync(first);
        Assert.Equal(second, Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items).DirectoryPath);
    }

    [Fact]
    public async Task FilesNextToTheEventFolders_AreNoEvent()
    {
        CreateEventFiles("SavedClips", "", "2026-06-20_14-19-00-front.mp4");

        await RefreshAsync();

        Assert.Equal(0, (await _service.GetClipsPagedAsync(0, 10)).TotalCount);
        Assert.Null(await _service.GetClipByDirectoryAsync(Path.Combine(_settings.ClipsRootPath, "SavedClips")));
    }

    [Fact]
    public async Task RecentClips_AreListedOneEntryPerDrive()
    {
        var morning = new DateTime(2026, 6, 20, 8, 0, 0);
        var evening = morning.AddHours(10);
        var starts = new[] { morning, morning.AddSeconds(90), morning.AddSeconds(181), evening };
        await _repository.UpsertVideoFilesAsync(starts.Select(start => Recent(start, Cameras.Front)));

        var page = await _service.GetClipsPagedAsync(0, 10, [ClipType.Recent]);

        Assert.Equal(3, page.TotalCount);
        Assert.Equal([evening, morning.AddSeconds(181), morning], page.Items.Select(clip => clip.StartDate));
        Assert.Equal([1, 1, 2], page.Items.Select(clip => clip.Segments.Length));
        var first = page.Items[2];
        Assert.Equal(Path.Combine(_settings.ClipsRootPath, "RecentClips", "recent_2026-06-20_08-00-00"), first.DirectoryPath);
        Assert.False(Directory.Exists(first.DirectoryPath)); // so that deleting it cannot delete the other drives
        Assert.Equal((null, "/img/no-thumbnail.png"), (first.Event, first.ThumbnailUrl));
        Assert.Equal(JsonConvert.SerializeObject(first), JsonConvert.SerializeObject(await _service.GetClipByDirectoryAsync(first.DirectoryPath)));
        Assert.Equal([1, 1, 2], (await _service.GetClipsAsync()).Select(clip => clip.Segments.Length)); // the same drives
    }

    // Decrypting works per event folder, and the newest entry of the list opens by itself.
    [Fact]
    public async Task EncryptedRecentClips_AreNotListed()
    {
        var start = new DateTime(2026, 6, 20, 8, 0, 0);
        VideoFile Encrypted(DateTime at) => new()
        {
            FilePath = Path.Combine(_settings.ClipsRootPath, "RecentClips", $"{at:yyyy-MM-dd_HH-mm-ss}-back.mp4"),
            ClipType = ClipType.Recent, StartDate = at, Camera = Cameras.Back, IsEncrypted = true
        };
        await _repository.UpsertVideoFilesAsync([Recent(start, Cameras.Front), Encrypted(start), Encrypted(start.AddDays(1))]);

        var listed = Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items);

        Assert.False(listed.IsEncrypted);
        Assert.Null(listed.Segments.Single().CameraBack);
        Assert.Equal([start.Date], await _service.GetAvailableDatesAsync());
    }

    [Fact]
    public async Task EventsThatEndInTheSameMinute_AreListedNewestFirst()
    {
        CreateEventFiles("SavedClips", "2026-06-20_10-51-58", "2026-06-20_10-51-00-front.mp4");
        CreateEventFiles("SavedClips", "2026-06-20_10-52-30", "2026-06-20_10-51-00-front.mp4");
        await RefreshAsync();

        var listed = (await _service.GetClipsPagedAsync(0, 10)).Items;

        Assert.Equal(["2026-06-20_10-52-30", "2026-06-20_10-51-58"], listed.Select(clip => Path.GetFileName(clip.DirectoryPath)));
    }

    [Fact]
    public async Task AnEventAcrossMidnight_BelongsToTheDayItEnds()
    {
        CreateEventFiles("SavedClips", "2026-06-21_00-01-00", "2026-06-20_23-59-00-front.mp4", "2026-06-21_00-00-00-front.mp4");
        CreateEventFiles("SavedClips", "2026-06-19_10-00-00", "2026-06-19_09-59-00-front.mp4");
        await RefreshAsync();

        Assert.Equal([new DateTime(2026, 6, 21), new DateTime(2026, 6, 19)], await _service.GetAvailableDatesAsync());
        Assert.Equal(0, await _service.GetClipIndexByDateAsync(new DateTime(2026, 6, 21)));
    }

    [Fact]
    public async Task ASegment_EndsWithItsLongestCamera()
    {
        var start = new DateTime(2026, 6, 20, 14, 19, 0);
        VideoFile File(Cameras camera, double seconds) => new()
        {
            FilePath = Path.Combine(_settings.ClipsRootPath, "SavedClips", EventName, $"2026-06-20_14-19-00-{camera}.mp4"),
            EventFolderName = EventName, ClipType = ClipType.Saved, StartDate = start, Camera = camera, Duration = TimeSpan.FromSeconds(seconds)
        };
        await _repository.UpsertVideoFilesAsync([File(Cameras.Front, 0.4), File(Cameras.Back, 2)]);

        Assert.Equal(start.AddSeconds(2), Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items).EndDate);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var end = DateTime.UtcNow + RefreshTimeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < end, "Timed out");
            await Task.Delay(10);
        }
    }

    private async Task<string> ListedCityAsync()
        => Assert.Single((await _service.GetClipsPagedAsync(0, 10)).Items).Event?.City;

    private async Task RefreshAsync()
    {
        await _service.GetClipsAsync(refreshCache: true);
        await _progress.WaitForFullRefreshAsync().WaitAsync(RefreshTimeout);
    }

    private async Task<string> IndexEventAsync(string clipFolder = "SavedClips", bool encrypted = false)
    {
        var directory = CreateEventFiles(clipFolder, EventName, "2026-06-20_14-19-00-front.mp4");
        await _repository.UpsertVideoFilesAsync(Directory.EnumerateFiles(directory, "*.mp4").Select(path => new VideoFile
        {
            FilePath = path,
            EventFolderName = EventName,
            ClipType = ClipType.Saved,
            StartDate = new DateTime(2026, 6, 20, 14, 19, 0),
            Camera = Cameras.Front,
            Duration = TimeSpan.FromMinutes(1),
            IsEncrypted = encrypted
        }));
        return directory;
    }

    private string CreateEventFiles(string clipFolder, string eventName, params string[] fileNames)
    {
        var directory = Path.Combine(_settings.ClipsRootPath, clipFolder, eventName);
        Directory.CreateDirectory(directory);
        foreach (var fileName in fileNames)
        {
            File.WriteAllBytes(Path.Combine(directory, fileName), new byte[64]);
        }

        return directory;
    }

    private static void WriteEventMeta(string directory, string city)
    {
        File.WriteAllText(Path.Combine(directory, "event.json"), JsonConvert.SerializeObject(new { city }));
        File.WriteAllBytes(Path.Combine(directory, "thumb.png"), new byte[1]);
    }

    private VideoFile Recent(DateTime start, Cameras camera)
        => new()
        {
            FilePath = Path.Combine(_settings.ClipsRootPath, "RecentClips", $"{start:yyyy-MM-dd_HH-mm-ss}-{camera}.mp4"),
            ClipType = ClipType.Recent,
            StartDate = start,
            Camera = camera,
            Duration = TimeSpan.FromMinutes(1)
        };

    private sealed class FakeProbe : IFfProbeService
    {
        public System.Collections.Concurrent.ConcurrentBag<string> Paths { get; } = new();

        public Task Gate { get; set; } = Task.CompletedTask;

        public async Task<TimeSpan?> GetVideoFileDurationAsync(string videoFilePath)
        {
            Paths.Add(videoFilePath);
            await Gate;
            return TimeSpan.FromMinutes(1);
        }
    }

    private sealed class FakeProgress : IRefreshProgressService
    {
        private TaskCompletionSource _fullRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private string _phase;

        public string Phase => _phase;
        public int Starts { get; set; }

        public void Start(int total, string phase = null)
        {
            _phase = phase;
            Starts++;
        }

        public void Increment() { }

        public void Complete()
        {
            if (_phase == "full")
                _fullRefresh.TrySetResult();
            _phase = null;
        }

        public RefreshStatus GetStatus() => new();

        public async Task WaitForFullRefreshAsync()
        {
            await _fullRefresh.Task;
            _fullRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    private sealed class RecordingRepository : IClipIndexRepository
    {
        private readonly IClipIndexRepository _inner;
        private int _libraryLoads;

        public RecordingRepository(IClipIndexRepository inner) => _inner = inner;

        public event Action DatabaseReplaced
        {
            add => _inner.DatabaseReplaced += value;
            remove => _inner.DatabaseReplaced -= value;
        }

        public int LibraryLoads => _libraryLoads;
        public TimeSpan LoadDelay { get; set; }
        public List<string> Upserted { get; } = new();
        public List<string> UpsertPhases { get; } = new();
        public Func<string> CurrentPhase { get; init; } = () => null;
        public int FailAfterUpserts { get; set; } = int.MaxValue;
        public Task SaveReasonsGate { get; set; } = Task.CompletedTask;
        public int ReasonsSaved { get; private set; }

        public async Task<IReadOnlyList<VideoFile>> LoadVideoFilesAsync()
        {
            Interlocked.Increment(ref _libraryLoads);
            await Task.Delay(LoadDelay);
            return await _inner.LoadVideoFilesAsync();
        }

        public Task UpsertVideoFilesAsync(IEnumerable<VideoFile> videoFiles)
        {
            if (FailAfterUpserts-- == 0)
                throw new IOException("stopped");

            var files = videoFiles.ToList();
            Upserted.AddRange(files.Select(file => file.FilePath));
            UpsertPhases.Add(CurrentPhase());
            return _inner.UpsertVideoFilesAsync(files);
        }

        public Task RemoveByDirectoriesAsync(IEnumerable<string> directories) => _inner.RemoveByDirectoriesAsync(directories);
        public Task<IReadOnlyList<EventFolderInfo>> GetDistinctEventFoldersPagedAsync(int skip, int take, ClipType[] clipTypes = null, DateTime? fromDate = null, DateTime? toDate = null, EventKind[] kinds = null)
            => _inner.GetDistinctEventFoldersPagedAsync(skip, take, clipTypes, fromDate, toDate, kinds);
        public Task<EventFolderInfo> FindEventAsync(string eventPath) => _inner.FindEventAsync(eventPath);
        public Task<IReadOnlyList<string>> GetDirectoriesWithoutReasonAsync() => _inner.GetDirectoriesWithoutReasonAsync();
        public Task<EventLocationsResponse> GetEventLocationsAsync(ClipType[] clipTypes = null, EventKind[] kinds = null) => _inner.GetEventLocationsAsync(clipTypes, kinds);
        public async Task SaveReasonsAsync(IReadOnlyCollection<(string DirectoryPath, Event Event)> events)
        {
            ReasonsSaved += events.Count;
            await SaveReasonsGate;
            await _inner.SaveReasonsAsync(events);
        }
        public Task<bool> IsCompleteAsync() => _inner.IsCompleteAsync();
        public Task SetCompleteAsync(bool complete) => _inner.SetCompleteAsync(complete);
        public Task<IReadOnlyList<VideoFile>> LoadVideoFilesAsync(EventFolderInfo indexedEvent) => _inner.LoadVideoFilesAsync(indexedEvent);
        public Task<int> GetTotalEventCountAsync(ClipType[] clipTypes = null, DateTime? fromDate = null, DateTime? toDate = null, EventKind[] kinds = null)
            => _inner.GetTotalEventCountAsync(clipTypes, fromDate, toDate, kinds);
        public Task<IReadOnlyList<DateTime>> GetAvailableDatesAsync(ClipType[] clipTypes = null, EventKind[] kinds = null) => _inner.GetAvailableDatesAsync(clipTypes, kinds);
        public Task<int> GetEventIndexByDateAsync(DateTime date, ClipType[] clipTypes = null, EventKind[] kinds = null) => _inner.GetEventIndexByDateAsync(date, clipTypes, kinds);
        public Task<long?> GetMaxStartTicksAsync() => _inner.GetMaxStartTicksAsync();
        public Task<HashSet<string>> GetAllFilePathsAsync() => _inner.GetAllFilePathsAsync();
        public Task RemoveByFilePathsAsync(IEnumerable<string> filePaths) => _inner.RemoveByFilePathsAsync(filePaths);
    }
}
