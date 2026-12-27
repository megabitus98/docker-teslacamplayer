using Microsoft.Data.Sqlite;
using Serilog;
using System.Globalization;
using System.Threading;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public class SqliteClipIndexRepository : IClipIndexRepository
{
    private const string VideoFileColumns = "file_path, event_folder, clip_type, start_ticks, camera, duration_ticks, is_encrypted";

    // Encrypted RecentClips stay out of the list: decrypting works per event folder, and they have none.
    private static readonly string IsListed = $"(clip_type <> {(int)ClipType.Recent} OR is_encrypted = 0)";

    // PRAGMA user_version. Older versions of the app leave it at 0 and ignore it.
    private const int DurationsRepaired = 1;
    private const int Complete = 2;

    /// <summary>A longer time between the starts of two RecentClips files means that a new drive begins.</summary>
    internal static readonly TimeSpan MaxRecentGap = TimeSpan.FromSeconds(90);

    private readonly ISettingsProvider _settingsProvider;
    private readonly SemaphoreSlim _initializationGate = new(1, 1);
    private bool _initialized;
    private string _initializedDatabasePath;
    private bool _wasPutAside;

    public event Action DatabaseReplaced;

    // The event list, the calendar and jump-to-date all need every event of the library, on every
    // request. Aggregating them in SQL scans every file row each time, so the few bytes per segment
    // they need are kept in memory until the table changes.
    private readonly SharedLoad<IndexedEvent[]> _events;

    private sealed record IndexedEvent(string EventPath, string DirectoryPath, ClipType ClipType, long[] SegmentTicks, StoredEvent Stored)
    {
        public EventKind Kind { get; } = EventKinds.Of(ClipType, Stored?.Reason);
    }

    // From event.json. 0/0 is no place, and 0 no time.
    private sealed record StoredEvent(string Reason, double Latitude, double Longitude, long Ticks);

    public SqliteClipIndexRepository(ISettingsProvider settingsProvider)
    {
        _settingsProvider = settingsProvider;
        _events = new SharedLoad<IndexedEvent[]>(LoadEventsAsync);
    }

    private string DatabasePath => _settingsProvider.Settings.CacheDatabasePath ?? Path.Combine(AppContext.BaseDirectory, "clips.db");

    private string ConnectionString
    {
        get
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = DatabasePath,
                // No shared cache: its table locks block every reader while a batch is written, which
                // WAL (see EnsureInitializedAsync) exists to avoid.
                Mode = SqliteOpenMode.ReadWriteCreate
            };
            return builder.ToString();
        }
    }

    public Task<IReadOnlyList<VideoFile>> LoadVideoFilesAsync() => RunAsync<IReadOnlyList<VideoFile>>(async connection =>
    {
        var results = new List<VideoFile>();
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {VideoFileColumns} FROM video_files";

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(MapVideoFile(reader));
        }

        return results;
    });

    public Task UpsertVideoFilesAsync(IEnumerable<VideoFile> videoFiles) => RunAsync(async connection =>
    {
        if (videoFiles == null)
        {
            return;
        }

        var list = videoFiles.Where(v => v != null).ToList();
        if (list.Count == 0)
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync();
        var sqliteTransaction = (SqliteTransaction)transaction;

        await using var command = connection.CreateCommand();
        command.Transaction = sqliteTransaction;
        command.CommandText = @"INSERT INTO video_files (
                file_path,
                directory_path,
                event_folder,
                clip_type,
                start_ticks,
                camera,
                duration_ticks,
                is_encrypted)
            VALUES (
                $file_path,
                $directory_path,
                $event_folder,
                $clip_type,
                $start_ticks,
                $camera,
                $duration_ticks,
                $is_encrypted)
            ON CONFLICT(file_path) DO UPDATE SET
                directory_path = excluded.directory_path,
                event_folder = excluded.event_folder,
                clip_type = excluded.clip_type,
                start_ticks = excluded.start_ticks,
                camera = excluded.camera,
                duration_ticks = excluded.duration_ticks,
                is_encrypted = excluded.is_encrypted";

        var filePathParam = command.CreateParameter();
        filePathParam.ParameterName = "$file_path";
        command.Parameters.Add(filePathParam);

        var directoryParam = command.CreateParameter();
        directoryParam.ParameterName = "$directory_path";
        command.Parameters.Add(directoryParam);

        var eventFolderParam = command.CreateParameter();
        eventFolderParam.ParameterName = "$event_folder";
        command.Parameters.Add(eventFolderParam);

        var clipTypeParam = command.CreateParameter();
        clipTypeParam.ParameterName = "$clip_type";
        command.Parameters.Add(clipTypeParam);

        var startTicksParam = command.CreateParameter();
        startTicksParam.ParameterName = "$start_ticks";
        command.Parameters.Add(startTicksParam);

        var cameraParam = command.CreateParameter();
        cameraParam.ParameterName = "$camera";
        command.Parameters.Add(cameraParam);

        var durationParam = command.CreateParameter();
        durationParam.ParameterName = "$duration_ticks";
        command.Parameters.Add(durationParam);

        var isEncryptedParam = command.CreateParameter();
        isEncryptedParam.ParameterName = "$is_encrypted";
        command.Parameters.Add(isEncryptedParam);

        foreach (var videoFile in list)
        {
            filePathParam.Value = videoFile.FilePath;
            var directoryPath = Path.GetDirectoryName(videoFile.FilePath);
            directoryParam.Value = directoryPath ?? (object)DBNull.Value;
            eventFolderParam.Value = videoFile.EventFolderName ?? (object)DBNull.Value;
            clipTypeParam.Value = (int)videoFile.ClipType;
            startTicksParam.Value = videoFile.StartDate.Ticks;
            cameraParam.Value = (int)videoFile.Camera;
            durationParam.Value = videoFile.Duration.Ticks;
            isEncryptedParam.Value = videoFile.IsEncrypted ? 1 : 0;

            await command.ExecuteNonQueryAsync();
        }

        await sqliteTransaction.CommitAsync();
        _events.Invalidate();
    });

    public Task RemoveByDirectoriesAsync(IEnumerable<string> directories) => RunAsync(async connection =>
    {
        if (directories == null)
        {
            return;
        }

        var unique = directories
            .Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(NormalizeDirectory)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (unique.Count == 0)
        {
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync();
        var sqliteTransaction = (SqliteTransaction)transaction;

        await using var command = connection.CreateCommand();
        command.Transaction = sqliteTransaction;
        command.CommandText = "DELETE FROM video_files WHERE directory_path = $directory";

        var directoryParam = command.CreateParameter();
        directoryParam.ParameterName = "$directory";
        command.Parameters.Add(directoryParam);

        foreach (var directory in unique)
        {
            directoryParam.Value = directory;
            await command.ExecuteNonQueryAsync();
        }

        await sqliteTransaction.CommitAsync();
        _events.Invalidate();
    });

    public async Task<IReadOnlyList<EventFolderInfo>> GetDistinctEventFoldersPagedAsync(
        int skip,
        int take,
        ClipType[]? clipTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        EventKind[]? kinds = null)
        => (await FindEventsAsync(clipTypes, fromDate, toDate, kinds))
            .OrderByDescending(e => e.LatestTicks)
            .Skip(skip)
            .Take(take)
            .ToList();

    public async Task<EventFolderInfo> FindEventAsync(string eventPath)
        => (await GetEventsAsync())
            .Where(e => PathSafety.AreEqual(e.EventPath, eventPath))
            .Select(e => ToInfo(e, e.SegmentTicks[^1]))
            .FirstOrDefault();

    public Task<IReadOnlyList<VideoFile>> LoadVideoFilesAsync(EventFolderInfo indexedEvent) => RunAsync<IReadOnlyList<VideoFile>>(async connection =>
    {
        var results = new List<VideoFile>();
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
            SELECT {VideoFileColumns}
            FROM video_files
            WHERE directory_path = $directory AND clip_type = $clip_type AND start_ticks BETWEEN $first AND $last AND {IsListed}
            ORDER BY start_ticks";
        command.Parameters.AddWithValue("$directory", indexedEvent.DirectoryPath);
        command.Parameters.AddWithValue("$clip_type", (int)indexedEvent.ClipType);
        command.Parameters.AddWithValue("$first", indexedEvent.FirstTicks);
        command.Parameters.AddWithValue("$last", indexedEvent.LastTicks);

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            results.Add(MapVideoFile(reader));
        }

        return results;
    });

    public async Task<int> GetTotalEventCountAsync(
        ClipType[]? clipTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        EventKind[]? kinds = null)
        => (await FindEventsAsync(clipTypes, fromDate, toDate, kinds)).Count;

    public async Task<IReadOnlyList<DateTime>> GetAvailableDatesAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null)
        => (await FindEventsAsync(clipTypes, kinds: kinds))
            .Select(e => e.LatestTicks / TimeSpan.TicksPerDay)
            .Distinct()
            .OrderDescending()
            .Select(day => new DateTime(day * TimeSpan.TicksPerDay))
            .ToList();

    public async Task<int> GetEventIndexByDateAsync(DateTime date, ClipType[]? clipTypes = null, EventKind[]? kinds = null)
    {
        // The list is newest first, so the index of the first event on the target date equals the
        // number of events that are newer than the end of that date.
        var endOfDayTicks = date.Date.AddDays(1).Ticks;
        return (await FindEventsAsync(clipTypes, kinds: kinds)).Count(e => e.LatestTicks >= endOfDayTicks);
    }

    public async Task<EventLocationsResponse> GetEventLocationsAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null)
    {
        var events = (await GetEventsAsync()).Where(e => IsSelected(e, clipTypes, kinds)).ToList();
        var items = events
            .Where(e => e.Stored is { Latitude: not 0 } or { Longitude: not 0 })
            .Select(e => new EventLocation
            {
                Path = e.EventPath,
                Latitude = e.Stored.Latitude,
                Longitude = e.Stored.Longitude,
                Date = new DateTime(e.Stored.Ticks > 0 ? e.Stored.Ticks : e.SegmentTicks[^1]),
                Kind = e.Kind
            })
            .OrderByDescending(item => item.Date)
            .ToArray();
        return new EventLocationsResponse { Items = items, WithoutLocation = events.Count - items.Length };
    }

    // Every event with at least one segment that matches the filters, dated by its latest such segment.
    private async Task<List<EventFolderInfo>> FindEventsAsync(ClipType[]? clipTypes, DateTime? fromDate = null, DateTime? toDate = null, EventKind[]? kinds = null)
    {
        var fromTicks = fromDate?.Ticks ?? long.MinValue;
        var toTicks = toDate?.Ticks ?? long.MaxValue;
        var matches = new List<EventFolderInfo>();

        foreach (var indexedEvent in await GetEventsAsync())
        {
            if (!IsSelected(indexedEvent, clipTypes, kinds))
                continue;

            var latest = Array.FindLast(indexedEvent.SegmentTicks, ticks => ticks >= fromTicks && ticks <= toTicks);
            if (latest > 0)
                matches.Add(ToInfo(indexedEvent, latest));
        }

        return matches;
    }

    private static EventFolderInfo ToInfo(IndexedEvent indexedEvent, long latestTicks) => new()
    {
        EventPath = indexedEvent.EventPath,
        DirectoryPath = indexedEvent.DirectoryPath,
        ClipType = indexedEvent.ClipType,
        FirstTicks = indexedEvent.SegmentTicks[0],
        LastTicks = indexedEvent.SegmentTicks[^1],
        LatestTicks = latestTicks
    };

    private static bool IsSelected(IndexedEvent indexedEvent, ClipType[]? clipTypes, EventKind[]? kinds)
        => IsSelected(indexedEvent.ClipType, clipTypes) && IsSelected(indexedEvent.Kind, kinds);

    private static bool IsSelected<T>(T value, T[]? selected)
        => selected is not { Length: > 0 } || selected.Contains(value);

    private async Task<IndexedEvent[]> GetEventsAsync()
    {
        // First, because it drops the events of the previous database when the path was changed.
        await RunAsync(_ => Task.CompletedTask);
        return await _events.GetAsync();
    }

    private Task<IndexedEvent[]> LoadEventsAsync() => RunAsync(async connection =>
    {
        await using var command = connection.CreateCommand();
        command.CommandText = $@"
            SELECT DISTINCT directory_path, clip_type, start_ticks FROM video_files WHERE {IsListed}
            ORDER BY directory_path, clip_type, start_ticks";

        var segments = new List<(string Directory, ClipType ClipType, long StartTicks)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            segments.Add((
                reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                (ClipType)reader.GetInt32(1),
                reader.GetInt64(2)));
        }

        await using var reasonCommand = connection.CreateCommand();
        reasonCommand.CommandText = "SELECT directory_path, reason, IFNULL(latitude, 0), IFNULL(longitude, 0), IFNULL(event_ticks, 0) FROM event_reasons";
        var stored = new Dictionary<string, StoredEvent>();
        await using var reasonReader = await reasonCommand.ExecuteReaderAsync();
        while (await reasonReader.ReadAsync())
        {
            stored[reasonReader.GetString(0)] = new(reasonReader.GetString(1), reasonReader.GetDouble(2), reasonReader.GetDouble(3), reasonReader.GetInt64(4));
        }

        // Newest name first, which decides between events that share their last minute: sorting by time keeps this order
        return segments
            .GroupBy(segment => (segment.Directory, segment.ClipType))
            .SelectMany(group => ToEvents(
                group.Key.Directory,
                group.Key.ClipType,
                group.Select(segment => segment.StartTicks).ToArray(),
                stored.GetValueOrDefault(group.Key.Directory)))
            .OrderByDescending(e => Path.GetFileName(e.EventPath), StringComparer.Ordinal)
            .ToArray();
    });

    private static IEnumerable<IndexedEvent> ToEvents(string directory, ClipType clipType, long[] ticks, StoredEvent stored)
    {
        if (clipType != ClipType.Recent)
        {
            // Files next to the event folders are no event: deleting "it" would delete all the others.
            if (Path.GetFileName(directory) is not ("SavedClips" or "SentryClips"))
                yield return new IndexedEvent(directory, directory, clipType, ticks, stored);
            yield break;
        }

        // All drives lie in one folder, so each one gets a made-up folder in it that nothing on the disk has.
        for (int first = 0, next = 1; next <= ticks.Length; next++)
        {
            if (next < ticks.Length && ticks[next] - ticks[next - 1] <= MaxRecentGap.Ticks)
                continue;

            var name = "recent_" + new DateTime(ticks[first]).ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
            yield return new IndexedEvent(Path.Combine(directory, name), directory, clipType, ticks[first..next], null);
            first = next;
        }
    }

    public Task<IReadOnlyList<string>> GetDirectoriesWithoutReasonAsync() => RunAsync<IReadOnlyList<string>>(async connection =>
    {
        await using var command = connection.CreateCommand();
        // Not the encrypted events, their event.json is encrypted too
        command.CommandText = $@"
            SELECT directory_path FROM video_files WHERE clip_type <> {(int)ClipType.Recent}
            GROUP BY directory_path
            HAVING MAX(is_encrypted) = 0 AND directory_path NOT IN (SELECT directory_path FROM event_reasons WHERE latitude IS NOT NULL)";

        var directories = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            directories.Add(reader.GetString(0));
        }

        return directories;
    });

    public Task SaveReasonsAsync(IReadOnlyCollection<(string DirectoryPath, Event Event)> events) => RunAsync(async connection =>
    {
        if (events.Count == 0)
            return;

        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT OR REPLACE INTO event_reasons (directory_path, reason, latitude, longitude, event_ticks) VALUES ($directory, $reason, $latitude, $longitude, $ticks)";
        var directoryParam = command.Parameters.Add("$directory", SqliteType.Text);
        var reasonParam = command.Parameters.Add("$reason", SqliteType.Text);
        var latitudeParam = command.Parameters.Add("$latitude", SqliteType.Real);
        var longitudeParam = command.Parameters.Add("$longitude", SqliteType.Real);
        var ticksParam = command.Parameters.Add("$ticks", SqliteType.Integer);
        var saved = new Dictionary<string, StoredEvent>();
        foreach (var (directory, eventInfo) in events)
        {
            var (latitude, longitude) = eventInfo.GetLocation();
            var stored = saved[directory] = new(eventInfo.Reason ?? "", latitude, longitude, eventInfo.Timestamp.Ticks);
            directoryParam.Value = directory;
            reasonParam.Value = stored.Reason;
            latitudeParam.Value = stored.Latitude;
            longitudeParam.Value = stored.Longitude;
            ticksParam.Value = stored.Ticks;
            await command.ExecuteNonQueryAsync();
        }

        await transaction.CommitAsync();
        // Not Invalidate: the first start saves in many steps, and reading the whole index again after each one can take
        // longer than a step. Nobody would get an answer until the last one.
        _events.Change(all => Array.ConvertAll(all, e => e.ClipType != ClipType.Recent && saved.TryGetValue(e.DirectoryPath, out var stored)
            ? new IndexedEvent(e.EventPath, e.DirectoryPath, e.ClipType, e.SegmentTicks, stored)
            : e));
    });

    public Task<bool> IsCompleteAsync()
        => RunAsync(async connection => await GetVersionAsync(connection) >= Complete);

    public Task SetCompleteAsync(bool complete) => RunAsync(async connection =>
    {
        // After a failed upgrade it stays at 0, or the durations would never be repaired
        if (await GetVersionAsync(connection) >= DurationsRepaired)
            await SetVersionAsync(connection, complete ? Complete : DurationsRepaired);
    });

    private static async Task<long> GetVersionAsync(SqliteConnection connection, SqliteTransaction transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        return (long)(await command.ExecuteScalarAsync() ?? 0L);
    }

    private static async Task SetVersionAsync(SqliteConnection connection, int version, SqliteTransaction transaction = null)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA user_version = {version}";
        await command.ExecuteNonQueryAsync();
    }

    public Task<long?> GetMaxStartTicksAsync() => RunAsync<long?>(async connection =>
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT MAX(start_ticks) FROM video_files";

        var result = await command.ExecuteScalarAsync();
        if (result is null or DBNull)
            return null;

        return Convert.ToInt64(result);
    });

    public Task<HashSet<string>> GetAllFilePathsAsync() => RunAsync(async connection =>
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT file_path FROM video_files";

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            paths.Add(reader.GetString(0));
        }

        return paths;
    });

    public Task RemoveByFilePathsAsync(IEnumerable<string> filePaths) => RunAsync(async connection =>
    {
        if (filePaths == null)
            return;

        var pathList = filePaths.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
        if (pathList.Count == 0)
            return;

        await using var transaction = await connection.BeginTransactionAsync();
        var sqliteTransaction = (SqliteTransaction)transaction;

        // Process in chunks of 500 to stay within SQLite variable limits
        const int chunkSize = 500;
        for (var offset = 0; offset < pathList.Count; offset += chunkSize)
        {
            var chunk = pathList.Skip(offset).Take(chunkSize).ToList();

            await using var command = connection.CreateCommand();
            command.Transaction = sqliteTransaction;

            var paramNames = chunk.Select((_, i) => $"$p{i}").ToList();
            command.CommandText = $"DELETE FROM video_files WHERE file_path IN ({string.Join(", ", paramNames)})";

            for (var i = 0; i < chunk.Count; i++)
            {
                var param = command.CreateParameter();
                param.ParameterName = $"$p{i}";
                param.Value = chunk[i];
                command.Parameters.Add(param);
            }

            await command.ExecuteNonQueryAsync();
        }

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = sqliteTransaction;
            command.CommandText = @"DELETE FROM event_reasons
                WHERE NOT EXISTS (SELECT 1 FROM video_files WHERE video_files.directory_path = event_reasons.directory_path)";
            await command.ExecuteNonQueryAsync();
        }

        await sqliteTransaction.CommitAsync();
        _events.Invalidate();
    });

    private Task RunAsync(Func<SqliteConnection, Task> action) => RunAsync(async connection =>
    {
        await action(connection);
        return true;
    });

    // The index is only a copy of what is on the disk. A file that SQLite calls damaged is put aside, and the action
    // runs again on a new one.
    private async Task<T> RunAsync<T>(Func<SqliteConnection, Task<T>> action)
    {
        try
        {
            return await OpenAndRunAsync();
        }
        catch (SqliteException ex) when (IsDamaged(ex))
        {
            await PutDatabaseAsideAsync(ex);
            return await OpenAndRunAsync();
        }

        async Task<T> OpenAndRunAsync()
        {
            await EnsureInitializedAsync();

            await using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync();
            return await action(connection);
        }
    }

    // SQLITE_CORRUPT and SQLITE_NOTADB. A full disk or a busy or read-only file is no reason to give up the index.
    private static bool IsDamaged(SqliteException ex) => ex.SqliteErrorCode is 11 or 26;

    private async Task PutDatabaseAsideAsync(SqliteException reason)
    {
        await _initializationGate.WaitAsync();
        try
        {
            if (_wasPutAside)
                return; // by a request that ran at the same time, or the new one is damaged as well: then it is the disk

            var databasePath = DatabasePath;
            var keptPath = databasePath + ".corrupt";
            for (var i = 2; File.Exists(keptPath); i++)
                keptPath = $"{databasePath}.corrupt{i}";

            Log.Error(reason, "The clip index {DatabasePath} is damaged. It is moved to {KeptPath}, and a new one is filled from the clips folder.", databasePath, keptPath);
            SqliteConnection.ClearAllPools();
            File.Move(databasePath, keptPath);
            if (File.Exists(databasePath + "-wal"))
                File.Move(databasePath + "-wal", keptPath + "-wal");
            File.Delete(databasePath + "-shm");
            _wasPutAside = true;
            _initialized = false;
        }
        finally
        {
            _initializationGate.Release();
        }

        DatabaseReplaced?.Invoke();
    }

    private async Task EnsureInitializedAsync()
    {
        var databasePath = DatabasePath;
        if (_initialized && string.Equals(_initializedDatabasePath, databasePath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        await _initializationGate.WaitAsync();
        try
        {
            databasePath = DatabasePath;
            if (_initialized && string.Equals(_initializedDatabasePath, databasePath, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var directory = Path.GetDirectoryName(databasePath);
            if (!string.IsNullOrWhiteSpace(directory) && !Directory.Exists(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var connection = new SqliteConnection(ConnectionString);
            await connection.OpenAsync();

            await using (var pragma = connection.CreateCommand())
            {
                // WAL keeps readers unblocked while writers commit. synchronous=NORMAL is safe with WAL
                // (durability preserved on clean shutdown; risks only the last txn on a crash) and
                // removes per-write fsync stalls during heavy indexing. cache_size=-20000 = 20 MiB.
                pragma.CommandText =
                    "PRAGMA journal_mode=WAL;" +
                    "PRAGMA synchronous=NORMAL;" +
                    "PRAGMA temp_store=MEMORY;" +
                    "PRAGMA cache_size=-20000;";
                await pragma.ExecuteNonQueryAsync();
            }

            await using (var command = connection.CreateCommand())
            {
                command.CommandText = @"CREATE TABLE IF NOT EXISTS video_files (
                        file_path TEXT PRIMARY KEY,
                        directory_path TEXT,
                        event_folder TEXT,
                        clip_type INTEGER NOT NULL,
                        start_ticks INTEGER NOT NULL,
                        camera INTEGER NOT NULL,
                        duration_ticks INTEGER NOT NULL,
                        is_encrypted INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE IF NOT EXISTS event_reasons (directory_path TEXT PRIMARY KEY, reason TEXT NOT NULL)";
                await command.ExecuteNonQueryAsync();
            }

            // Migrate databases created before the is_encrypted column existed.
            await EnsureColumnAsync(connection, "video_files", "is_encrypted", "INTEGER NOT NULL DEFAULT 0");

            // NULL = event.json not read yet, also after someone used v0.7.0 again. 0/0 = it names no usable place.
            await EnsureColumnAsync(connection, "event_reasons", "latitude", "REAL");
            await EnsureColumnAsync(connection, "event_reasons", "longitude", "REAL");
            await EnsureColumnAsync(connection, "event_reasons", "event_ticks", "INTEGER");

            // Create indexes for pagination and filtering performance
            await using (var indexCommand = connection.CreateCommand())
            {
                indexCommand.CommandText = @"
                    CREATE INDEX IF NOT EXISTS idx_video_files_clip_type ON video_files(clip_type);
                    CREATE INDEX IF NOT EXISTS idx_video_files_start_ticks ON video_files(start_ticks DESC);
                    CREATE INDEX IF NOT EXISTS idx_video_files_type_date ON video_files(clip_type, start_ticks DESC);
                ";
                await indexCommand.ExecuteNonQueryAsync();
            }

            // Needs some room for a large library. The list works without it too, only slower.
            try
            {
                await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
                await using var upgrade = connection.CreateCommand();
                upgrade.Transaction = transaction;
                // Holds everything LoadEventsAsync reads, so it does not visit every row of the table. The first two are
                // what older versions used instead.
                upgrade.CommandText = @"
                    DROP INDEX IF EXISTS idx_video_files_event_folder;
                    DROP INDEX IF EXISTS idx_video_files_directory_path;
                    CREATE INDEX IF NOT EXISTS idx_video_files_event_segments ON video_files(directory_path, clip_type, start_ticks, is_encrypted);
                ";
                await upgrade.ExecuteNonQueryAsync();

                if (await GetVersionAsync(connection, transaction) < DurationsRepaired)
                {
                    await RepairDurationsAsync(connection, transaction);
                    await SetVersionAsync(connection, DurationsRepaired, transaction);
                }

                await transaction.CommitAsync();
            }
            catch (SqliteException ex) when (!IsDamaged(ex))
            {
                Log.Warning(ex, "The clip index could not be upgraded and is used as it is. Is the disk of {DatabasePath} full?", databasePath);
            }

            _events.Invalidate();
            _initialized = true;
            _initializedDatabasePath = databasePath;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to initialize clip index database at {DatabasePath}", databasePath);
            throw;
        }
        finally
        {
            _initializationGate.Release();
        }
    }

    // Before v0.2.0 the "59.97" of ffprobe was stored as 59 s and 97 ms, and the cameras are lined up by their durations.
    // An event is that old when all its rows have whole milliseconds below 100. For a single row that is chance in one
    // of a hundred, so events with very few files are left alone.
    private static async Task RepairDurationsAsync(SqliteConnection connection, SqliteTransaction transaction)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = @"
            UPDATE video_files SET duration_ticks = duration_ticks + 9 * (duration_ticks % 10000000)
            WHERE is_encrypted = 0 AND directory_path IN (
                SELECT directory_path FROM video_files WHERE is_encrypted = 0 GROUP BY directory_path
                HAVING COUNT(*) >= 4 AND MAX(duration_ticks % 10000000) < 1000000 AND MAX(duration_ticks % 10000) = 0)";
        var repaired = await command.ExecuteNonQueryAsync();
        if (repaired > 0)
            Log.Information("Repaired the durations of {Count} files that a version before v0.2.0 had indexed.", repaired);
    }

    private static async Task EnsureColumnAsync(SqliteConnection connection, string table, string column, string definition)
    {
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = $"PRAGMA table_info({table})";
        await using (var reader = await pragma.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        await using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition}";
        await alter.ExecuteNonQueryAsync();
    }

    internal static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        var normalized = path.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        return normalized.TrimEnd(Path.DirectorySeparatorChar);
    }

    private static VideoFile MapVideoFile(SqliteDataReader reader)
    {
        var filePath = reader.GetString(0);
        return new VideoFile
        {
            FilePath = filePath,
            Url = VideoFile.BuildApiUrl(filePath),
            EventFolderName = reader.IsDBNull(1) ? null : reader.GetString(1),
            ClipType = (ClipType)reader.GetInt32(2),
            StartDate = new DateTime(reader.GetInt64(3)),
            Camera = (Cameras)reader.GetInt32(4),
            Duration = TimeSpan.FromTicks(reader.GetInt64(5)),
            IsEncrypted = reader.GetInt32(6) != 0
        };
    }
}
