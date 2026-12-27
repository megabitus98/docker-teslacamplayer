using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class SqliteClipIndexRepositoryTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 6, 20);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "clip-index-" + Guid.NewGuid().ToString("N"));
    private readonly Settings _settings;
    private readonly SqliteClipIndexRepository _repository;

    public SqliteClipIndexRepositoryTests()
    {
        Directory.CreateDirectory(_root);
        _settings = new Settings { CacheDatabasePath = Path.Combine(_root, "clips.db") };
        _repository = new SqliteClipIndexRepository(new FakeSettingsProvider(_settings));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(_root, true);
    }

    [Fact]
    public async Task Events_AreListedNewestFirstByTheirLatestSegment()
    {
        await _repository.UpsertVideoFilesAsync(new[]
        {
            File("old", ClipType.Saved, Day.AddHours(1)),
            File("long", ClipType.Sentry, Day.AddHours(2)),
            File("long", ClipType.Sentry, Day.AddDays(1).AddHours(1)),
            File("new", ClipType.Saved, Day.AddHours(5))
        });

        Assert.Equal(new[] { "long", "new", "old" }, await ListAsync(0, 10));
        Assert.Equal(new[] { "new" }, await ListAsync(1, 1));
        Assert.Equal(new[] { "new", "old" }, await ListAsync(0, 10, ClipType.Saved));
        Assert.Equal(3, await _repository.GetTotalEventCountAsync());
        Assert.Equal(1, await _repository.GetTotalEventCountAsync(new[] { ClipType.Sentry }));
        Assert.Equal(new[] { Day.AddDays(1), Day }, await _repository.GetAvailableDatesAsync());
        Assert.Equal(new[] { Day }, await _repository.GetAvailableDatesAsync(new[] { ClipType.Saved }));
        Assert.Equal(1, await _repository.GetEventIndexByDateAsync(Day));
        Assert.Equal(0, await _repository.GetEventIndexByDateAsync(Day.AddDays(1)));

        // A date range dates each event by its latest segment inside that range.
        var firstDay = await _repository.GetDistinctEventFoldersPagedAsync(0, 10, null, Day, Day.AddDays(1));
        Assert.Equal(new[] { "new", "long", "old" }, firstDay.Select(e => Path.GetFileName(e.EventPath)));
    }

    [Fact]
    public async Task RecentClips_HaveAPlaceInTheListAndInTheCalendar()
    {
        await _repository.UpsertVideoFilesAsync(new[]
        {
            File(null, ClipType.Recent, Day.AddDays(3)),
            File("first", ClipType.Saved, Day.AddHours(2)),
            File("second", ClipType.Saved, Day.AddHours(1))
        });

        Assert.Equal(new[] { "recent_2026-06-23_00-00-00", "first" }, await ListAsync(0, 2));
        Assert.Equal(new[] { "recent_2026-06-23_00-00-00" }, await ListAsync(0, 10, ClipType.Recent));
        Assert.Equal(3, await _repository.GetTotalEventCountAsync());
        Assert.Equal(1, await _repository.GetEventIndexByDateAsync(Day));
        Assert.Equal(new[] { Day.AddDays(3), Day }, await _repository.GetAvailableDatesAsync());
    }

    [Fact]
    public async Task Events_FollowEveryChangeOfTheTable()
    {
        var first = File("first", ClipType.Saved, Day);
        await _repository.UpsertVideoFilesAsync(new[] { first });
        Assert.Equal(new[] { "first" }, await ListAsync(0, 10));

        var second = File("second", ClipType.Saved, Day.AddHours(1));
        await _repository.UpsertVideoFilesAsync(new[] { second });
        Assert.Equal(new[] { "second", "first" }, await ListAsync(0, 10));

        await _repository.RemoveByDirectoriesAsync(new[] { Path.GetDirectoryName(second.FilePath) });
        Assert.Equal(new[] { "first" }, await ListAsync(0, 10));

        await _repository.RemoveByFilePathsAsync(new[] { first.FilePath });
        Assert.Empty(await ListAsync(0, 10));
    }

    [Fact]
    public async Task Events_BelongToTheConfiguredDatabase()
    {
        await _repository.UpsertVideoFilesAsync(new[] { File("first", ClipType.Saved, Day) });
        Assert.Equal(1, await _repository.GetTotalEventCountAsync());

        _settings.CacheDatabasePath = Path.Combine(_root, "other.db");

        Assert.Equal(0, await _repository.GetTotalEventCountAsync());
    }

    [Fact]
    public async Task Events_CanBeReadWhileABatchIsBeingWritten()
    {
        await _repository.UpsertVideoFilesAsync(new[] { File("first", ClipType.Saved, Day) });

        await using var writer = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _settings.CacheDatabasePath,
            Cache = SqliteCacheMode.Shared // what a writer of the same process used to share its locks with
        }.ToString());
        await writer.OpenAsync();
        await using var transaction = await writer.BeginTransactionAsync();
        await using var command = writer.CreateCommand();
        command.CommandText = "UPDATE video_files SET camera = camera";
        await command.ExecuteNonQueryAsync();

        Assert.Equal(1, await _repository.GetTotalEventCountAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Single(await _repository.LoadVideoFilesAsync((await _repository.GetDistinctEventFoldersPagedAsync(0, 1))[0]).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Reasons_AreKeptPerFolder_AndLeaveWithTheEvent()
    {
        VideoFile At(string folder, bool encrypted = false) => new()
        {
            FilePath = Path.Combine(_root, folder, "same-name", "2026-06-20_00-00-00-front.mp4"), EventFolderName = "same-name",
            ClipType = ClipType.Sentry, StartDate = Day, IsEncrypted = encrypted
        };
        var (first, second, locked) = (At("a"), At("b"), At("c", encrypted: true)); // event.json of an encrypted event cannot be read
        var directories = new[] { first, second }.Select(f => Path.GetDirectoryName(f.FilePath)).ToArray();
        await _repository.UpsertVideoFilesAsync([first, second, locked, File(null, ClipType.Recent, Day)]);
        Assert.Equal(directories, (await _repository.GetDirectoriesWithoutReasonAsync()).Order());

        await _repository.SaveReasonsAsync([(directories[0], new Event { Reason = "sentry_aware_object_detection" }), (directories[1], new Event())]);

        Assert.Empty(await _repository.GetDirectoriesWithoutReasonAsync());
        Assert.Equal(directories[0], Assert.Single(await _repository.GetDistinctEventFoldersPagedAsync(0, 10, kinds: [EventKind.SentryObjectDetection])).EventPath);
        Assert.Equal(2, await _repository.GetTotalEventCountAsync(kinds: [EventKind.SentryOther]));

        await _repository.RemoveByDirectoriesAsync([directories[0]]);
        await _repository.RemoveByFilePathsAsync([second.FilePath]);
        await _repository.UpsertVideoFilesAsync([first, second]);
        Assert.Equal(directories, (await _repository.GetDirectoriesWithoutReasonAsync()).Order());
    }

    // The first start stores thousands of them in many steps. On a slow share, reading the whole index again after each one left the list without an answer.
    [Fact]
    public async Task SavingReasons_ChangesTheEventsInMemory_WithoutReadingAllFilesAgain()
    {
        var file = File("event", ClipType.Saved, Day);
        await _repository.UpsertVideoFilesAsync([file]);
        Assert.Equal(1, (await _repository.GetEventLocationsAsync()).WithoutLocation);
        await ExecuteAsync("DELETE FROM video_files"); // whoever reads them again finds nothing

        await _repository.SaveReasonsAsync([(Path.GetDirectoryName(file.FilePath), new Event { Reason = "user_interaction_honk", EstLat = "10.5", EstLon = "-20.25" })]);

        var place = Assert.Single((await _repository.GetEventLocationsAsync(kinds: [EventKind.DashcamHonk])).Items);
        Assert.Equal((10.5, -20.25), (place.Latitude, place.Longitude));
    }

    // v0.7.0 stores the reasons only, and it does so again for someone who goes back to it.
    [Fact]
    public async Task AfterV070_TheReasonsStay_AndThePlacesAreReadOnce()
    {
        var file = File("first", ClipType.Saved, Day);
        var directory = Path.GetDirectoryName(file.FilePath);
        await _repository.UpsertVideoFilesAsync([file]);
        await ExecuteAsync("DROP TABLE event_reasons; CREATE TABLE event_reasons (directory_path TEXT PRIMARY KEY, reason TEXT NOT NULL)");

        for (var upgrade = 0; upgrade < 2; upgrade++)
        {
            await ExecuteAsync($"INSERT OR REPLACE INTO event_reasons (directory_path, reason) VALUES ('{directory}', 'user_interaction_honk')");
            var repository = new SqliteClipIndexRepository(new FakeSettingsProvider(_settings));

            Assert.Equal([directory], await repository.GetDirectoriesWithoutReasonAsync());
            var unread = await repository.GetEventLocationsAsync(kinds: [EventKind.DashcamHonk]);
            Assert.Equal((0, 1), (unread.Items.Length, unread.WithoutLocation));

            await repository.SaveReasonsAsync([(directory, new Event { Reason = "user_interaction_honk", EstLat = "10.5", EstLon = "-20.25" })]);

            Assert.Empty(await repository.GetDirectoriesWithoutReasonAsync());
            var place = Assert.Single((await repository.GetEventLocationsAsync()).Items);
            Assert.Equal((directory, 10.5, -20.25, EventKind.DashcamHonk), (place.Path, place.Latitude, place.Longitude, place.Kind));
        }
    }

    [Fact]
    public async Task OtherDatabaseErrors_KeepTheFile()
    {
        await _repository.UpsertVideoFilesAsync(new[] { File("first", ClipType.Saved, Day) });
        await ExecuteAsync("DROP TABLE event_reasons");

        await Assert.ThrowsAsync<SqliteException>(() => _repository.GetTotalEventCountAsync());

        Assert.Empty(Directory.GetFiles(_root, "*.corrupt*"));
    }

    // A full disk, for example. What the upgrade adds only makes the list faster.
    [Fact]
    public async Task AnUpgradeThatFails_DoesNotBreakTheList()
    {
        await _repository.UpsertVideoFilesAsync(new[] { File("first", ClipType.Saved, Day), File(null, ClipType.Recent, Day.AddDays(1)) });
        await ExecuteAsync("DROP INDEX idx_video_files_event_segments; CREATE TABLE idx_video_files_event_segments (in_the_way)");

        var restarted = new SqliteClipIndexRepository(new FakeSettingsProvider(_settings));

        var listed = await restarted.GetDistinctEventFoldersPagedAsync(0, 10);
        Assert.Equal(2, listed.Count);
        Assert.Single(await restarted.LoadVideoFilesAsync(listed[1]));
    }

    // v0.1 stored the "59.97" of ffprobe as 59 s and 97 ms.
    [Theory]
    [InlineData(false)]
    [InlineData(true)] // the disk was full at the first start, and the refresh that followed went well
    public async Task DurationsOfTheFirstReleases_AreRepairedOnce(bool firstUpgradeFails)
    {
        VideoFile WithDuration(string name, int minute, double seconds) => new()
        {
            FilePath = Path.Combine(_root, "SavedClips", name, $"2026-05-18_22-{minute}-15-front.mp4"), EventFolderName = name, ClipType = ClipType.Saved,
            StartDate = Day.AddMinutes(minute), Camera = Cameras.Front, Duration = TimeSpan.FromSeconds(seconds)
        };
        var old = new[] { 59.097, 60.005, 59.055, 60.033 }.Select((seconds, i) => WithDuration("old", 10 + i, seconds));
        var shortFractions = new[] { 60.001, 60.002, 60.003, 60.004 }.Select((seconds, i) => WithDuration("old2", 10 + i, seconds)); // look old even after the repair
        var good = new[] { 59.097, 60.005, 59.055, 60.033333 }.Select((seconds, i) => WithDuration("good", 20 + i, seconds)).ToList();
        await _repository.UpsertVideoFilesAsync(old.Concat(shortFractions).Concat(good));
        await ExecuteAsync("PRAGMA user_version = 0"); // as every release until v0.6.0 left it

        if (firstUpgradeFails)
        {
            await ExecuteAsync("DROP INDEX idx_video_files_event_segments; CREATE TABLE idx_video_files_event_segments (in_the_way)");
            var first = new SqliteClipIndexRepository(new FakeSettingsProvider(_settings));
            await first.SetCompleteAsync(false);
            await first.SetCompleteAsync(true);
            await ExecuteAsync("DROP TABLE idx_video_files_event_segments");
        }

        for (var start = 0; start < 2; start++)
        {
            var files = await new SqliteClipIndexRepository(new FakeSettingsProvider(_settings)).LoadVideoFilesAsync();
            Assert.Equal([59.97, 60.05, 59.55, 60.33], files.Where(f => f.EventFolderName == "old").OrderBy(f => f.StartDate).Select(f => f.Duration.TotalSeconds));
            Assert.Equal([60.01, 60.02, 60.03, 60.04], files.Where(f => f.EventFolderName == "old2").OrderBy(f => f.StartDate).Select(f => f.Duration.TotalSeconds));
            Assert.Equal(good.Select(f => f.Duration), files.Where(f => f.EventFolderName == "good").OrderBy(f => f.StartDate).Select(f => f.Duration));
        }
    }

    [Theory]
    [InlineData("  Duration: 00:00:59.97, start: 0.000000, bitrate: 1 kb/s", 59.97)]
    [InlineData("  Duration: 00:01:00.05, start: 0.000000, bitrate: 1 kb/s", 60.05)]
    [InlineData("  Duration: N/A, start: 0.000000, bitrate: 1 kb/s", null)]
    public void FfprobeDuration_IsAFraction(string output, double? seconds)
        => Assert.Equal(seconds, ParseFfProbeOutputHelper.GetDuration(output)?.TotalSeconds);

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_settings.CacheDatabasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string[]> ListAsync(int skip, int take, params ClipType[] clipTypes)
        => (await _repository.GetDistinctEventFoldersPagedAsync(skip, take, clipTypes))
            .Select(e => Path.GetFileName(e.EventPath))
            .ToArray();

    private static VideoFile File(string eventFolder, ClipType clipType, DateTime start)
        => new()
        {
            FilePath = Path.Combine(Path.GetTempPath(), clipType.ToString(), eventFolder ?? "", $"{start:yyyy-MM-dd_HH-mm-ss}-front.mp4"),
            EventFolderName = eventFolder,
            ClipType = clipType,
            StartDate = start,
            Camera = Cameras.Front,
            Duration = TimeSpan.FromMinutes(1)
        };
}
