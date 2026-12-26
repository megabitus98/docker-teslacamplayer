using Google.Protobuf;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Net.Http.Headers;
using Newtonsoft.Json;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Providers;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Controllers;

[ApiController]
[Route("Api/[action]")]
public class ApiController : ControllerBase
{
    private const int MaxExportIntervals = 20;

    // About 2-4 s of video: large enough to keep a hard disk reading sequentially.
    private const long MaxVideoResponseBytes = 2 * 1024 * 1024;

    private readonly IClipsService _clipsService;
    private readonly IRefreshProgressService _refreshProgressService;
    private readonly IExportService _exportService;
    private readonly ISettingsProvider _settingsProvider;
    private readonly ITeslaAuthService _teslaAuthService;
    private readonly IClipDecryptionService _clipDecryptionService;
    private readonly ISeiParserService _seiParser;
    private readonly IMinimapRouteService _minimapRouteService;
    private readonly IUpdateCheckService _updateCheckService;
    private readonly IEventVideoService _eventVideoService;
    private readonly IMemoryCache _memoryCache;

    public ApiController(
        ISettingsProvider settingsProvider,
        IClipsService clipsService,
        IRefreshProgressService refreshProgressService,
        IExportService exportService,
        ITeslaAuthService teslaAuthService,
        IClipDecryptionService clipDecryptionService,
        ISeiParserService seiParser,
        IMinimapRouteService minimapRouteService,
        IUpdateCheckService updateCheckService,
        IEventVideoService eventVideoService,
        IMemoryCache memoryCache)
    {
        _settingsProvider = settingsProvider;
        _clipsService = clipsService;
        _refreshProgressService = refreshProgressService;
        _exportService = exportService;
        _teslaAuthService = teslaAuthService;
        _clipDecryptionService = clipDecryptionService;
        _seiParser = seiParser;
        _minimapRouteService = minimapRouteService;
        _updateCheckService = updateCheckService;
        _eventVideoService = eventVideoService;
        _memoryCache = memoryCache;
    }

    [HttpGet]
    public async Task<Clip[]> GetClips(bool refreshCache = false)
        => await _clipsService.GetClipsAsync(refreshCache);

    [HttpPost]
    public async Task<IActionResult> StartRefresh()
    {
        await _clipsService.StartRefreshAsync();
        return Accepted();
    }

    [HttpGet]
    public async Task<ClipPagedResponse> GetClipsPaged(
        int skip = 0,
        int take = 50,
        [FromQuery] ClipType[]? types = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        [FromQuery] EventKind[]? kinds = null)
        => await _clipsService.GetClipsPagedAsync(skip, take, types, fromDate, toDate, kinds);

    /// <summary>One event of the list by its folder, as the list shows it (not decrypted).</summary>
    [HttpGet]
    public async Task<IActionResult> GetClip(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !TryGetRootFullPath(out var rootFullPath) || !PathSafety.IsUnder(rootFullPath, path))
            return BadRequest("Invalid path");

