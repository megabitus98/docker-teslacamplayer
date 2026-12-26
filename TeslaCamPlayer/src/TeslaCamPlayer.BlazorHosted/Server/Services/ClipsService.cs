using Newtonsoft.Json;
using Serilog;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public partial class ClipsService : IClipsService
{
    private const string NoThumbnailImageUrl = "/img/no-thumbnail.png";
    private static readonly Regex FileNameRegex = FileNameRegexGenerated();
    private readonly SharedLoad<Clip[]> _library;

    // event.json and thumb.png sit on the (slow) media disk, and every page of the list needs them.
    private const int MaxConcurrentEventMetaReads = 8;
    private readonly ConcurrentDictionary<string, (Event EventInfo, string ThumbnailUrl)> _eventMeta = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _eventMetaReads = new(MaxConcurrentEventMetaReads);

    private readonly ISettingsProvider _settingsProvider;
    private readonly IFfProbeService _ffProbeService;
    private readonly SemaphoreSlim _ffprobeSemaphore;
    private readonly IRefreshProgressService _refreshProgressService;
    private readonly IClipIndexRepository _clipIndexRepository;
    private readonly IClipDecryptionService _clipDecryptionService;
    private readonly MinimapRouteStore _routeStore;

    // State for background progressive refresh
    private readonly object _refreshGate = new();
    private bool _refreshRequested;
    private bool _refreshRunning;

    // How many passes over the events with an unread event.json are running: one of a refresh, and the one at the start
    private int _eventReads;

    // Until the start got to them (or its refresh failed), nobody knows whether places are missing
    private volatile bool _isStarting = true;

    // A refresh during the pass at the start would read the same files once more, and leave no reads for the list
    private readonly SemaphoreSlim _eventReadPass = new(1);

    private enum RefreshMode { Incremental, Full }

    public ClipsService(
        ISettingsProvider settingsProvider,
        IFfProbeService ffProbeService,
        IRefreshProgressService refreshProgressService,
        IClipIndexRepository clipIndexRepository,
        IClipDecryptionService clipDecryptionService,
        MinimapRouteStore routeStore)
    {
        _settingsProvider = settingsProvider;
        _ffProbeService = ffProbeService;
        _refreshProgressService = refreshProgressService;
        _clipIndexRepository = clipIndexRepository;
        _clipDecryptionService = clipDecryptionService;
        _routeStore = routeStore;
        _library = new SharedLoad<Clip[]>(LoadLibraryAsync);
        _clipIndexRepository.DatabaseReplaced += () => _ = StartRefreshAsync();
        // Native MP4 mvhd parsing reads ~64 KiB from each file. On spinning-disk arrays, more
        // concurrent random reads cause head thrashing rather than parallelism — match
        // ProcessorCount, which empirically balances CPU-bound parse work and disk seek pressure.
        int semaphoreCount = Environment.ProcessorCount;
        _ffprobeSemaphore = new SemaphoreSlim(semaphoreCount);
    }

    public void InvalidateCache()
        => _library.Invalidate();

    public async Task RemoveEventAsync(string eventDir)
    {
        try
        {
            await _clipIndexRepository.RemoveByDirectoriesAsync(new[] { eventDir });
        }
        catch (Exception ex)
        {
            // Cache rebuilds prune missing directories, so a failed removal self-heals later.
            Log.Error(ex, "Failed to remove deleted event {Path} from clip index.", eventDir);
        }

        _eventMeta.TryRemove(eventDir, out _);
        _library.Invalidate();
    }

    private async Task<Clip[]> LoadLibraryAsync()
    {
        IReadOnlyList<VideoFile> stored;
        try
        {
            stored = await _clipIndexRepository.LoadVideoFilesAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to read clip cache from SQLite database.");
            return null;
        }

        if (stored == null || stored.Count == 0)
        {
            return null;
        }

        var cache = PruneMissingEventClips(await BuildClipCacheAsync(stored), out var prunedDirectories);

        // Everything gone at once is an unmounted share, not a deletion: keep the index.
        if (prunedDirectories.Length > 0 && cache.Any(clip => clip.DirectoryPath != null))
        {
            try
            {
                await _clipIndexRepository.RemoveByDirectoriesAsync(prunedDirectories);
            }
            catch (Exception pruneEx)
            {
                Log.Error(pruneEx, "Failed to prune missing clip directories from cache database.");
            }
        }

        return cache;
    }

    public async Task<Clip[]> GetClipsAsync(bool refreshCache = false)
    {
        var clips = await _library.GetAsync();

        // Null means nothing is indexed yet, which is a reason to start as well
        if (refreshCache || clips == null)
            await StartRefreshAsync();

        // Ensure we always return a non-null array for the first paint
        return clips ?? Array.Empty<Clip>();
    }

    public async Task StartRefreshAsync()
    {
        // Incremental is a fast pass that only adds files newer than the latest in the DB.
        // When the DB is empty, it has nothing to skip past — the queued full refresh handles
        // the initial population. Running both on cold start would full-refresh twice.
        var isEmpty = !(await _clipIndexRepository.GetMaxStartTicksAsync()).HasValue;
        lock (_refreshGate)
        {
            _refreshRequested = true;
            if (_refreshRunning)
                return; // the running one starts over at its end: it may have listed the files before the new ones came

            _refreshRunning = true;
        }

        _ = Task.Run(() => RefreshUntilUpToDateAsync(isEmpty));
    }

    public async Task CompleteIndexAsync()
    {
        if (!await _clipIndexRepository.IsCompleteAsync() || !(await _clipIndexRepository.GetMaxStartTicksAsync()).HasValue)
        {
            await StartRefreshAsync();
            return;
        }

        try
        {
            await StoreEventReasonsAsync();
        }
        finally
        {
            _isStarting = false;
        }
    }

    private async Task RefreshUntilUpToDateAsync(bool isEmpty)
    {
        while (true)
        {
            lock (_refreshGate)
            {
                if (!_refreshRequested)
                {
                    _refreshRunning = false;
                    return;
                }

                _refreshRequested = false;
            }

            if (!isEmpty)
                await RefreshCacheWorkerAsync(RefreshMode.Incremental);
            await RefreshCacheWorkerAsync(RefreshMode.Full);
            isEmpty = false;
        }
    }

    public async Task<Clip> GetClipByDirectoryAsync(string directoryPath)
    {
        var indexedEvent = await _clipIndexRepository.FindEventAsync(Path.TrimEndingDirectorySeparator(directoryPath));
        return indexedEvent == null ? null : await BuildClipAsync(indexedEvent);
    }

    public async Task<ClipPagedResponse> GetClipsPagedAsync(
        int skip,
        int take,
        ClipType[]? clipTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        EventKind[]? kinds = null)
    {
        // Get total count for pagination
        var totalCount = await _clipIndexRepository.GetTotalEventCountAsync(clipTypes, fromDate, toDate, kinds);

        if (totalCount == 0)
        {
            return new ClipPagedResponse
            {
                Items = Array.Empty<Clip>(),
                TotalCount = 0
            };
        }

        // Get paginated event folders
        var eventFolders = await _clipIndexRepository.GetDistinctEventFoldersPagedAsync(
            skip, take, clipTypes, fromDate, toDate, kinds);

        if (eventFolders.Count == 0)
        {
            return new ClipPagedResponse
            {
                Items = Array.Empty<Clip>(),
                TotalCount = totalCount
            };
        }

        // In the order of the event folders (already sorted by latest date)
        var clips = await Task.WhenAll(eventFolders.Select(BuildClipAsync));

        return new ClipPagedResponse
        {
            Items = clips.Where(clip => clip != null).ToArray(),
            TotalCount = totalCount
        };
    }

    public async Task<DateTime[]> GetAvailableDatesAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null)
    {
        var dates = await _clipIndexRepository.GetAvailableDatesAsync(clipTypes, kinds);
        return dates.ToArray();
    }

    public async Task<int> GetClipIndexByDateAsync(DateTime date, ClipType[]? clipTypes = null, EventKind[]? kinds = null)
    {
        return await _clipIndexRepository.GetEventIndexByDateAsync(date, clipTypes, kinds);
    }

    public async Task<EventLocationsResponse> GetEventLocationsAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null)
    {
        // Asked before the index: the other way round, the last places could be missing without a word
        var isReading = _isStarting || Volatile.Read(ref _eventReads) > 0;
        var locations = await _clipIndexRepository.GetEventLocationsAsync(clipTypes, kinds);
        locations.IsReading = isReading;
        return locations;
    }

    private async Task<Clip> BuildClipAsync(EventFolderInfo indexedEvent)
    {
        var videoFiles = await _clipIndexRepository.LoadVideoFilesAsync(indexedEvent);
        return videoFiles.Count == 0
            ? null
            : await BuildClipFromEventVideosAsync(videoFiles, indexedEvent.ClipType, indexedEvent.EventPath);
    }

    private async Task<Clip> BuildClipFromEventVideosAsync(IReadOnlyList<VideoFile> eventVideoFiles, ClipType clipType, string eventFolderPath)
    {
        var segments = BuildSegmentsByStartDate(eventVideoFiles);
        var hasNoMeta = clipType == ClipType.Recent || eventVideoFiles.Any(v => v.IsEncrypted);
        var (eventInfo, thumbnailUrl) = await GetEventMetaAsync(eventFolderPath, hasNoMeta);

        return new Clip(clipType, segments)
        {
            DirectoryPath = eventFolderPath,
            Event = eventInfo,
            ThumbnailUrl = thumbnailUrl
        };
    }

    private static ClipVideoSegment[] BuildSegmentsByStartDate(IEnumerable<VideoFile> eventVideoFiles)
        => eventVideoFiles
            .GroupBy(v => v.StartDate)
            .Select(g => BuildSegment(g.First(), g))
            .ToArray();

    // The files of a minute end together, so the longest one started first and covers all of it.
    private static ClipVideoSegment BuildSegment(VideoFile anchor, IEnumerable<VideoFile> segmentVideos)
        => new()
        {
            StartDate = anchor.StartDate,
            EndDate = anchor.StartDate.Add(segmentVideos.Max(v => v.Duration)),
            CameraFront = segmentVideos.FirstOrDefault(v => v.Camera == Cameras.Front),
            CameraLeftRepeater = segmentVideos.FirstOrDefault(v => v.Camera == Cameras.LeftRepeater),
            CameraRightRepeater = segmentVideos.FirstOrDefault(v => v.Camera == Cameras.RightRepeater),
            CameraLeftBPillar = segmentVideos.FirstOrDefault(v => v.Camera == Cameras.LeftBPillar),
            CameraRightBPillar = segmentVideos.FirstOrDefault(v => v.Camera == Cameras.RightBPillar),
            CameraBack = segmentVideos.FirstOrDefault(v => v.Camera == Cameras.Back)
        };

    // Encrypted events keep a generic thumbnail and no metadata: event.json and thumb.png are
    // wrapped for the in-car recipient only and can't be decrypted off-vehicle.
    private async Task<(Event EventInfo, string ThumbnailUrl)> GetEventMetaAsync(string eventFolderPath, bool hasNoMeta)
    {
        if (hasNoMeta)
        {
            return (null, NoThumbnailImageUrl);
        }

        if (_eventMeta.TryGetValue(eventFolderPath, out var cached))
        {
            return cached;
        }

        return await ReadFromMediaAsync(() => ReadEventMeta(eventFolderPath));
    }

    private async Task<T> ReadFromMediaAsync<T>(Func<T> read)
    {
        await _eventMetaReads.WaitAsync();
        try
        {
            // On its own thread: a busy disk blocks each read for a long time, and the thread pool is
            // what serves the video streams.
            return await Task.Factory.StartNew(
                read,
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        finally
        {
            _eventMetaReads.Release();
        }
    }

    private (Event EventInfo, string ThumbnailUrl) ReadEventMeta(string eventFolderPath)
    {
        var eventInfo = TryReadEvent(Path.Combine(eventFolderPath, "event.json"));
        var thumbnailPath = Path.Combine(eventFolderPath, "thumb.png");
        var hasThumbnail = File.Exists(thumbnailPath);
        var meta = (eventInfo, hasThumbnail
            ? $"/Api/Thumbnail/{Uri.EscapeDataString(thumbnailPath)}"
            : NoThumbnailImageUrl);

        // Anything missing may still be on its way (event being copied, disk hiccup): look again next time.
        if (eventInfo != null && hasThumbnail)
        {
            _eventMeta[eventFolderPath] = meta;
        }

        return meta;
    }

    private async Task RefreshCacheWorkerAsync(RefreshMode mode)
    {
        _eventMeta.Clear();
        try
        {
            await _clipIndexRepository.SetCompleteAsync(false);
            if (mode == RefreshMode.Incremental)
            {
                await RefreshIncrementalAsync();
            }
            else
            {
                await RefreshFullAsync();
            }

            await StoreEventReasonsAsync();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Event indexing ({Mode}) failed with an unhandled exception.", mode);
        }
        finally
        {
            // Not after the first of the two: it lists only the newest events, and the others are still to come
            if (mode == RefreshMode.Full)
                _isStarting = false;
            _library.Invalidate();
            _refreshProgressService.Complete();
        }
    }

    // The filter needs the reason of every event, and the map its place and time. Reading thousands of small files takes a while on
    // a hard disk, so it is done once per event. Without that file (still being copied?) the event is asked for again next time.
    private async Task StoreEventReasonsAsync()
    {
        Interlocked.Increment(ref _eventReads);
        await _eventReadPass.WaitAsync();
        try
        {
            await StoreEventReasonsAsync(await _clipIndexRepository.GetDirectoriesWithoutReasonAsync());
        }
        finally
        {
            _eventReadPass.Release();
            Interlocked.Decrement(ref _eventReads);
        }
    }

    private async Task StoreEventReasonsAsync(IEnumerable<string> eventDirectories)
    {
        foreach (var directories in eventDirectories.Chunk(500))
        {
            // In four parts, half of the reads that are allowed, so that the pages of the list do not wait behind these
            var reasons = await Task.WhenAll(directories.Chunk(125).Select(part => ReadFromMediaAsync(() => part
                .Select(directory => (directory, eventInfo: TryReadEvent(Path.Combine(directory, "event.json"))))
                .Where(read => read.eventInfo != null)
                .ToList())));
            await _clipIndexRepository.SaveReasonsAsync(reasons.SelectMany(part => part).ToList());
        }
    }

    private async Task RefreshIncrementalAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        var settings = _settingsProvider.Settings;

        var maxTicks = await _clipIndexRepository.GetMaxStartTicksAsync();
        if (!maxTicks.HasValue)
        {
            // StartRefreshAsync skips Incremental on cold start, but stay defensive in case some
            // other caller triggers it without a queued Full behind it.
            Log.Information("Incremental refresh: no existing data in database; deferring to full refresh.");
            return;
        }

        var cutoff = new DateTime(maxTicks.Value).AddHours(-1);
        Log.Information("Incremental refresh: scanning for events since {Cutoff}.", cutoff);

        var candidatePaths = EnumerateCandidatePathsSince(settings, cutoff);
        var totalCandidates = candidatePaths.Count;
        Log.Information("Incremental refresh: found {CandidateCount} candidate video files since {Cutoff}.", totalCandidates, cutoff);

        if (totalCandidates == 0)
        {
            Log.Information("Incremental refresh: no new files found. Completed in {Elapsed}.", stopwatch.Elapsed);
            return;
        }

        var indexedPaths = await _clipIndexRepository.GetAllFilePathsAsync();
        _refreshProgressService.Start(totalCandidates, "incremental");

        var batchResults = await ProcessBatchInternalAsync(SkipIndexed(candidatePaths, indexedPaths).ToList());

        if (batchResults.Count > 0)
        {
            await _clipIndexRepository.UpsertVideoFilesAsync(batchResults);
        }

        stopwatch.Stop();
        Log.Information(
            "Incremental refresh completed in {Elapsed}. Processed {ProcessedCount} files, {NewCount} new/updated.",
            stopwatch.Elapsed,
            totalCandidates,
            batchResults.Count);
    }

    private async Task RefreshFullAsync()
    {
        var stopwatch = Stopwatch.StartNew();
        var settings = _settingsProvider.Settings;
        var initialBatchSize = Math.Max(settings.IndexingBatchSize, settings.IndexingMinBatchSize);
        var minBatchSize = Math.Max(1, settings.IndexingMinBatchSize);

        var candidatePaths = EnumerateCandidatePaths(settings);
        var totalCandidates = candidatePaths.Count;
        Log.Information(
            "Full event indexing started with {CandidateCount} candidate video files. Target batch size {BatchSize}, minimum batch size {MinBatchSize}, memory threshold {MemoryThreshold:P2}.",
            totalCandidates,
            initialBatchSize,
            minBatchSize,
            settings.IndexingMaxMemoryUtilization);

        // Get all currently indexed paths to skip known files now and detect stale entries later
        var indexedPaths = await _clipIndexRepository.GetAllFilePathsAsync();

        _refreshProgressService.Start(totalCandidates, "full");

        var candidatePathSet = new HashSet<string>(candidatePaths, StringComparer.OrdinalIgnoreCase);
        var aggregatedResults = new List<VideoFile>();
        var pendingPaths = new List<string>(initialBatchSize);
        var currentBatchSize = initialBatchSize;
        var batchNumber = 0;

        foreach (var path in SkipIndexed(candidatePaths, indexedPaths))
        {
            pendingPaths.Add(path);

            while (pendingPaths.Count >= currentBatchSize)
            {
                batchNumber++;
                currentBatchSize = await ExecuteBatchAsync(
                    batchNumber,
                    pendingPaths,
                    currentBatchSize,
                    minBatchSize,
                    aggregatedResults,
                    settings,
                    CancellationToken.None);
            }
        }

        // More than one round when a lack of memory made the batch smaller
        while (pendingPaths.Count > 0)
        {
            batchNumber++;
            currentBatchSize = await ExecuteBatchAsync(
                batchNumber,
                pendingPaths,
                Math.Min(currentBatchSize, pendingPaths.Count),
                minBatchSize,
                aggregatedResults,
                settings,
                CancellationToken.None);
        }

        // Remove stale entries (files in DB but no longer on disk)
        // Not a single clip is what an unmounted share looks like, also with the empty folders that older containers left in
        // the bare mount point. Rebuilding a large index takes hours. Only the last event may just be gone.
        var rootPath = Path.GetFullPath(settings.ClipsRootPath);
        var isUnmounted = totalCandidates == 0 &&
            (!Directory.Exists(rootPath) || !Directory.EnumerateDirectories(rootPath).Any() ||
             indexedPaths.Select(Path.GetDirectoryName).Distinct().Skip(1).Any());
        var stalePaths = indexedPaths
            .Where(p => !candidatePathSet.Contains(p))
            .GroupBy(Path.GetDirectoryName)
            // The scan leaves out what cannot be read, but it is not gone
            .Where(files => !(PathSafety.IsUnder(rootPath, files.Key) && (isUnmounted || IsUnreadable(files.Key))))
            .SelectMany(files => files)
            .ToList();
        if (stalePaths.Count > 0)
        {
            Log.Information("Full refresh: removing {StaleCount} stale entries from database.", stalePaths.Count);
            await _clipIndexRepository.RemoveByFilePathsAsync(stalePaths);
            foreach (var directory in stalePaths.Select(Path.GetDirectoryName).Distinct().Where(d => !Directory.Exists(d)))
            {
                _routeStore.Remove(directory);
            }
        }

        if (totalCandidates > 0)
            await _clipIndexRepository.SetCompleteAsync(true);

        stopwatch.Stop();

        var totalEventCount = aggregatedResults
            .Select(v => v?.EventFolderName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        Log.Information(
            "Full event indexing completed in {Elapsed}. Indexed {VideoCount} new video files across {EventCount} events using {BatchCount} batches. Removed {StaleCount} stale entries.",
            stopwatch.Elapsed,
            aggregatedResults.Count,
            totalEventCount,
            batchNumber,
            stalePaths.Count);
    }

    private async Task<int> ExecuteBatchAsync(
        int batchNumber,
        List<string> pendingPaths,
        int requestedBatchSize,
        int minBatchSize,
        List<VideoFile> aggregateResults,
        Settings settings,
        CancellationToken cancellationToken)
    {
        var (targetBatchSize, snapshotBefore) = await PrepareBatchAsync(
            Math.Max(minBatchSize, requestedBatchSize),
            minBatchSize,
            batchNumber,
            settings,
            cancellationToken);

        var actualCount = Math.Min(targetBatchSize, pendingPaths.Count);
        if (actualCount == 0)
        {
            return targetBatchSize;
        }

        var batchPaths = pendingPaths.GetRange(0, actualCount);
        pendingPaths.RemoveRange(0, actualCount);

        Log.Information(
            "Batch {BatchNumber} starting: {FileCount} files. WorkingSet={WorkingSetMb:F2} MB, Managed={ManagedMb:F2} MB, Available={AvailableMb:F2} MB, Utilization={Utilization:P2} (threshold {Threshold:P2}).",
            batchNumber,
            batchPaths.Count,
            snapshotBefore.WorkingSetInMegabytes,
            snapshotBefore.ManagedMemoryInMegabytes,
            snapshotBefore.AvailableMemoryInMegabytes,
            snapshotBefore.Utilization,
            settings.IndexingMaxMemoryUtilization);

        var batchResults = await ProcessBatchInternalAsync(batchPaths);

        var batchEventCount = batchResults
            .Select(v => v?.EventFolderName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        aggregateResults.AddRange(batchResults);

        if (batchResults.Count > 0)
        {
            await _clipIndexRepository.UpsertVideoFilesAsync(batchResults);
            // Not only at the end: the first indexing of a large library takes hours, and the filter is used before that
            await StoreEventReasonsAsync(batchResults
                .Where(v => v.ClipType != ClipType.Recent && !v.IsEncrypted)
                .Select(v => Path.GetDirectoryName(v.FilePath))
                .Distinct());
        }

        var snapshotAfter = CaptureMemorySnapshot();

        Log.Information(
            "Batch {BatchNumber} completed: indexed {VideoCount} videos ({EventCount} events). WorkingSet={WorkingSetMb:F2} MB, Managed={ManagedMb:F2} MB, Available={AvailableMb:F2} MB, Utilization={Utilization:P2}.",
            batchNumber,
            batchResults.Count,
            batchEventCount,
            snapshotAfter.WorkingSetInMegabytes,
            snapshotAfter.ManagedMemoryInMegabytes,
            snapshotAfter.AvailableMemoryInMegabytes,
            snapshotAfter.Utilization);

        return targetBatchSize;
    }

    private async Task<(int BatchSize, MemorySnapshot Snapshot)> PrepareBatchAsync(
        int requestedBatchSize,
        int minBatchSize,
        int batchNumber,
        Settings settings,
        CancellationToken cancellationToken)
    {
        var adjustedBatchSize = Math.Max(minBatchSize, requestedBatchSize);

        while (true)
        {
            var snapshot = CaptureMemorySnapshot();
            var isMinimumBatch = adjustedBatchSize == minBatchSize;

            if (settings.IndexingMaxMemoryUtilization <= 0 || snapshot.Utilization <= settings.IndexingMaxMemoryUtilization)
            {
                return (adjustedBatchSize, snapshot);
            }

            if (!isMinimumBatch)
            {
                var reducedBatchSize = Math.Max(minBatchSize, adjustedBatchSize / 2);
                Log.Warning(
                    "Batch {BatchNumber}: memory utilization {Utilization:P2} exceeds threshold {Threshold:P2}. Reducing batch size from {CurrentSize} to {ReducedSize}.",
                    batchNumber,
                    snapshot.Utilization,
                    settings.IndexingMaxMemoryUtilization,
                    adjustedBatchSize,
                    reducedBatchSize);
                adjustedBatchSize = reducedBatchSize;
            }
            else
            {
                Log.Warning(
                    "Batch {BatchNumber}: memory utilization {Utilization:P2} exceeds threshold {Threshold:P2}. Pausing for {DelaySeconds}s to recover.",
                    batchNumber,
                    snapshot.Utilization,
                    settings.IndexingMaxMemoryUtilization,
                    settings.IndexingMemoryRecoveryDelaySeconds);
                await Task.Delay(TimeSpan.FromSeconds(settings.IndexingMemoryRecoveryDelaySeconds), cancellationToken);
            }

            PerformGarbageCollection($"memory-pressure (batch {batchNumber})");

            // One pause per batch. Waiting for the threshold instead can wait forever, because memory
            // that is still in use here is not going to be released by an indexer that stands still.
            if (isMinimumBatch)
            {
                return (adjustedBatchSize, snapshot);
            }
        }
    }

    private async Task<List<VideoFile>> ProcessBatchInternalAsync(List<string> batchPaths)
    {
        var tasks = batchPaths
            .Select(ProcessVideoFileAsync)
            .ToArray();

        var processed = await Task.WhenAll(tasks);
        return processed
            .Where(v => v != null)
            .ToList();
    }

    private async Task<VideoFile> ProcessVideoFileAsync(string path)
    {
        try
        {
            var match = FileNameRegex.Match(path);
            if (!match.Success)
            {
                Log.Debug("Skipping video file that does not match expected naming pattern: {Path}", path);
                return null;
            }

            return await TryParseVideoFileAsync(path, match);
        }
        finally
        {
            _refreshProgressService.Increment();
        }
    }

    // Leaves out folders that cannot be read, like lost+found
    private static EnumerationOptions ScanOptions(bool recurse = false)
        => new() { RecurseSubdirectories = recurse, AttributesToSkip = 0 };

    // Events deleted over the network lie in the recycle bin of the share, and its snapshots hold every event once more:
    // .Recycle.Bin, .Trash-1000 (all hidden folders are left out), #recycle, @Recycle, $RECYCLE.BIN, #snapshot, @Recently-Snapshot
    private static readonly Regex RecycleBinRegex = new(
        @"[\\/](?:\.[^\\/]*|[#@$](?:recycle(?:\.bin)?|(?:recently-)?snapshot))[\\/]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsUnreadable(string directory)
    {
        try
        {
            Directory.EnumerateFileSystemEntries(directory).GetEnumerator().Dispose();
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return true;
        }
    }

    private List<string> EnumerateCandidatePaths(Settings settings)
    {
        var rootPath = settings.ClipsRootPath;
        Log.Information("Scanning for video files in {ClipsRootPath}...", rootPath);

        if (!Directory.Exists(rootPath))
        {
            Log.Warning("ClipsRootPath does not exist: {ClipsRootPath}", rootPath);
            return new List<string>();
        }

        foreach (var folder in Directory.EnumerateDirectories(rootPath).Where(IsUnreadable))
            Log.Warning("{Folder} is left out: the user this app runs as may not read it.", folder);

        // Decrypted copies are no events of their own when their folder lies inside the clips folder.
        var cachePath = string.IsNullOrWhiteSpace(settings.DecryptedCachePath) ? null : Path.GetFullPath(settings.DecryptedCachePath);
        var allMp4Files = Directory.EnumerateFiles(rootPath, "*.mp4", ScanOptions(recurse: true))
            .Where(path => !RecycleBinRegex.IsMatch(path, Path.TrimEndingDirectorySeparator(rootPath).Length))
            .Where(path => cachePath == null || !PathSafety.IsUnder(cachePath, path) || !ClipDecryptionService.IsDecryptedCopy(path, cachePath, rootPath))
            .ToList();
        Log.Information("Found {TotalMp4Count} .mp4 files in {ClipsRootPath}.", allMp4Files.Count, rootPath);

        if (allMp4Files.Count == 0)
            return new List<string>();

        var matched = new List<string>();
        var skippedSamples = new List<string>();

        foreach (var path in allMp4Files)
        {
            if (FileNameRegex.IsMatch(path))
            {
                matched.Add(path);
            }
            else if (skippedSamples.Count < 5)
            {
                skippedSamples.Add(path);
            }
        }

        if (skippedSamples.Count > 0)
        {
            Log.Warning(
                "Skipped {SkippedCount} .mp4 files that did not match the expected TeslaCam naming pattern. Samples: {Samples}",
                allMp4Files.Count - matched.Count,
                skippedSamples);
        }

        Log.Information("Matched {MatchedCount} of {TotalCount} .mp4 files to TeslaCam naming pattern.", matched.Count, allMp4Files.Count);

        return matched;
    }

    // Matches event folder names; HH-MM-SS suffix is optional to align with FileNameRegexGenerated.
    private static readonly Regex FolderTimestampRegex = new(
        @"^(?<year>20\d{2})\-(?<month>[0-1][0-9])\-(?<day>[0-3][0-9])(?:_(?<hour>[0-2][0-9])(?:\-(?<minute>[0-5][0-9])(?:\-(?<second>[0-5][0-9]))?)?)?$",
        RegexOptions.Compiled);

    private static readonly Regex FileTimestampRegex = new(
        @"(?<year>20\d{2})\-(?<month>[0-1][0-9])\-(?<day>[0-3][0-9])_(?<hour>[0-2][0-9])\-(?<minute>[0-5][0-9])\-(?<second>[0-5][0-9])\-(?:back|front|left_repeater|right_repeater|left_pillar|right_pillar|left_bpillar|right_bpillar|leftpillar|rightpillar)\.mp4$",
        RegexOptions.Compiled);

    private List<string> EnumerateCandidatePathsSince(Settings settings, DateTime cutoff)
    {
        var rootPath = settings.ClipsRootPath;
        Log.Information("Incremental scan: looking for files since {Cutoff} in {ClipsRootPath}...", cutoff, rootPath);

        if (!Directory.Exists(rootPath))
        {
            Log.Warning("ClipsRootPath does not exist: {ClipsRootPath}", rootPath);
            return new List<string>();
        }

        var matched = new List<string>();
        var clipTypeDirs = new[] { "SavedClips", "SentryClips", "RecentClips" };

        // Scan both the normal clip folders and the parallel EncryptedClips/ subtree.
        var scanRoots = clipTypeDirs
            .SelectMany(d => new[] { (dir: d, path: Path.Combine(rootPath, d)), (dir: d, path: Path.Combine(rootPath, "EncryptedClips", d)) })
            .ToList();

        foreach (var (clipTypeDir, clipTypePath) in scanRoots)
        {
            if (!Directory.Exists(clipTypePath))
                continue;

            if (clipTypeDir == "RecentClips")
            {
                // RecentClips has no event subfolders — files are directly in the folder
                foreach (var filePath in Directory.EnumerateFiles(clipTypePath, "*.mp4", ScanOptions()))
                {
                    var fileName = Path.GetFileName(filePath);
                    var fileMatch = FileTimestampRegex.Match(fileName);
                    if (!fileMatch.Success)
                        continue;

                    var fileDate = ParseTimestampFromMatch(fileMatch);
                    if (fileDate >= cutoff && FileNameRegex.IsMatch(filePath))
                    {
                        matched.Add(filePath);
                    }
                }
            }
            else
            {
                // SavedClips/SentryClips have event subfolders named with timestamps
                foreach (var eventDir in Directory.EnumerateDirectories(clipTypePath, "*", ScanOptions()))
                {
                    var folderName = Path.GetFileName(eventDir);
                    var folderMatch = FolderTimestampRegex.Match(folderName);
                    if (!folderMatch.Success)
                        continue;

                    var folderDate = ParseTimestampFromMatch(folderMatch);
                    if (folderDate < cutoff)
                        continue;

                    foreach (var filePath in Directory.EnumerateFiles(eventDir, "*.mp4", ScanOptions()))
                    {
                        if (FileNameRegex.IsMatch(filePath))
                        {
                            matched.Add(filePath);
                        }
                    }
                }
            }
        }

        Log.Information("Incremental scan: matched {MatchedCount} files since {Cutoff}.", matched.Count, cutoff);
        return matched;
    }

    // Files already in the index need no work: count them as processed and leave their rows alone.
    private IEnumerable<string> SkipIndexed(IEnumerable<string> candidatePaths, HashSet<string> indexedPaths)
    {
        foreach (var path in candidatePaths)
        {
            if (indexedPaths.Contains(path))
                _refreshProgressService.Increment();
            else
                yield return path;
        }
    }

    // Builds the clip timestamp from the master FileNameRegex's v*-prefixed groups.
    // Not mergeable with ParseTimestampFromMatch below: that one reads unprefixed group names
    // from the folder/file timestamp regexes.
    private static DateTime BuildStartDate(Match match)
        => new(
            int.Parse(match.Groups["vyear"].Value),
            int.Parse(match.Groups["vmonth"].Value),
            int.Parse(match.Groups["vday"].Value),
            int.Parse(match.Groups["vhour"].Value),
            int.Parse(match.Groups["vminute"].Value),
            int.Parse(match.Groups["vsecond"].Value));

    private static DateTime ParseTimestampFromMatch(Match match)
    {
        // Without a time, or with an impossible date: as late as it can be, so that the folder is looked into
        string Part(string name, string missing) => match.Groups[name].Success ? match.Groups[name].Value : missing;
        return DateTime.TryParseExact(
            Part("year", "") + Part("month", "") + Part("day", "") + Part("hour", "23") + Part("minute", "59") + Part("second", "59"),
            "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var timestamp)
            ? timestamp
            : DateTime.MaxValue;
    }

    private static void PerformGarbageCollection(string reason)
    {
        Log.Information("Invoking garbage collection ({Reason}).", reason);
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    private static MemorySnapshot CaptureMemorySnapshot()
    {
        using var process = Process.GetCurrentProcess();
        var workingSet = process.WorkingSet64;
        var managedMemory = GC.GetTotalMemory(forceFullCollection: false);
        var gcInfo = GC.GetGCMemoryInfo();
        var availableMemory = gcInfo.TotalAvailableMemoryBytes > 0
            ? gcInfo.TotalAvailableMemoryBytes
            : gcInfo.HighMemoryLoadThresholdBytes;
        // This process only: gcInfo.MemoryLoadBytes is the load of the whole machine, which indexing
        // slower or pausing does nothing about. The available memory respects a container limit.
        var utilization = availableMemory > 0
            ? (double)workingSet / availableMemory
            : 0d;

        return new MemorySnapshot(workingSet, managedMemory, availableMemory, utilization);
    }

    private static double BytesToMegabytes(long bytes)
        => bytes <= 0 ? 0d : bytes / 1024d / 1024d;

    private readonly struct MemorySnapshot
    {
        public MemorySnapshot(long workingSetBytes, long managedMemoryBytes, long availableMemoryBytes, double utilization)
        {
            WorkingSetBytes = workingSetBytes;
            ManagedMemoryBytes = managedMemoryBytes;
            AvailableMemoryBytes = availableMemoryBytes;
            Utilization = utilization;
        }

        public long WorkingSetBytes { get; }
        public long ManagedMemoryBytes { get; }
        public long AvailableMemoryBytes { get; }
        public double Utilization { get; }

        public double WorkingSetInMegabytes => BytesToMegabytes(WorkingSetBytes);
        public double ManagedMemoryInMegabytes => BytesToMegabytes(ManagedMemoryBytes);
        public double AvailableMemoryInMegabytes => BytesToMegabytes(AvailableMemoryBytes);
    }

    private async Task<Clip[]> BuildClipCacheAsync(IReadOnlyList<VideoFile> videoFiles)
    {
        var recentClips = GetRecentClips(videoFiles.Where(v => v.ClipType == ClipType.Recent).ToList());

        var eventClips = await Task.WhenAll(videoFiles
            .Where(v => !string.IsNullOrWhiteSpace(v.EventFolderName))
            .GroupBy(v => Path.GetDirectoryName(v.FilePath), StringComparer.OrdinalIgnoreCase)
            .Select(g => BuildClipFromEventVideosAsync(g.ToList(), g.First().ClipType, g.Key)));

        return eventClips
            .Where(clip => clip != null)
            .Concat(recentClips)
            .OrderByDescending(c => c.StartDate)
            .ToArray();
    }

    private Clip[] PruneMissingEventClips(Clip[] clips, out string[] removedDirectories)
    {
        removedDirectories = Array.Empty<string>();

        if (clips == null)
        {
            return Array.Empty<Clip>();
        }

        if (clips.Length == 0)
        {
            return clips;
        }

        var filtered = new List<Clip>(clips.Length);
        var missing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var clip in clips)
        {
            if (clip == null)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(clip.DirectoryPath))
            {
                filtered.Add(clip);
                continue;
            }

            if (Directory.Exists(clip.DirectoryPath) || IsUnreadable(clip.DirectoryPath))
            {
                filtered.Add(clip);
                continue;
            }

            if (missing.Add(SqliteClipIndexRepository.NormalizeDirectory(clip.DirectoryPath)))
            {
                Log.Information("Removed cached event at {DirectoryPath} because it no longer exists on disk.", clip.DirectoryPath);
            }
        }

        if (missing.Count == 0)
        {
            return clips;
        }

        removedDirectories = missing.ToArray();
        return filtered.ToArray();
    }

    private static IEnumerable<Clip> GetRecentClips(List<VideoFile> recentVideoFiles)
    {
        recentVideoFiles = recentVideoFiles.OrderByDescending(f => f.StartDate).ToList();

        var currentClipSegments = new List<ClipVideoSegment>();
        for (var i = 0; i < recentVideoFiles.Count;)
        {
            var currentVideoFile = recentVideoFiles[i];
            var segmentVideos = recentVideoFiles.Skip(i).TakeWhile(f => f.StartDate == currentVideoFile.StartDate).ToList();
            var segment = BuildSegment(currentVideoFile, segmentVideos);

            currentClipSegments.Add(segment);

            // Set i to the video after the last video in this clip segment, ie: the first video of the next segment.
            i += segmentVideos.Count;

            // No more recent video files
            if (i >= recentVideoFiles.Count)
            {
                yield return new Clip(ClipType.Recent, currentClipSegments.ToArray())
                {
                    ThumbnailUrl = NoThumbnailImageUrl
                };
                currentClipSegments.Clear();
                yield break;
            }

            // The next one is older. The list splits the drives by the same rule.
            if (segment.StartDate - recentVideoFiles[i].StartDate <= SqliteClipIndexRepository.MaxRecentGap)
                continue;

            yield return new Clip(ClipType.Recent, currentClipSegments.ToArray())
            {
                ThumbnailUrl = NoThumbnailImageUrl
            };
            currentClipSegments.Clear();
        }
    }

    private async Task<VideoFile> TryParseVideoFileAsync(string path, Match regexMatch)
    {
        try
        {
            return await ParseVideoFileAsync(path, regexMatch);
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to parse info for video file from path: {Path}", path);
            return null;
        }
    }

    private async Task<VideoFile> ParseVideoFileAsync(string path, Match regexMatch)
    {
        await _ffprobeSemaphore.WaitAsync();
        try
        {
            var clipType = ParseClipType(regexMatch);
            var camera = ParseCamera(regexMatch);

            var date = BuildStartDate(regexMatch);

            // Encrypted clips can't be probed by ffprobe. Index them as "locked" (no duration) so
            // they still appear in the timeline; they're decrypted on demand when the user opens them.
            var isEncrypted = EcryptfsDecryptor.IsEncryptedFile(path);
            TimeSpan duration;
            if (isEncrypted)
            {
                duration = TimeSpan.Zero;
            }
            else
            {
                var probed = await _ffProbeService.GetVideoFileDurationAsync(path);
                if (!probed.HasValue)
                {
                    Log.Error("Failed to get duration for video file {Path}", path);
                    return null;
                }

                duration = probed.Value;
            }

            var eventFolderName = clipType != ClipType.Recent
                ? regexMatch.Groups["event"].Value
                : null;

            return new VideoFile
            {
                FilePath = path,
                Url = VideoFile.BuildApiUrl(path),
                EventFolderName = eventFolderName,
                ClipType = clipType,
                StartDate = date,
                Camera = camera,
                Duration = duration,
                IsEncrypted = isEncrypted
            };
        }
        finally
        {
            _ffprobeSemaphore.Release();
        }
    }

    private static ClipType ParseClipType(Match regexMatch)
        => regexMatch.Groups["type"].Value switch
        {
            "RecentClips" => ClipType.Recent,
            "SavedClips" => ClipType.Saved,
            "SentryClips" => ClipType.Sentry,
            _ => ClipType.Unknown
        };

    private static Cameras ParseCamera(Match regexMatch)
        => regexMatch.Groups["camera"].Value switch
        {
            "back" => Cameras.Back,
            "front" => Cameras.Front,
            "left_repeater" => Cameras.LeftRepeater,
            "right_repeater" => Cameras.RightRepeater,
            // Support pillar camera file names (various common namings)
            "left_pillar" => Cameras.LeftBPillar,
            "right_pillar" => Cameras.RightBPillar,
            "left_bpillar" => Cameras.LeftBPillar,
            "right_bpillar" => Cameras.RightBPillar,
            "leftpillar" => Cameras.LeftBPillar,
            "rightpillar" => Cameras.RightBPillar,
            _ => Cameras.Unknown
        };

    /// <summary>
    /// Decrypts an encrypted event's clips (if needed) and rebuilds the <see cref="Clip"/> with the
    /// decrypted video URLs and real durations. Returns null when nothing playable came out (e.g. not
    /// connected, or only console-only files). Auth failures propagate as exceptions to the caller.
    /// </summary>
    public async Task<Clip> PrepareEncryptedEventAsync(string eventDir, CancellationToken cancellationToken = default, ICollection<FekError> errors = null)
    {
        errors ??= new List<FekError>();
        var result = await _clipDecryptionService.EnsureEventDecryptedAsync(eventDir, cancellationToken);
        foreach (var error in result.Errors)
            errors.Add(error);

        var videoFiles = new List<VideoFile>();
        foreach (var file in Directory.EnumerateFiles(eventDir, "*.mp4"))
        {
            var match = FileNameRegex.Match(file);
            if (!match.Success)
                continue;

            string playablePath;
            if (result.DecryptedBySource.TryGetValue(file, out var decrypted))
                playablePath = decrypted;
            else if (!EcryptfsDecryptor.IsEncryptedFile(file))
                playablePath = file; // already plaintext
            else
                continue; // encrypted but not decryptable (console-only / failed) — leave it out

            var videoFile = await BuildDecryptedVideoFileAsync(file, playablePath, match);
            if (videoFile != null)
                videoFiles.Add(videoFile);
            else
                errors.Add(new FekError(file, "The video cannot be read."));
        }

        if (videoFiles.Count == 0)
            return null;

        if (result.Status == DecryptStatus.NothingToDecrypt)
        {
            // The user has replaced the encrypted files by plain ones, which the index does not notice.
            await _clipIndexRepository.UpsertVideoFilesAsync(videoFiles);
            _library.Invalidate();
            if (await GetClipByDirectoryAsync(eventDir) is { IsEncrypted: false } plainClip)
                return plainClip;
        }

        var segments = BuildSegmentsByStartDate(videoFiles);
        return new Clip(videoFiles[0].ClipType, segments)
        {
            DirectoryPath = eventDir,
            Event = null,
            ThumbnailUrl = NoThumbnailImageUrl
        };
    }

    private async Task<VideoFile> BuildDecryptedVideoFileAsync(string sourcePath, string playablePath, Match match)
    {
        var duration = await _ffProbeService.GetVideoFileDurationAsync(playablePath);
        if (!duration.HasValue)
        {
            Log.Error("Failed to get duration for decrypted video file {Path}", playablePath);
            return null;
        }

        var clipType = ParseClipType(match);
        var eventFolderName = clipType != ClipType.Recent ? match.Groups["event"].Value : null;
        var date = BuildStartDate(match);

        return new VideoFile
        {
            // Point FilePath at the decrypted, playable file (not the encrypted /media source) so
            // server-side consumers like export feed ffmpeg readable bytes. A row with the path of a
            // decrypted copy is never stored in the index, only one of a file that is plain itself.
            FilePath = playablePath,
            Url = VideoFile.BuildApiUrl(playablePath),
            EventFolderName = eventFolderName,
            ClipType = clipType,
            StartDate = date,
            Camera = ParseCamera(match),
            Duration = duration.Value,
            IsEncrypted = false
        };
    }

    private static Event TryReadEvent(string path)
    {
        try
        {
            if (!File.Exists(path))
                return null;

            var json = File.ReadAllText(path);
            return JsonConvert.DeserializeObject<Event>(json);
        }
        catch (Exception e)
        {
            Log.Error(e, "Failed to read {EventJsonPath}", path);
            return null;
        }
    }

    /*
	 * \SavedClips\2023-06-16_17-18-06\2023-06-16_17-12-49-front.mp4"
	 * type = SavedClips
	 * event = 2023-06-16_17-18-06
	 * year = 2023
	 * month = 06
	 * day = 17
	 * hour = 18
	 * minute = 06
	 * vyear = 2023
	 * vmonth = 06
	 * vhour = 17
	 * vminute = 12
	 * vsecond = 49
	 * camera = front
	 */
    // Event folder timestamp components after the date are optional: some Tesla firmwares emit
    // folders like "2025-12-22" or "2025-12-22_16" without the full HH-MM-SS suffix.
    // Mirrors the upstream fix at TylerB260/docker-teslacamplayer@1991c9c1.
    [GeneratedRegex(@"(?:[\\/]|^)(?<type>(?:Recent|Saved|Sentry)Clips)(?:[\\/](?<event>(?<year>20\d{2})\-(?<month>[0-1][0-9])\-(?<day>[0-3][0-9])_?(?<hour>[0-2][0-9])?\-?(?<minute>[0-5][0-9])?\-?(?<second>[0-5][0-9])?))?[\\/](?<vyear>20\d{2})\-(?<vmonth>[0-1][0-9])\-(?<vday>[0-3][0-9])_(?<vhour>[0-2][0-9])\-(?<vminute>[0-5][0-9])\-(?<vsecond>[0-5][0-9])\-(?<camera>back|front|left_repeater|right_repeater|left_pillar|right_pillar|left_bpillar|right_bpillar|leftpillar|rightpillar)\.mp4")]
    private static partial Regex FileNameRegexGenerated();
}
