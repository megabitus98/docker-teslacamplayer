using Microsoft.AspNetCore.SignalR;
using Serilog;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Hubs;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public class ExportService : IExportService
{
    /// <summary>Jobs live in memory, so none of them survives a restart.</summary>
    public const string StoppedWithTheServer = "The server was restarted, which stopped this export. Please start it again.";

    private readonly ISettingsProvider _settingsProvider;
    private readonly IClipsService _clipsService;
    private readonly IHubContext<StatusHub> _hubContext;
    private readonly ISeiParserService _seiParser;
    private readonly IHudRendererService _hudRenderer;
    private readonly IFfmpegCapabilities _ffmpegCapabilities;
    private readonly IMinimapRouteService _minimapRouteService;
    private readonly IHostApplicationLifetime _lifetime;

    private readonly ConcurrentDictionary<string, ExportStatus> _status = new();
    private readonly ConcurrentDictionary<string, string> _outputs = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _cancellations = new();

    // A finished export does not change, so ffprobe looks at every file once. ponytail: deleted files stay in here
    // until the restart, about 200 bytes each.
    private readonly ConcurrentDictionary<(string Path, long Length, DateTime WrittenUtc), (string Location, string EventPath)> _metadata = new();

    private static ExportStatus CloneStatus(ExportStatus status)
        => status == null
            ? null
            : new ExportStatus
            {
                JobId = status.JobId,
                State = status.State,
                Percent = status.Percent,
                Eta = status.Eta,
                OutputUrl = status.OutputUrl,
                ErrorMessage = status.ErrorMessage
            };

    private void BroadcastStatus(string jobId, ExportStatus status, string reason)
    {
        if (string.IsNullOrWhiteSpace(jobId) || status == null)
        {
            return;
        }

        status.JobId ??= jobId;

        var snapshot = CloneStatus(status);
        snapshot.JobId = jobId;
        _status[jobId] = snapshot;

        if (string.Equals(reason, "progress", StringComparison.OrdinalIgnoreCase))
        {
            Log.Debug(
                "Broadcasting export progress. JobId={JobId}, Percent={Percent:F2}, Eta={Eta}",
                jobId,
                snapshot.Percent,
                snapshot.Eta);
        }
        else
        {
            Log.Information(
                "Broadcasting export status change. JobId={JobId}, State={State}, Percent={Percent:F2}, Reason={Reason}",
                jobId,
                snapshot.State,
                snapshot.Percent,
                reason);
        }

        var jobGroup = StatusHub.GetExportGroupName(jobId);
        var allGroup = StatusHub.AllExportsGroupName;

        var broadcastTask = Task.WhenAll(
            _hubContext.Clients.Group(jobGroup).SendAsync("ExportStatusUpdated", snapshot),
            _hubContext.Clients.Group(allGroup).SendAsync("ExportStatusUpdated", snapshot));

        _ = broadcastTask.ContinueWith(
            t => Log.Error(t.Exception, "Failed to broadcast export status update. JobId={JobId}, Reason={Reason}", jobId, reason),
            TaskContinuationOptions.OnlyOnFaulted);
    }

    private void SetState(string jobId, ExportState state, double percent = 0, string outputUrl = null, string errorMessage = null, TimeSpan? eta = null, string reason = null)
        => BroadcastStatus(jobId, new ExportStatus
        {
            JobId = jobId,
            State = state,
            Percent = percent,
            Eta = eta,
            OutputUrl = outputUrl,
            ErrorMessage = errorMessage
        }, reason ?? state.ToString().ToLowerInvariant());

    private void SetCanceled(string jobId)
    {
        if (_lifetime.ApplicationStopping.IsCancellationRequested)
            SetState(jobId, ExportState.Failed, errorMessage: StoppedWithTheServer);
        else
            SetState(jobId, ExportState.Canceled);
    }

    public ExportService(
        ISettingsProvider settingsProvider,
        IClipsService clipsService,
        IHubContext<StatusHub> hubContext,
        ISeiParserService seiParser,
        IHudRendererService hudRenderer,
        IFfmpegCapabilities ffmpegCapabilities,
        IMinimapRouteService minimapRouteService,
        IHostApplicationLifetime lifetime)
    {
        _settingsProvider = settingsProvider;
        _clipsService = clipsService;
        _hubContext = hubContext;
        _seiParser = seiParser;
        _hudRenderer = hudRenderer;
        _ffmpegCapabilities = ffmpegCapabilities;
        _minimapRouteService = minimapRouteService;
        _lifetime = lifetime;
    }

    public Task<string> StartExportAsync(ExportRequest request)
    {
        var jobId = Guid.NewGuid().ToString("N");
        SetState(jobId, ExportState.Pending);

        // A stopping server takes ffmpeg with it, which would otherwise go on without anybody waiting for the file.
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.ApplicationStopping);
        _cancellations[jobId] = cts;

        _ = Task.Run(async () => await RunExportAsync(jobId, request, cts.Token));
        return Task.FromResult(jobId);
    }

    public ExportStatus GetStatus(string jobId)
    {
        if (_status.TryGetValue(jobId, out var st))
            return CloneStatus(st);

        // Unknown since the server was restarted. A file with its final name was finished before that.
        var root = _settingsProvider.Settings.ExportRootPath;
        var file = Directory.Exists(root) ? FilesOf(root, jobId).FirstOrDefault() : null;
        return file == null ? null : FinishedStatus(jobId, file);
    }

    private static ExportStatus FinishedStatus(string jobId, string file) => new()
    {
        JobId = jobId,
        State = ExportState.Completed,
        Percent = 100,
        OutputUrl = BuildDownloadUrl(file)
    };

    public bool TryGetOutputPath(string jobId, out string path)
    {
        return _outputs.TryGetValue(jobId, out path);
    }

    public bool Cancel(string jobId)
    {
        if (_cancellations.TryGetValue(jobId, out var cts))
        {
            cts.Cancel();
            return true;
        }
        return false;
    }

    // ponytail: metadata read stays sync (raw ffprobe, see TryReadExportMetadata) — Task shape kept for the interface.
    public Task<List<ExportItem>> ListExportsAsync()
    {
        var root = _settingsProvider.Settings.ExportRootPath;
        if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            return Task.FromResult(new List<ExportItem>());

        // Newest first
        return Task.FromResult(Directory.EnumerateFiles(root).Where(IsVideo)
            .AsParallel().WithDegreeOfParallelism(4)
            .Select(ToExportItem)
            .Where(item => item != null)
            .OrderByDescending(item => item.CreatedUtc)
            .ToList());
    }

    private ExportItem ToExportItem(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            var jobId = Path.GetFileNameWithoutExtension(fi.Name);
            // In-progress or failed ffmpeg output — never a valid download.
            if (jobId.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                return null;

            var (location, eventPath) = _metadata.GetOrAdd(
                (fi.FullName, fi.Length, fi.LastWriteTimeUtc), file => TryReadExportMetadata(file.Path));
            return new ExportItem
            {
                FileName = fi.Name,
                Url = BuildDownloadUrl(path),
                SizeBytes = fi.Length,
                CreatedUtc = fi.CreationTimeUtc,
                JobId = jobId,
                Status = _status.TryGetValue(jobId, out var st) ? CloneStatus(st) : FinishedStatus(jobId, path),
                Location = location,
                EventPath = eventPath
            };
        }
        catch
        {
            return null;
        }
    }

    // The export folder can hold other files of the user: they are neither listed as exports nor deleted.
    private static bool IsVideo(string path)
        => Path.GetExtension(path).ToLowerInvariant() is ".mp4" or ".mov";

    private static IEnumerable<string> FilesOf(string exportRoot, string jobId)
        => Directory.EnumerateFiles(exportRoot)
            .Where(f => IsVideo(f) && Path.GetFileNameWithoutExtension(f).Equals(jobId, StringComparison.OrdinalIgnoreCase));

    public bool DeleteExport(string jobId, out string error)
    {
        var exportRoot = Path.GetFullPath(_settingsProvider.Settings.ExportRootPath);
        if (string.IsNullOrWhiteSpace(exportRoot) || !Directory.Exists(exportRoot))
        {
            error = "Export directory not found";
            return false;
        }

        // Find the export file by jobId
        var files = FilesOf(exportRoot, jobId).ToList();

        if (!files.Any())
        {
            error = "Export file not found";
            return false;
        }

        // Delete all matching files (should typically be just one)
        foreach (var file in files)
        {
            File.Delete(file);
            Log.Information("Deleted export file: {File}", file);
        }

        error = null;
        return true;
    }

    /// <summary>A front file that cannot be read costs the export its telemetry for that minute, not the whole export.</summary>
    private async Task<SeiTelemetry> ReadTelemetryAsync(string path, CancellationToken cancel)
    {
        try
        {
            return await _seiParser.ReadTelemetryAsync(path, cancel);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Error(ex, "Reading telemetry of {Path} failed", path);
            return new SeiTelemetry([], null);
        }
    }

    /// <summary>The names (time and camera) of the videos that an event has lost on the way to its decrypted copy.</summary>
    public static List<string> MissingVideos(Clip recorded, Clip decrypted)
    {
        return Names(recorded).Except(Names(decrypted)).ToList();

        static IEnumerable<string> Names(Clip clip)
            => clip.Segments.SelectMany(segment => segment.VideoFiles).Where(file => file != null).Select(file => Path.GetFileName(file.FilePath));
    }

    private async Task RunExportAsync(string jobId, ExportRequest request, CancellationToken cancel)
    {
        string hudFramesDir = null;
        string tempOutputFile = null;
        try
        {
            // At this point the stored status is always the Pending one (Percent=0, no Eta/Url/Error),
            // so a fresh Running status broadcasts an identical payload to the old mutate-and-rebroadcast.
            SetState(jobId, ExportState.Running);

            // Validate request. A request carries either an explicit list of intervals or the legacy
            // single StartTimeUtc..EndTimeUtc range; both funnel through the same list below.
            var requestedIntervals = request.Intervals?.Count > 0
                ? request.Intervals
                : new List<ExportInterval> { new() { StartTimeUtc = request.StartTimeUtc, EndTimeUtc = request.EndTimeUtc } };

            if (requestedIntervals.All(i => i.EndTimeUtc <= i.StartTimeUtc))
                throw new InvalidOperationException("End time must be after start time.");

            var clip = await _clipsService.GetClipByDirectoryAsync(request.ClipDirectoryPath);

            if (clip == null)
                throw new InvalidOperationException("Clip not found.");

            // Encrypted events index with encrypted /media paths and zero-duration segments; feeding
            // those to ffmpeg yields a black video. Decrypt on demand (cached) and use the rebuilt
            // clip with /config/decrypted paths and real durations, same as playback does.
            if (clip.IsEncrypted)
            {
                var recorded = clip;
                clip = await _clipsService.PrepareEncryptedEventAsync(clip.DirectoryPath, cancel);
                if (clip == null)
                    throw new InvalidOperationException("Could not decrypt this event's clips for export.");

                var missing = MissingVideos(recorded, clip);
                if (missing.Count > 0)
                    Log.Warning("Export {JobId}: {Count} video(s) could not be decrypted and are missing in it: {Files}", jobId, missing.Count, missing);
            }

            var locationDescription = clip.Event?.GetLocationDescription();

            // Extract location data for HUD renderer
            var locationStreetCity = clip.Event?.GetStreetAndCity();
            double? eventLat = null;
            double? eventLon = null;

            if (clip.Event != null)
            {
                if (double.TryParse(clip.Event.EstLat, NumberStyles.Any, CultureInfo.InvariantCulture, out var lat))
                    eventLat = lat;
                if (double.TryParse(clip.Event.EstLon, NumberStyles.Any, CultureInfo.InvariantCulture, out var lon))
                    eventLon = lon;
            }

            // Clamp to clip bounds, drop empties, sort and merge overlaps.
            var intervals = ExportInterval.Normalize(requestedIntervals, clip.StartDate, clip.EndDate);
            if (intervals.Count == 0)
                throw new InvalidOperationException("Selected interval is outside clip range.");

            var start = intervals[0].StartTimeUtc;

            // Build per-camera chunk lists. A chunk with a null path is a black filler: it keeps every
            // camera the same length as the output even when a camera is missing from a segment or the
            // recording has a hole, which xstack otherwise papers over by freezing that tile on its last frame.
            var camerasForChunking = request.OrderedCameras.Distinct().ToList();
            var needsFrontTelemetry = request.IncludeMinimap ||
                                      request.IncludeSeiHud ||
                                      request.IncludeLocationOverlay;
            if (needsFrontTelemetry && !camerasForChunking.Contains(Cameras.Front))
            {
                camerasForChunking.Add(Cameras.Front);
            }

            var byCamera = camerasForChunking.ToDictionary(
                cam => cam,
                cam => ExportChunkPlanner.Build(clip, intervals, cam));

            // The chunks decide how long the output is, not the selection: file names have whole seconds, so in
            // about a tenth of the minutes the footage runs a little into the next one. All cameras have the same.
            var intervalSeconds = new double[intervals.Count];
            foreach (var chunk in byCamera.Values.First())
                intervalSeconds[chunk.IntervalIndex] += chunk.Duration;
            var totalSeconds = intervalSeconds.Sum();

            Log.Information(
                "Export {JobId}: {IntervalCount} interval(s), {TotalSeconds:F2}s total",
                jobId, intervals.Count, totalSeconds);

            // Build ffmpeg command
            var exportDir = _settingsProvider.Settings.ExportRootPath;
            Directory.CreateDirectory(exportDir);

            var ext = SanitizeFormat(request.Format);
            var outputFile = Path.Combine(exportDir, jobId + "." + ext);
            // ffmpeg writes to a ".part" name; renamed to the final name only on success so
            // failed/in-progress files never surface in ListExports (presence-on-disk = Completed).
            // Keeps the real extension last so ffmpeg's muxer inference still works.
            tempOutputFile = Path.Combine(exportDir, jobId + ".part." + ext);

            // Build argv tokens for ffmpeg. Use ArgumentList to avoid shell quoting issues.
            var argv = new List<string>();
            argv.Add("-y");
            argv.Add("-hide_banner");
            argv.Add("-nostdin");
            AddArg(argv, "-progress", "pipe:1");

            var hwaccelOff = string.Equals(_settingsProvider.Settings.ExportHwaccel, "off", StringComparison.OrdinalIgnoreCase);
            var encoder = hwaccelOff ? ExportEncoder.Software : _ffmpegCapabilities.GetPreferredEncoder();
            foreach (var a in ExportEncoder.GlobalArgs(encoder))
                argv.Add(a);

            // Inputs: for each real camera chunk, add -ss -t -i file (fillers are generated in the graph)
            var inputIndexMap = new Dictionary<(Cameras cam, int partIndex), int>();
            var globalInputIndex = 0;
            foreach (var cam in request.OrderedCameras)
            {
                var parts = byCamera[cam];
                for (int i = 0; i < parts.Count; i++)
                {
                    var p = parts[i];
                    if (p.IsFiller)
                        continue;

                    // GPU decode when available; decoded frames land back in system memory
                    // (no -hwaccel_output_format), so the filter graph is untouched.
                    if (!hwaccelOff)
                        AddArg(argv, "-hwaccel", "auto");
                    // Every input has its own decoder and only one per camera is busy at a time. Left on auto, each
                    // starts a thread per core with its own frame buffers, which costs memory and gains no speed.
                    AddArg(argv, "-threads", "3");
                    argv.Add("-accurate_seek");
                    // Seeking to 0 skips the first key frame of a file that does not begin with one
                    if (FormatTimeArg(p.Start) is not "0" and var seek)
                        AddArg(argv, "-ss", seek);
                    // A little more than needed, so even a chunk shorter than a frame has one; trim cuts it.
                    AddArg(argv, "-t", FormatTimeArg(p.Duration + 0.1));
                    AddArg(argv, "-i", p.Path);
                    inputIndexMap[(cam, i)] = globalInputIndex++;
                }
            }

            // Filtergraph
            var filter = new StringBuilder();
            var camOutputs = new List<string>();

            // Determine output resolution and grid
            var visibleCamCount = request.OrderedCameras.Count;
            var cols = Math.Clamp(request.GridColumns, 1, Math.Max(1, visibleCamCount));
            int outW = request.Width ?? 1920;
            int outH = request.Height ?? 1080;
            var gridLayout = ExportGridLayout.Create(outW, outH, visibleCamCount, cols);
            var cellW = gridLayout.CellWidth;
            var cellH = gridLayout.CellHeight;

            // Chip look mirroring the UI tile labels (dark pill, white text). Labels sit top-left
            // per tile: the canvas bottom corners belong to the location and timestamp overlays.
            var labelFont = ":fontcolor=white:fontsize=20:box=1:boxcolor=black@0.55:boxborderw=8:x=12";
            // Trigger camera: the chip's box extends left (per-side boxborderw, ffmpeg >= 6.1) and an
            // amber dot is drawn inside it — the export twin of the UI's amber dot. drawbox, not a
            // '●' glyph: ffmpeg 6.1's drawtext drops trailing glyphs when the text contains
            // multi-byte UTF-8 (and strips leading spaces).
            var triggerLabelFont = ":fontcolor=white:fontsize=20:box=1:boxcolor=black@0.55:boxborderw=8|8|8|30:x=42";
            var triggerCam = clip.Event.TriggerTileCamera();
            // Stands for the height of the HUD, which is known after the telemetry has been read: a parked car has none.
            const string hudBottom = "HUD_BOTTOM";

            foreach (var cam in request.OrderedCameras)
            {
                var parts = byCamera[cam];
                var partLabels = new List<string>();

                // Drawn between scale and pad so the chip sits inside the footage, not on the
                // letterbox bars — the export twin of the UI's inside-the-frame labels.
                var rawLabel = CameraLabel(cam);
                var baseLabel = EscapeDrawText(rawLabel);
                // Next to the HUD the label moves below it, unless the bar above the picture is high enough already.
                var isNextToHud = gridLayout.IsLabelInHudColumns(camOutputs.Count, cols);
                string LabelTop(string pictureHeight)
                    => isNextToHud ? $"max(12,{hudBottom}+11-({cellH}-{pictureHeight})/2)" : "12";
                var labelDraw = !request.IncludeCameraLabels
                    ? ""
                    : cam == triggerCam
                        ? $",drawtext=text='{baseLabel}'{triggerLabelFont}:y='{LabelTop("h")}'{TriggerMarker(rawLabel, LabelTop("ih"))}"
                        : $",drawtext=text='{baseLabel}'{labelFont}:y='{LabelTop("h")}'";

                var frames = ExportTiming.ChunkFrames(parts.Select(part => part.Duration));
                for (int i = 0; i < parts.Count; i++)
                {
                    if (frames[i] == 0)
                        continue;

                    var label = $"[{cam}_p{i}]";
                    var input = parts[i].IsFiller ? "" : $"[{inputIndexMap[(cam, i)]}:v]";
                    filter.Append(ExportChunkPlanner.CellFilter(parts[i], frames[i], input, cellW, cellH, labelDraw))
                          .Append(label)
                          .Append(';');
                    partLabels.Add(label);
                }

                if (partLabels.Count == 0)
                    throw new InvalidOperationException("The selection is shorter than one video frame.");

                var concatOut = $"[{cam}_concat]";
                filter.Append(ExportChunkPlanner.JoinFilter(partLabels)).Append(concatOut).Append(';');

                camOutputs.Add(concatOut);
            }

            // xstack layout positions
            if (camOutputs.Count > 1)
            {
                filter.Append(string.Join(string.Empty, camOutputs))
                      .Append(gridLayout.StackFilter(camOutputs.Count, cols))
                      .Append("[stacked_tmp]");
            }
            else
            {
                filter.Append(camOutputs[0]).Append("copy[stacked_tmp]");
            }

            var stackedInput = "stacked_tmp";
            if (gridLayout.RequiresPadding)
            {
                filter.Append(';')
                      .Append("[stacked_tmp]")
                      .Append($"pad={outW}:{outH}:0:0:color=black[stacked_canvas]");
                stackedInput = "stacked_canvas";
            }

            // Force constant frame rate for precise sync. In this order: fps first would drop the last frame after xstack.
            filter.Append(';')
                  .Append('[').Append(stackedInput).Append(']')
                  .Append("setpts=N/(30*TB),fps=30")
                  .Append("[stacked]");

            // Optional overlays (location bottom-left, timestamp bottom-right)
            string finalLabel = "stacked";

            // Select exactly one map/location treatment. Python performs the tile preflight when it
            // starts rendering; a failed preflight switches the whole job to its legacy location box.
            bool hasFrontCamera = byCamera.ContainsKey(Cameras.Front) && byCamera[Cameras.Front].Any(c => !c.IsFiller);
            var overlayPlan = ExportOverlayPlanner.Create(
                request.IncludeMinimap,
                tilesAvailable: true,
                request.IncludeLocationOverlay,
                request.IncludeSeiHud,
                hasFrontCamera,
                intervals);
            bool wantsLocationOverlay = overlayPlan.RenderLegacyLocation;
            bool wantsMinimap = overlayPlan.RenderMinimap;
            bool wantsSeiHud = overlayPlan.RenderSeiHud;
            bool willUsePythonHud = wantsSeiHud || wantsLocationOverlay || wantsMinimap;

            Log.Information(
                "Export overlays: Minimap={Minimap}, LegacyLocation={LegacyLocation}, SeiHud={SeiHud}, hasFrontCamera={HasFrontCamera}, willUsePythonHud={WillUsePythonHud}",
                wantsMinimap, wantsLocationOverlay, wantsSeiHud, hasFrontCamera, willUsePythonHud);

            if (wantsLocationOverlay && !willUsePythonHud)
            {
                var locationText = locationDescription;
                if (!string.IsNullOrWhiteSpace(locationText))
                {
                    var geo = "[geo]";
                    var locFont = ":fontcolor=white:fontsize=24:box=1:boxcolor=black@0.55:boxborderw=8";
                    filter.Append(';')
                          .Append('[').Append(finalLabel).Append(']')
                          .Append($"drawtext=text='{EscapeDrawText(locationText)}'{locFont}:x=20:y=h-th-20")
                          .Append(geo);
                    finalLabel = "geo";
                }
            }

            // Timestamp overlay on final output if requested.
            // %{pts:localtime:E} renders localtime(E + t), i.e. one clock running the length of the
            // output — so each interval gets its own drawtext, offset back by where it starts in the
            // output and gated to that span, otherwise intervals 2..N would keep counting through the
            // gaps. gte/lt rather than between() so neighbours don't both draw on the seam frame.
            if (request.IncludeTimestamp)
            {
                var ts = "[ts]";
                filter.Append(';')
                      .Append('[').Append(finalLabel).Append(']')
                      .Append("setpts=PTS-STARTPTS");

                var fmtSettings = _settingsProvider.Settings;
                // Colons inside the strftime pattern pass two parsers: the filtergraph option
                // parser (\: -> :) and then the %{...} expansion parser, which splits args on
                // bare ':'. So each format colon must arrive at the expansion layer as '\:',
                // which means emitting '\\\:' here. Verified against ffmpeg: '\:' or '\\:' both
                // break ("%{pts} requires at most 3 arguments" / graph parse error).
                var strftimePattern =
                    $"{TimeFormats.StrftimeDate(fmtSettings.DateFormat)} {TimeFormats.StrftimeTime(fmtSettings.TimeFormat)}"
                        .Replace(":", @"\\\:");

                var offsetSeconds = 0d;
                for (var i = 0; i < intervals.Count; i++)
                {
                    var interval = intervals[i];
                    var epoch = new DateTimeOffset(interval.StartTimeUtc.ToUniversalTime()).ToUnixTimeMilliseconds() / 1000.0 - offsetSeconds;
                    var spanEnd = offsetSeconds + intervalSeconds[i];
                    // Overshoot the last span so a final frame landing exactly on the boundary still draws.
                    var enableEnd = i == intervals.Count - 1 ? spanEnd + 1 : spanEnd;
                    filter.Append(',')
                          .Append($@"drawtext=text='%{{pts\:localtime\:{FormatTimeArg(epoch)}\:{strftimePattern}}}':fontcolor=white:fontsize=24:box=1:boxcolor=black@0.55:boxborderw=8:x=w-tw-20:y=h-th-20")
                          .Append($":enable='gte(t,{FormatTimeArg(offsetSeconds)})*lt(t,{FormatTimeArg(enableEnd)})'");
                    offsetSeconds = spanEnd;
                }

                filter.Append(ts);
                finalLabel = "ts";
            }

            List<HudTelemetryFrame> hudFrames = null;
            HudRenderRequest hudRequest = null;

            // SEI HUD and/or location overlay with live GPS
            // Invoke HUD renderer if either SEI HUD or location overlay is requested
            Log.Information(
                "Checking Python overlay invocation: SeiHud={SeiHud}, LegacyLocation={LegacyLocation}, Minimap={Minimap}",
                wantsSeiHud, wantsLocationOverlay, wantsMinimap);

            if (willUsePythonHud)
            {
                Log.Information("[LOCATION DEBUG] Python HUD section entered - will attempt to render HUD/location");

                const double seiFrameRate = ExportTiming.FrameRate;
                var exportDurationSeconds = ExportTiming.HudDurationSeconds(totalSeconds);
                var hudFramesContainSei = false;

                // Find front camera segment info for SEI extraction using MP4 frame timing
                if (hasFrontCamera)
                {
                    var seiTimeline = new List<(
                        double outputSeconds,
                        SeiMetadata message,
                        double? routeSeconds,
                        bool routeDiscontinuity)>();
                    var frontSegments = byCamera[Cameras.Front];

                    Log.Information(
                        "SEI HUD sync: Processing {SegmentCount} front camera chunks using MP4 frame timing",
                        frontSegments.Count);

                    // Several intervals can land on the same segment file, and reading its telemetry is a
                    // full-file read, so memoize per job — job-scoped, so there is nothing to invalidate.
                    var telemetryCache = new Dictionary<string, SeiTelemetry>(StringComparer.OrdinalIgnoreCase);

                    double cumulativeExportSeconds = 0;
                    var routeResetTracker = new ExportRouteResetTracker();
                    ulong? lastFrameSeqNo = null;
                    double? lastLat = null, lastLon = null;
                    float? lastSpeed = null;
                    int segmentIndex = 0;
                    int lastIntervalIndex = -1;
                    var markNextValidRouteSampleDiscontinuous = true;

                    foreach (var segment in frontSegments)
                    {
                        // The accumulator is the chunk's position in the concatenated output, so every exit from this
                        // body must advance it or all later telemetry lands early. finally makes that structural — a
                        // future `continue` cannot skip it.
                        try
                        {
                            var resetSeconds = routeResetTracker.BeginChunk(segment.IntervalIndex);
                            if (resetSeconds.HasValue)
                            {
                                markNextValidRouteSampleDiscontinuous = true;
                            }
                            cumulativeExportSeconds = routeResetTracker.ElapsedSeconds;

                            // A seam between intervals is an expected discontinuity, not a fault — drop the
                            // running continuity state so the diagnostics below stay meaningful.
                            if (segment.IntervalIndex != lastIntervalIndex)
                            {
                                markNextValidRouteSampleDiscontinuous = true;
                                lastFrameSeqNo = null;
                                lastLat = null;
                                lastLon = null;
                                lastSpeed = null;
                                lastIntervalIndex = segment.IntervalIndex;
                            }

                            // Black filler occupies output time but carries no telemetry
                            if (segment.IsFiller)
                            {
                                seiTimeline.Add((cumulativeExportSeconds, null, null, false));
                                markNextValidRouteSampleDiscontinuous = true;
                                continue;
                            }

                            // One entry per video frame, null where the car recorded no telemetry (parked)
                            if (!telemetryCache.TryGetValue(segment.Path, out var telemetry))
                            {
                                telemetry = await ReadTelemetryAsync(segment.Path, cancel);
                                telemetryCache[segment.Path] = telemetry;
                            }

                            var timeline = telemetry.Timeline;
                            var allMessages = telemetry.Frames;
                            if (timeline == null || allMessages.Count == 0)
                            {
                                seiTimeline.Add((cumulativeExportSeconds, null, null, false));
                                markNextValidRouteSampleDiscontinuous = true;
                                Log.Warning("No SEI metadata found in front segment {Path}", segment.Path);
                                continue;
                            }

                            var startMs = segment.Start * 1000.0;
                            var endMs = (segment.Start + segment.Duration - segment.HoldSeconds) * 1000.0;
                            var startFrameIndex = timeline.FindFrameIndexForMs(startMs);
                            var endFrameIndex = timeline.FindFrameIndexForMs(endMs);

                            if (startFrameIndex < 0 || endFrameIndex < 0)
                            {
                                markNextValidRouteSampleDiscontinuous = true;
                                Log.Warning(
                                    "Frame indices not found for SEI extraction: start={StartMs:F2}ms end={EndMs:F2}ms for {Path}",
                                    startMs, endMs, segment.Path);
                                continue;
                            }

                            startFrameIndex = Math.Max(0, startFrameIndex);
                            endFrameIndex = Math.Min(
                                Math.Min(endFrameIndex, timeline.FrameCount - 1),
                                allMessages.Count - 1);

                            if (endFrameIndex < startFrameIndex)
                            {
                                markNextValidRouteSampleDiscontinuous = true;
                                Log.Warning("Invalid frame range for SEI extraction: [{Start}..{End}] for {Path}",
                                    startFrameIndex, endFrameIndex, segment.Path);
                                continue;
                            }

                            var segmentFrameCount = endFrameIndex - startFrameIndex + 1;
                            var segmentSeiMessages = allMessages.GetRange(startFrameIndex, segmentFrameCount);
                            var framesAdded = 0;

                            for (int i = 0; i < segmentSeiMessages.Count; i++)
                            {
                                var globalFrameIndex = startFrameIndex + i;
                                if (globalFrameIndex >= timeline.FrameStartsMs.Length)
                                {
                                    break;
                                }

                                var frameStartMs = timeline.FrameStartsMs[globalFrameIndex];
                                // The first one also covers the time that a late camera holds its first frame
                                var exportRelativeSeconds = cumulativeExportSeconds + (i == 0 ? 0 : segment.HoldSeconds) + (Math.Max(0, frameStartMs - startMs) / 1000.0);
                                var routeSeconds = segment.EventStartSeconds.HasValue
                                    ? segment.EventStartSeconds.Value + frameStartMs / 1000.0
                                    : (double?)null;
                                seiTimeline.Add((
                                    exportRelativeSeconds,
                                    segmentSeiMessages[i],
                                    routeSeconds,
                                    markNextValidRouteSampleDiscontinuous && segmentSeiMessages[i] != null));
                                markNextValidRouteSampleDiscontinuous = segmentSeiMessages[i] == null;
                                framesAdded++;
                            }

                            if (framesAdded != segmentFrameCount)
                            {
                                Log.Warning(
                                    "SEI frame mismatch for {Path}: expected {Expected} frames from timeline, added {Added}",
                                    segment.Path,
                                    segmentFrameCount,
                                    framesAdded);
                            }

                            // Diagnostic: Check SEI continuity across segment boundaries
                            var firstSei = segmentSeiMessages.Find(message => message != null);
                            var lastSei = segmentSeiMessages.FindLast(message => message != null);
                            if (firstSei != null)
                            {
                                if (lastFrameSeqNo.HasValue)
                                {
                                    var seqGap = (long)(firstSei.FrameSeqNo - lastFrameSeqNo.Value);
                                    var expectedGap = 1L; // Should increment by 1

                                    if (seqGap != expectedGap)
                                    {
                                        Log.Warning(
                                            "SEI boundary discontinuity: Segment {SegmentIndex}, Expected FrameSeqNo={Expected}, Actual={Actual}, Gap={Gap}",
                                            segmentIndex,
                                            lastFrameSeqNo.Value + 1,
                                            firstSei.FrameSeqNo,
                                            seqGap);
                                    }

                                    // Check for backward GPS movement (would indicate wrong SEI data)
                                    if (lastLat.HasValue && lastLon.HasValue)
                                    {
                                        var latDiff = Math.Abs(firstSei.LatitudeDeg - lastLat.Value);
                                        var lonDiff = Math.Abs(firstSei.LongitudeDeg - lastLon.Value);

                                        // Rough distance calculation (degrees to km approximation)
                                        var distanceKm = Math.Sqrt(latDiff * latDiff + lonDiff * lonDiff) * 111.0;

                                        if (distanceKm > 1.0) // More than 1km jump at boundary
                                        {
                                            Log.Warning(
                                                "Large GPS jump at boundary: {Distance:F3}km from ({LastLat:F6},{LastLon:F6}) to ({CurrLat:F6},{CurrLon:F6})",
                                                distanceKm,
                                                lastLat.Value, lastLon.Value,
                                                firstSei.LatitudeDeg, firstSei.LongitudeDeg);
                                        }
                                    }

                                    // Check for speed backward jump
                                    if (lastSpeed.HasValue && firstSei.VehicleSpeedMps < lastSpeed.Value - 5.0f)
                                    {
                                        Log.Warning(
                                            "Speed backward jump at boundary: {LastSpeed:F1} m/s → {CurrSpeed:F1} m/s",
                                            lastSpeed.Value,
                                            firstSei.VehicleSpeedMps);
                                    }
                                }

                                lastFrameSeqNo = lastSei.FrameSeqNo;
                                lastLat = lastSei.LatitudeDeg;
                                lastLon = lastSei.LongitudeDeg;
                                lastSpeed = lastSei.VehicleSpeedMps;
                            }

                            Log.Information(
                                "SEI segment {SegmentIndex}: File={FileName}, FileRelativeTime=[{Start:F2}s + {Duration:F2}s], ExportPosition={ExportPos:F2}s, SEI extracted={Count}, FrameSeqNo=[{FirstSeq}..{LastSeq}], Speed=[{FirstSpeed:F1}..{LastSpeed:F1}] m/s",
                                segmentIndex,
                                Path.GetFileName(segment.Path),
                                segment.Start,
                                segment.Duration,
                                cumulativeExportSeconds,
                                segmentSeiMessages.Count,
                                firstSei?.FrameSeqNo ?? 0,
                                lastSei?.FrameSeqNo ?? 0,
                                firstSei?.VehicleSpeedMps ?? 0,
                                lastSei?.VehicleSpeedMps ?? 0);

                        }
                        finally
                        {
                            routeResetTracker.Advance(segment.Duration);
                            cumulativeExportSeconds = routeResetTracker.ElapsedSeconds;
                            segmentIndex++;
                        }
                    }

                    Log.Information(
                        "[LOCATION DEBUG] SEI extraction complete: seiTimeline.Count={SeiCount}",
                        seiTimeline.Count);

                    if (seiTimeline.Count > 0 && overlayPlan.ResampleSei)
                    {
                        // Both the telemetry HUD and minimap need frame-aligned telemetry.
                        var resampledSeiMessages = ExportTelemetryResampler.Resample(
                            seiTimeline,
                            seiFrameRate,
                            exportDurationSeconds);
                        var timelineDurationSeconds = Math.Max(0, seiTimeline[seiTimeline.Count - 1].outputSeconds - seiTimeline[0].outputSeconds);
                        var resampledDurationSeconds = resampledSeiMessages.Count / seiFrameRate;

                        Log.Information(
                            "SEI HUD sync complete: Segments={SegmentCount}, Raw frames={RawCount}, Expected duration={ExpectedDuration:F2}s, Timeline duration={TimelineDuration:F2}s, Resampled duration={ResampledDuration:F2}s",
                            frontSegments.Count,
                            seiTimeline.Count,
                            exportDurationSeconds,
                            timelineDurationSeconds,
                            resampledDurationSeconds);

                        hudFramesContainSei = resampledSeiMessages.Any(frame => frame.Telemetry != null);
                        hudFrames = resampledSeiMessages;
                    }
                    else
                    {
                        Log.Warning("[LOCATION DEBUG] No SEI metadata found in front camera for export {JobId} - seiTimeline.Count=0", jobId);
                        Log.Information(
                            "[LOCATION DEBUG] Fallback scenario: IncludeLocationOverlay={IncludeLocationOverlay}, locationStreetCity={StreetCity}, eventLat={Lat}, eventLon={Lon}",
                            wantsLocationOverlay,
                            locationStreetCity ?? "(null)",
                            eventLat?.ToString() ?? "(null)",
                            eventLon?.ToString() ?? "(null)");
                    }
                }
                else
                {
                    Log.Warning("[LOCATION DEBUG] SEI HUD/location requested but no front camera available for export {JobId}", jobId);
                    Log.Information(
                        "[LOCATION DEBUG] No front camera fallback: IncludeLocationOverlay={IncludeLocationOverlay}, willUsePythonHud={WillUsePythonHud}",
                        wantsLocationOverlay, willUsePythonHud);
                }

                // A front video without usable GPS/SEI cannot drive a minimap. Keep the export useful
                // by switching the same Python pass to the legacy location box.
                if (wantsMinimap && !hudFramesContainSei)
                {
                    wantsMinimap = false;
                    wantsLocationOverlay = true;
                    Log.Warning(
                        "Minimap requested for export {JobId}, but no usable front-camera telemetry was found; legacy fallback enabled={FallbackEnabled}",
                        jobId,
                        wantsLocationOverlay);
                }

                // If location overlay is requested but we have no SEI frames, synthesize placeholder frames so GPS from event.json is still shown
                if (wantsLocationOverlay && (hudFrames == null || hudFrames.Count == 0))
                {
                    var placeholderCount = Math.Max(1, (int)Math.Ceiling(exportDurationSeconds * seiFrameRate));
                    hudFrames = Enumerable.Range(0, placeholderCount)
                                          .Select(_ => new HudTelemetryFrame(null)) // null payload -> location only
                                          .ToList();

                    Log.Information(
                        "[LOCATION DEBUG] Synthesized {FrameCount} placeholder HUD frames for location overlay using event.json GPS (lat={Lat}, lon={Lon})",
                        placeholderCount,
                        eventLat?.ToString() ?? "(null)",
                        eventLon?.ToString() ?? "(null)");
                }

                // Prepare the HUD/location overlay if any frames are available
                if (hudFrames != null && hudFrames.Count > 0)
                {
                    hudFramesDir = Path.Combine(exportDir, $"{jobId}_hud_frames");
                    var useMph = _settingsProvider.Settings.SpeedUnit == "mph";
                    string routeJsonPath = null;

                    if (wantsMinimap)
                    {
                        MinimapRouteResponse route = null;
                        try
                        {
                            route = await _minimapRouteService.BuildRouteAsync(clip, cancel);
                        }
                        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(
                                ex,
                                "Full-event minimap route extraction failed for export {JobId}; using legacy location fallback",
                                jobId);
                        }

                        if (route?.Points == null || route.Points.Count == 0)
                        {
                            wantsMinimap = false;
                            wantsLocationOverlay = true;
                            Log.Warning(
                                "Minimap route for export {JobId} contained no valid GPS points; legacy fallback enabled={FallbackEnabled}",
                                jobId,
                                wantsLocationOverlay);
                        }
                        else
                        {
                            Directory.CreateDirectory(hudFramesDir);
                            routeJsonPath = Path.Combine(hudFramesDir, "minimap-route.json");
                            await File.WriteAllTextAsync(
                                routeJsonPath,
                                JsonSerializer.Serialize(
                                    route,
                                    new JsonSerializerOptions
                                    {
                                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                                    }),
                                cancel);
                        }
                    }

                    // Keep the configured location available to Python so a permitted minimap
                    // preflight fallback has the same content as the legacy location overlay.
                    var streetCity = wantsLocationOverlay || wantsMinimap ? locationStreetCity : null;
                    double? lat = wantsLocationOverlay || wantsMinimap ? eventLat : null;
                    double? lon = wantsLocationOverlay || wantsMinimap ? eventLon : null;

                    Log.Information(
                        "[LOCATION DEBUG] Passing to HUD renderer: streetCity={StreetCity}, lat={Lat}, lon={Lon}, renderLocationOverlay={RenderLocationOverlay}",
                        streetCity ?? "(null)", lat?.ToString() ?? "(null)", lon?.ToString() ?? "(null)", wantsLocationOverlay);

                    hudRequest = new HudRenderRequest
                    {
                        OutputDirectory = hudFramesDir,
                        Width = outW,
                        Height = outH,
                        FrameRate = seiFrameRate,
                        UseMph = useMph,
                        RenderSeiHud = wantsSeiHud,
                        RenderLocationOverlay = wantsLocationOverlay,
                        AllowLocationFallback = request.IncludeMinimap,
                        RenderMinimap = wantsMinimap,
                        ShowMinimapCoordinates = wantsMinimap && request.IncludeMinimapCoordinates,
                        LocationStreetCity = streetCity,
                        FallbackLatitude = lat,
                        FallbackLongitude = lon,
                        RouteJsonPath = routeJsonPath
                    };
                }
            }

            var showsHud = wantsSeiHud && hudFrames?.Any(frame => frame.Telemetry != null) == true;
            filter.Replace(hudBottom, showsHud ? $"{ExportGridLayout.HudHeight}" : "0");

            List<string> BuildFullArgv(string enc, HudFrameStream hud)
            {
                var full = new List<string>(argv);

                var filterText = filter.ToString();
                var mapLabel = finalLabel;
                if (hud != null)
                {
                    // The HUD frames are the last input, rendered while ffmpeg reads them.
                    AddArg(full, "-f", "rawvideo");
                    AddArg(full, "-pixel_format", "rgba");
                    AddArg(full, "-video_size", $"{hud.Width}x{hud.Height}");
                    AddArg(full, "-framerate", hudRequest.FrameRate.ToString("0.##", CultureInfo.InvariantCulture));
                    AddArg(full, "-i", "pipe:0");
                    filterText += ExportOverlayPlanner.HudFilter(mapLabel, globalInputIndex, hud.Regions, "hud_overlay");
                    mapLabel = "hud_overlay";
                }

                var suffix = ExportEncoder.FilterSuffix(enc);
                if (suffix.Length > 0)
                {
                    // Extra chain, not string surgery: upload the final frames to the GPU for vaapi.
                    filterText += $";[{mapLabel}]{suffix.TrimStart(',')}[hw_out]";
                    mapLabel = "hw_out";
                }

                AddArg(full, "-filter_complex", filterText);

                // map final
                AddArg(full, "-map", $"[{mapLabel}]");

                // No audio
                full.Add("-an");

                // Codec / container options
                AddCodecArgs(full, request, enc);

                // Embed export provenance and the map credits required by the minimap source.
                try
                {
                    var eventTime = clip.Event?.Timestamp ?? start;
                    var utc = eventTime.ToUniversalTime().ToString("o");
                    AddArg(full, "-metadata", "title=TeslaCamPlayer Export");

                    // Keep event metadata machine-readable even when the comment is reserved for
                    // the exact map attribution required by Revision 11.
                    var eventMetadataParts = new List<string> { $"EventTimeUTC={utc}" };
                    if (!string.IsNullOrWhiteSpace(locationDescription))
                    {
                        eventMetadataParts.Add($"Location={locationDescription}");
                    }
                    if (!string.IsNullOrWhiteSpace(request.ClipDirectoryPath))
                    {
                        eventMetadataParts.Add($"EventPath={request.ClipDirectoryPath}");
                    }
                    var eventMetadata = string.Join("; ", eventMetadataParts);
                    AddArg(full, "-metadata", $"description={eventMetadata}");

                    if (request.IncludeMinimap)
                    {
                        AddArg(full, "-metadata", "copyright=© OpenMapTiles © OpenStreetMap contributors");
                        // ffmpeg writes no description into MOV files, so the event follows the credits there.
                        AddArg(full, "-metadata", "comment=Map tiles from OpenFreeMap; https://www.openstreetmap.org/copyright" +
                                                  (ext == "mov" ? $"; {eventMetadata}" : ""));
                    }
                    else
                    {
                        AddArg(full, "-metadata", $"comment={eventMetadata}");
                    }

                    AddArg(full, "-metadata", $"creation_time={utc}");
                }
                catch { }

                full.Add(tempOutputFile);
                return full;
            }

            async Task<int> RunAttemptAsync(string enc)
            {
                using var hud = hudRequest == null
                    ? null
                    : await _hudRenderer.StartAsync(hudFrames, hudRequest, cancel);
                return await RunFfmpegAsync(BuildFullArgv(enc, hud), hud);
            }

            async Task<int> RunFfmpegAsync(List<string> tokens, HudFrameStream hud)
            {
                var psi = new ProcessStartInfo("ffmpeg")
                {
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                    RedirectStandardInput = hud != null,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };

                foreach (var a in tokens)
                {
                    psi.ArgumentList.Add(a);
                }

                string QuoteLog(string s)
                    => string.IsNullOrEmpty(s) ? s : (s.Any(char.IsWhiteSpace) ? $"\"{s}\"" : s);

                Log.Information("Starting export {JobId}: ffmpeg {Args}", jobId, string.Join(' ', tokens.Select(QuoteLog)));

                var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                // Same cadence as RefreshProgressService; terminal states broadcast unthrottled elsewhere.
                var lastProgressBroadcastUtc = DateTime.MinValue;
                proc.OutputDataReceived += (_, e) =>
                {
                    if (string.IsNullOrWhiteSpace(e.Data)) return;
                    try
                    {
                        // Parse progress lines like: out_time_ms=...
                        var line = e.Data.Trim();
                        if (line.StartsWith("out_time_ms="))
                        {
                            var msStr = line.Substring("out_time_ms=".Length);
                            if (double.TryParse(msStr, NumberStyles.Any, CultureInfo.InvariantCulture, out var outMs))
                            {
                                var now = DateTime.UtcNow;
                                if (now - lastProgressBroadcastUtc < TimeSpan.FromMilliseconds(250))
                                    return;
                                lastProgressBroadcastUtc = now;

                                var sec = outMs / 1000000.0;
                                var pct = Math.Clamp(totalSeconds > 0 ? (sec / totalSeconds) * 100.0 : 0, 0, 100);
                                var eta = totalSeconds > 0 ? TimeSpan.FromSeconds(Math.Max(0, totalSeconds - sec)) : (TimeSpan?)null;
                                SetState(jobId, ExportState.Running, pct, eta: eta, reason: "progress");
                            }
                        }
                    }
                    catch { }
                };

                proc.ErrorDataReceived += (_, e) =>
                {
                    // Keep for debugging visibility
                    if (!string.IsNullOrWhiteSpace(e.Data))
                        Log.Debug("ffmpeg[{JobId}] {Line}", jobId, e.Data);
                };

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();

                void KillFfmpeg()
                {
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                }

                using (cancel.Register(KillFfmpeg))
                {
                    try
                    {
                        if (hud != null)
                        {
                            await hud.CopyToAsync(proc.StandardInput.BaseStream, hudFrames.Count, cancel);
                            proc.StandardInput.Close();
                        }
                    }
                    catch (IOException)
                    {
                        // ffmpeg closed the pipe: the video ended first, or ffmpeg failed. Its exit code tells.
                    }
                    catch
                    {
                        // Without the rest of the HUD, shortest=1 would end the video early and still exit 0.
                        KillFfmpeg();
                        await proc.WaitForExitAsync();
                        throw;
                    }

                    await proc.WaitForExitAsync();
                }

                return proc.ExitCode;
            }

            var exitCode = await RunAttemptAsync(encoder);
            if (exitCode != 0 && !cancel.IsCancellationRequested && encoder != ExportEncoder.Software)
            {
                Log.Warning("Export {JobId}: {Encoder} failed (exit {Code}), retrying with libx264", jobId, encoder, exitCode);
                SafeDelete(tempOutputFile);
                exitCode = await RunAttemptAsync(ExportEncoder.Software);
            }

            if (cancel.IsCancellationRequested)
            {
                SetCanceled(jobId);
                SafeDelete(tempOutputFile);
                return;
            }

            if (exitCode != 0)
                throw new InvalidOperationException(DescribeFfmpegExit(exitCode));

            File.Move(tempOutputFile, outputFile, overwrite: true);
            tempOutputFile = null;

            var url = BuildDownloadUrl(outputFile);
            _outputs[jobId] = outputFile;
            SetState(jobId, ExportState.Completed, 100, url);
        }
        catch (Exception) when (cancel.IsCancellationRequested)
        {
            SetCanceled(jobId);
            SafeDelete(tempOutputFile);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Export {JobId} failed", jobId);
            SetState(jobId, ExportState.Failed, errorMessage: ex.Message);
            SafeDelete(tempOutputFile);
        }
        finally
        {
            if (_cancellations.TryRemove(jobId, out var c)) c.Dispose();

            // Cleanup HUD frames directory
            if (!string.IsNullOrEmpty(hudFramesDir) && Directory.Exists(hudFramesDir))
            {
                try
                {
                    Directory.Delete(hudFramesDir, recursive: true);
                    Log.Debug("Cleaned up HUD frames directory: {Dir}", hudFramesDir);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to clean up HUD frames directory: {Dir}", hudFramesDir);
                }
            }
        }
    }

    // ffmpeg ends with its negative error number. Only the lowest byte of it arrives, except on Windows.
    private static string DescribeFfmpegExit(int exitCode)
        => exitCode switch
        {
            228 or -28 => "No space left in the export folder.",
            // Killed by the system. ffmpeg needs about 30 MB for every recorded minute of every camera.
            137 => "The server ran out of memory. Please export a shorter part or fewer cameras.",
            _ => $"ffmpeg exited with {exitCode}"
        };

    private static string CameraLabel(Cameras cam)
        => cam switch
        {
            Cameras.Front => "Front",
            Cameras.Back => "Back",
            Cameras.LeftRepeater => "Left Repeater",
            Cameras.RightRepeater => "Right Repeater",
            Cameras.LeftBPillar => "Left Pillar",
            Cameras.RightBPillar => "Right Pillar",
            _ => cam.ToString()
        };

    // The trigger chip's round amber dot: the exact raster of a diameter-11 circle as stacked
    // drawboxes (row widths 5,7,9,11 mirrored), since no ffmpeg filter draws circles cheaply.
    // The chip is 31px tall but descenders (the 'p' in Repeater) stretch drawtext's box to
    // 35px, so the vertically-centered dot y shifts with the label text.
    private static string TriggerMarker(string label, string labelTop)
    {
        var y = label.IndexOfAny(['g', 'j', 'p', 'q', 'y']) >= 0 ? 4 : 2;
        return $",drawbox=x=21:y='{labelTop}+{y}':w=5:h=11:color=0xFF9800@1:t=fill" +
               $",drawbox=x=20:y='{labelTop}+{y + 1}':w=7:h=9:color=0xFF9800@1:t=fill" +
               $",drawbox=x=19:y='{labelTop}+{y + 2}':w=9:h=7:color=0xFF9800@1:t=fill" +
               $",drawbox=x=18:y='{labelTop}+{y + 3}':w=11:h=5:color=0xFF9800@1:t=fill";
    }

    private static string EscapeDrawText(string text)
        => text.Replace("\\", "\\\\").Replace(":", "\\:").Replace("'", "\\'");

    private static string FormatTimeArg(double seconds)
        => seconds.ToString("0.###", CultureInfo.InvariantCulture);

    private static string SanitizeFormat(string fmt)
    {
        fmt = (fmt ?? "").Trim().ToLowerInvariant();
        return fmt switch
        {
            "mp4" => "mp4",
            "mov" => "mov",
            _ => "mp4"
        };
    }

    private static void AddArg(List<string> argv, string name, string value)
    {
        argv.Add(name);
        argv.Add(value);
    }

    private static void AddCodecArgs(List<string> args, ExportRequest request, string encoder)
    {
        var fmt = SanitizeFormat(request.Format);
        switch (fmt)
        {
            case "mp4":
            case "mov":
                args.AddRange(ExportEncoder.CodecArgs(encoder, request.Quality));
                if (fmt == "mp4")
                {
                    AddArg(args, "-movflags", "+faststart");
                }
                break;
        }
    }

    private static string BuildDownloadUrl(string outputFile)
    {
        try
        {
            var wwwroot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
            var full = Path.GetFullPath(outputFile);
            if (PathSafety.IsUnder(Path.GetFullPath(Path.Combine(wwwroot, "exports")), full))
            {
                return "/exports/" + Path.GetFileName(outputFile);
            }

            // Fallback to API served download
            return $"/Api/ExportFile?path={Uri.EscapeDataString(full)}";
        }
        catch
        {
            return "/" + Path.GetFileName(outputFile);
        }
    }

    private static (string location, string eventPath) TryReadExportMetadata(string path)
    {
        try
        {
            // ponytail: raw ffprobe spawn kept — IFfProbeService only exposes duration and its
            // ExePath is protected; same bare-binary convention as the ffmpeg spawn above.
            var psi = new ProcessStartInfo("ffprobe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("format_tags=comment,description");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("json");
            psi.ArgumentList.Add(path);

            using var process = Process.Start(psi);
            if (process == null)
                return (null, null);

            var stdout = process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            process.WaitForExit();

            if (process.ExitCode != 0)
                return (null, null);

            if (string.IsNullOrWhiteSpace(stdout))
                return (null, null);

            using var document = JsonDocument.Parse(stdout);
            if (!document.RootElement.TryGetProperty("format", out var format) ||
                !format.TryGetProperty("tags", out var tags))
            {
                return (null, null);
            }

            // New minimap exports reserve comment for map attribution and keep event metadata in
            // description. Reading comment as a fallback preserves compatibility with old exports.
            string metadata = null;
            if (tags.TryGetProperty("description", out var descriptionTag))
            {
                metadata = descriptionTag.GetString();
            }
            if (string.IsNullOrWhiteSpace(metadata) &&
                tags.TryGetProperty("comment", out var commentTag))
            {
                metadata = commentTag.GetString();
            }
            if (string.IsNullOrWhiteSpace(metadata))
            {
                return (null, null);
            }

            // Parse metadata format: "EventTimeUTC=...; Location=...; EventPath=..."
            var parts = metadata.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
            string location = null;
            string eventPath = null;

            foreach (var part in parts)
            {
                var trimmed = part.Trim();
                if (trimmed.StartsWith("Location=", StringComparison.OrdinalIgnoreCase))
                {
                    location = trimmed.Substring("Location=".Length).Trim();
                }
                else if (trimmed.StartsWith("EventPath=", StringComparison.OrdinalIgnoreCase))
                {
                    eventPath = trimmed.Substring("EventPath=".Length).Trim();
                }
            }

            return (location, eventPath);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to read export metadata from {Path}", path);
            return (null, null);
        }
    }

    private static void SafeDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