        return await _clipsService.GetClipByDirectoryAsync(path) is { } clip
            ? Ok(clip)
            : NotFound("This event is not in the library.");
    }

    [HttpGet]
    public async Task<DateTime[]> GetAvailableDates([FromQuery] ClipType[]? types = null, [FromQuery] EventKind[]? kinds = null)
        => await _clipsService.GetAvailableDatesAsync(types, kinds);

    [HttpGet]
    public async Task<int> GetClipIndexByDate(DateTime date, [FromQuery] ClipType[]? types = null, [FromQuery] EventKind[]? kinds = null)
        => await _clipsService.GetClipIndexByDateAsync(date, types, kinds);

    /// <summary>Where the events happened, for the map.</summary>
    [HttpGet]
    public async Task<EventLocationsResponse> EventLocations([FromQuery] ClipType[]? types = null, [FromQuery] EventKind[]? kinds = null)
        => await _clipsService.GetEventLocationsAsync(types, kinds);

    [HttpGet]
    public RefreshStatus GetRefreshStatus()
        => _refreshProgressService.GetStatus();

    private bool TryGetRootFullPath(out string rootFullPath)
    {
        rootFullPath = string.Empty;
        var clipsRootPath = _settingsProvider.Settings.ClipsRootPath;
        if (string.IsNullOrWhiteSpace(clipsRootPath))
        {
            return false;
        }

        try
        {
            rootFullPath = PathSafety.EnsureTrailingSeparator(Path.GetFullPath(clipsRootPath));
            return true;
        }
        catch
        {
            return false;
        }
    }

    [HttpGet]
    public AppConfig GetConfig()
    {
        var settings = _settingsProvider.Settings;
        return new AppConfig
        {
            EnableDelete = settings.EnableDelete,
            SpeedUnit = settings.SpeedUnit,
            TimeFormat = settings.TimeFormat,
            DateFormat = settings.DateFormat,
            UiBlurPx = settings.UiBlurPx
        };
    }

    [HttpGet]
    public Task<UpdateCheckResult> UpdateCheck(CancellationToken cancellationToken)
        => _updateCheckService.GetAsync(cancellationToken);

    [HttpGet]
    public async Task<TeslaConnectionStatus> TeslaStatus(CancellationToken cancellationToken)
        => await _teslaAuthService.ProbeAsync(cancellationToken);

    [HttpPost]
    public async Task<IActionResult> PrepareEvent(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return BadRequest("Missing path");

        var fullPath = Path.GetFullPath(path);
        if (!TryGetRootFullPath(out var rootFullPath))
            return BadRequest("Clips root path is not configured.");

        if (!PathSafety.IsUnder(rootFullPath, fullPath))
            return BadRequest("Invalid path");

        try
        {
            var errors = new List<FekError>();
            var clip = await _clipsService.PrepareEncryptedEventAsync(fullPath, cancellationToken, errors);
            var problem = errors.Count == 0 ? null
                : $"{errors.Count} video {(errors.Count == 1 ? "file" : "files")} of this event could not be decrypted: {errors[0].Message}";
            if (clip == null)
            {
                return Ok(new PrepareEventResponse
                {
                    Success = false,
                    ErrorCode = "DecryptFailed",
                    ErrorMessage = problem ?? "This event has no videos."
                });
            }

            return Ok(new PrepareEventResponse { Success = true, ErrorMessage = problem, Clip = clip });
        }
        catch (TeslaNotConnectedException ex)
        {
            return Ok(new PrepareEventResponse { Success = false, ErrorCode = "NotConnected", ErrorMessage = ex.Message });
        }
        catch (TeslaRefreshFailedException ex)
        {
            return Ok(new PrepareEventResponse { Success = false, ErrorCode = "RefreshFailed", ErrorMessage = ex.Message });
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PrepareEvent failed for {Path}", fullPath);
            return Ok(new PrepareEventResponse { Success = false, ErrorCode = "DecryptFailed", ErrorMessage = "Decryption failed." });
        }
    }

    [HttpGet]
    public AppSettingsResponse GetAppSettings()
        => _settingsProvider.GetAppSettings();

    [HttpPost]
    public IActionResult SaveAppSettings([FromBody] SaveAppSettingsRequest request)
    {
        var result = _settingsProvider.SaveAppSettings(request);
        if (result.Success && result.RequiresClipRefresh)
        {
            _clipsService.InvalidateCache();
        }

        return result.Success ? Ok(result) : BadRequest(result);
    }

    [HttpDelete]
    public async Task<IActionResult> DeleteEvent(string path)
    {
        var settings = _settingsProvider.Settings;
        if (!settings.EnableDelete)
            return StatusCode(403, "Delete function is disabled");

        if (!TryGetRootFullPath(out var rootFullPath))
            return BadRequest("Clips root path is not configured.");

        if (string.IsNullOrEmpty(path))
            return BadRequest("Invalid path");

        // Without the separator, a linked event loses its link and not the files behind it
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (!PathSafety.IsUnder(rootFullPath, fullPath))
            return BadRequest("Invalid path");

        try
        {
            // Only the folder of an event, never the clips folder itself or SavedClips with everything in it.
            // The folder of a RecentClips drive is made up and does not exist.
            if (await _clipsService.GetClipByDirectoryAsync(fullPath) is not { } clip || !Directory.Exists(fullPath))
                return NotFound("There is no event in this folder that can be deleted.");

            Directory.Delete(fullPath, true);
            await _clipsService.RemoveEventAsync(fullPath);
            _minimapRouteService.RemoveRoute(fullPath);
            if (clip.IsEncrypted)
                _clipDecryptionService.RemoveCachedEvent(fullPath);
            Log.Information("Deleted event folder: {Path}", fullPath);
            return Ok();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error deleting event folder {Path}", fullPath);
            return StatusCode(500, "The event could not be deleted. The clips folder may be read-only, or its files belong to another user.");
        }
    }

    [HttpGet("{path}.mp4")]
    public IActionResult Video(string path)
        => ServeFile(path, ".mp4", "video/mp4", true);

    // Serves the per-frame SEI telemetry of a clip as JSON so the browser HUD doesn't have to
    // re-download and parse the whole MP4. Same route shape as Video: /Api/SeiData/{escaped}.mp4
    [HttpGet("{path}.mp4")]
    public async Task<IActionResult> SeiData(string path, CancellationToken cancellationToken)
    {
        path = DecodeRouteValue(path) + ".mp4";
        path = Path.GetFullPath(path);
        if (!TryGetRootFullPath(out var rootFullPath))
            return BadRequest("Clips root path is not configured.");

        // Decrypted clips live in the cache directory, outside the clips root — allow those too.
        if (!PathSafety.IsUnder(rootFullPath, path) && !_clipDecryptionService.IsCachePath(path))
            return BadRequest("Invalid path");

        var file = new FileInfo(path);
        if (!file.Exists)
            return NotFound();

        // no-cache: the browser keeps its copy and only asks whether the file changed, which costs no read here.
        var etag = $"\"sei2-{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}\"";
        Response.Headers.CacheControl = "private,no-cache";
        Response.Headers.ETag = etag;
        if (Request.Headers.IfNoneMatch.Any(value =>
                string.Equals(value, etag, StringComparison.Ordinal)))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var (frames, timeline) = await _seiParser.ReadTelemetryAsync(path, cancellationToken);

        // Protobuf JSON (camelCase fields, enum value names, defaults included) — the exact
        // shape sei-hud.js normalizeTelemetry already understands. ~1 MB, so no copy as a string.
        var formatter = new JsonFormatter(JsonFormatter.Settings.Default.WithFormatDefaultValues(true));
        Response.ContentType = "application/json";
        await using var writer = new StreamWriter(Response.BodyWriter.AsStream(leaveOpen: true));
        writer.Write("{\"frameStartsMs\":");
        writer.Write(JsonConvert.SerializeObject(timeline?.FrameStartsMs));
        writer.Write(",\"frames\":[");
        for (var i = 0; i < frames.Count; i++)
        {
            if (i > 0) writer.Write(',');
            if (frames[i] == null) writer.Write("null");
            else formatter.Format(frames[i], writer);
        }
        writer.Write("]}");
        return new EmptyResult();
    }

    [HttpGet]
    public async Task<IActionResult> MinimapRoute(
        string clipDirectoryPath,
        CancellationToken cancellationToken)
    {
        var (clip, error) = await ResolveEventAsync(clipDirectoryPath, cancellationToken);
        return error ?? Ok(await _minimapRouteService.BuildRouteAsync(clip, cancellationToken));
    }

    /// <summary>How the event plays as one continuous stream per camera, see <see cref="EventVideo"/>.</summary>
    [HttpGet]
    public async Task<IActionResult> EventTimeline(string path, CancellationToken cancellationToken)
    {
        var (clip, error) = await ResolveEventAsync(path, cancellationToken);
        if (error != null)
            return error;

        // Playback asks for the videos right after this; they need the same (possibly just decrypted) clip.
        _memoryCache.Set(EventClipKey(path), clip, EventClipCacheOptions());
        Response.Headers.CacheControl = "no-cache";
        return Ok(_eventVideoService.BuildTimeline(clip));
    }

    /// <summary>All files of one camera of an event as a single seekable MP4.</summary>
    [HttpGet]
    [HttpHead]
    public async Task<IActionResult> EventVideo(string path, string camera, CancellationToken cancellationToken)
    {
        if (!_memoryCache.TryGetValue(EventClipKey(path), out Clip clip) || HasLostDecryptedFiles(clip))
        {
            (clip, var error) = await ResolveEventAsync(path, cancellationToken);
            if (error != null)
                return error;

            _memoryCache.Set(EventClipKey(path), clip, EventClipCacheOptions());
        }

        var video = await _eventVideoService.GetVideoAsync(clip, camera ?? "", cancellationToken);
        if (video == null)
            return NotFound();

        // The event was deleted or moved while it is open. What is known about it stays cached: finding that out again
        // for every retry costs more, and it plays on when the folder is back.
        if (video.Parts.FirstOrDefault(part => part.FilePath != null) is { FilePath: { } firstFile } && !System.IO.File.Exists(firstFile))
            return NotFound();

        LimitLongRange();
        // With a cacheable video Chrome asks its cache first, and that turns the open-ended ranges into ones
        // with an end: which LimitLongRange answers in parts as well.
        Response.Headers.CacheControl = "no-store";
        return File(
            new SegmentedFileStream(video.Parts),
            "video/mp4",
            video.LastModified,
            EntityTagHeaderValue.Parse(video.ETag),
            enableRangeProcessing: true);
    }

    // The clean-up of the decrypted files can take away those of an event that is still open: decrypt it again.
    private bool HasLostDecryptedFiles(Clip clip)
        => clip.Segments.SelectMany(segment => segment.VideoFiles)
            .Any(file => file != null && _clipDecryptionService.IsCachePath(file.FilePath) && !System.IO.File.Exists(file.FilePath));

    // Chrome and Firefox ask for "everything from here on" and stop reading once they have buffered enough,
    // which keeps the connection busy. They open at most six per HTTP/1.1 host, so six cameras would block
    // every other request (seeks, telemetry, map). Answering with a bounded part is valid HTTP: they ask for
    // the next part when they need it, and the connection is free in between. Safari does the same, but names
    // the last byte. An open end from WebKit is left alone, because it can take the end of such a part for the end of the video.
    private void LimitLongRange()
    {
        var range = Request.GetTypedHeaders().Range;
        if (range?.Unit != "bytes" || range.Ranges.Count != 1 || range.Ranges.First() is not { From: { } from, To: var to } ||
            from > long.MaxValue - MaxVideoResponseBytes)
            return;

        var userAgent = Request.Headers.UserAgent.ToString();
        if (to == null ? userAgent.Contains("Chrome/") || userAgent.Contains("Firefox/") : to - from >= MaxVideoResponseBytes)
            Request.Headers.Range = new RangeHeaderValue(from, from + MaxVideoResponseBytes - 1).ToString();
    }

    private static string EventClipKey(string path) => $"event-clip:{path}";

    private static MemoryCacheEntryOptions EventClipCacheOptions()
        => new() { Size = 1, SlidingExpiration = TimeSpan.FromMinutes(20) };

    /// <summary>Finds the event of a folder, decrypted when needed, after checking that the path may be read.</summary>
    private async Task<(Clip Clip, IActionResult Error)> ResolveEventAsync(string path, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (null, BadRequest("Missing clip directory path"));

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch
        {
            return (null, BadRequest("Invalid path"));
        }

        if (!TryGetRootFullPath(out var rootFullPath) ||
            !MinimapRoutePathPolicy.IsAllowed(
                rootFullPath,
                fullPath,
                _clipDecryptionService.IsCachePath))
        {
            return (null, BadRequest("Invalid path"));
        }

        var clip = await _clipsService.GetClipByDirectoryAsync(fullPath);
        if (clip == null)
            return (null, NotFound());

        if (clip.IsEncrypted)
        {
            var prepared = await _clipsService.PrepareEncryptedEventAsync(fullPath, cancellationToken);
            if (prepared == null)
                return (null, NotFound());

            clip = new Clip(prepared.Type, prepared.Segments)
            {
                DirectoryPath = fullPath,
                Event = clip.Event,
                ThumbnailUrl = prepared.ThumbnailUrl
            };
        }

        var filesAreAllowed = clip.Segments
            .SelectMany(segment => segment.VideoFiles)
            .Select(file => file?.FilePath)
            .Where(filePath => !string.IsNullOrWhiteSpace(filePath))
            .All(filePath => MinimapRoutePathPolicy.IsAllowed(
                rootFullPath,
                filePath,
                _clipDecryptionService.IsCachePath));
        return filesAreAllowed ? (clip, null) : (null, BadRequest("Invalid camera file path"));
    }

    [HttpGet]
    public IActionResult MinimapTheme()
    {
        const string etag = "\"minimap-theme-v1\"";
        Response.Headers.CacheControl = "public,max-age=86400,immutable";
        Response.Headers.ETag = etag;
        if (Request.Headers.IfNoneMatch.Any(value =>
                string.Equals(value, etag, StringComparison.Ordinal)))
        {
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var themePath = Path.Combine(AppContext.BaseDirectory, "lib", "minimap-theme.json");
        return System.IO.File.Exists(themePath)
            ? PhysicalFile(themePath, "application/json")
            : NotFound();
    }

    [HttpGet("{path}.png")]
    public IActionResult Thumbnail(string path)
        => ServeFile(path, ".png", "image/png");

    // ASP.NET has decoded a route value already, all but the slashes. Decoding it again would turn "a+b" into "a b".
    private static string DecodeRouteValue(string path) => path.Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);

    private IActionResult ServeFile(string path, string extension, string contentType, bool enableRangeProcessing = false)
    {
        path = DecodeRouteValue(path) + extension;

        path = Path.GetFullPath(path);
        if (!TryGetRootFullPath(out var rootFullPath))
            return BadRequest("Clips root path is not configured.");

        // Decrypted clips live in the cache directory, outside the clips root — allow those too.
        if (!PathSafety.IsUnder(rootFullPath, path) && !_clipDecryptionService.IsCachePath(path))
            return BadRequest($"File must be in subdirectory under \"{rootFullPath}\", but was \"{path}\"");

        if (!System.IO.File.Exists(path))
            return NotFound();

        return PhysicalFile(path, contentType, enableRangeProcessing);
    }

    [HttpGet]
    public IActionResult ExportFile(string path, bool watch = false)
    {
        if (string.IsNullOrWhiteSpace(path)) return BadRequest();
        path = Path.GetFullPath(path);
        var exportsRoot = Path.GetFullPath(_settingsProvider.Settings.ExportRootPath);
        if (!PathSafety.IsUnder(exportsRoot, path)) return BadRequest("Invalid path");
        if (!System.IO.File.Exists(path)) return NotFound();
        if (watch) return PhysicalFile(path, Path.GetExtension(path).ToLowerInvariant() == ".mov" ? "video/quicktime" : "video/mp4", enableRangeProcessing: true);
        // Same serving mechanism as ServeFile: PhysicalFile helper with range processing.
        return PhysicalFile(path, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: true);
    }

    [HttpGet]
    public async Task<IActionResult> ListExports()
        => Ok(await _exportService.ListExportsAsync());

    [HttpPost]
    public async Task<IActionResult> StartExport([FromBody] ExportRequest request)
    {
        if (request == null)
            return BadRequest("Missing request");

        if (string.IsNullOrWhiteSpace(request.ClipDirectoryPath))
        {
            Log.Warning("StartExport called with empty clip path.");
            return BadRequest("Clip path is invalid");
        }

        // ffmpeg input count is intervals x cameras x overlapping segments; an unbounded filtergraph
        // is an out-of-memory ffmpeg, so cap it here at the trust boundary.
        if (request.Intervals is { Count: > MaxExportIntervals })
        {
            Log.Warning("StartExport called with {Count} intervals, max is {Max}.", request.Intervals.Count, MaxExportIntervals);
            return BadRequest($"Too many intervals selected (max {MaxExportIntervals}).");
        }

        // Validate path is under root
        var fullPath = Path.GetFullPath(request.ClipDirectoryPath);
        if (!TryGetRootFullPath(out var rootFullPath))
            return BadRequest("Clips root path is not configured.");

        if (!PathSafety.IsUnder(rootFullPath, fullPath))
            return BadRequest("Clip path is invalid");

        request.ClipDirectoryPath = fullPath;
        var id = await _exportService.StartExportAsync(request);
        return Ok(new { jobId = id });
    }

    [HttpGet]
    public IActionResult ExportStatus(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return BadRequest();
        var st = _exportService.GetStatus(jobId);
        if (st == null) return NotFound();
        return Ok(st);
    }

    [HttpPost]
    public IActionResult CancelExport(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return BadRequest();
        var ok = _exportService.Cancel(jobId);
        return ok ? Ok() : NotFound();
    }

    [HttpDelete]
    public IActionResult DeleteExport(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId))
            return BadRequest("Job ID is required");

        try
        {
            return _exportService.DeleteExport(jobId, out var error) ? Ok() : NotFound(error);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error deleting export file for job {JobId}", jobId);
            return StatusCode(500, "Error deleting export");
        }
    }
}
