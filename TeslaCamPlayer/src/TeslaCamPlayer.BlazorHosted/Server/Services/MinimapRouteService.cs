using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed class MinimapRouteService : IMinimapRouteService
{
    private const double SampleIntervalMs = 250;
    private const double WebMercatorLatitudeLimit = 85.05113;
    private const double ImplausibleDistanceMetres = 500;
    private const double ImplausibleSpeedMetresPerSecond = 100;
    private const double SpeedCheckMinimumDistanceMetres = 100;
    // The next one-minute file usually starts within 1.4 s, but a car that is busy saving takes up to ten seconds.
    // The route goes on through that; larger holes break it.
    private static readonly TimeSpan SegmentSeamTolerance = TimeSpan.FromSeconds(10);

    private readonly ISeiParserService _seiParser;
    private readonly IMemoryCache _cache;
    private readonly MinimapRouteStore _store;

    // One scan per event at a time. ponytail: gates are never removed, ~100 bytes per event ever opened.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    public MinimapRouteService(
        ISeiParserService seiParser,
        IMemoryCache cache,
        MinimapRouteStore store)
    {
        _seiParser = seiParser;
        _cache = cache;
        _store = store;
    }

    public async Task<MinimapRouteResponse> BuildRouteAsync(
        Clip clip,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(clip);

        var cacheKey = BuildCacheKey(clip);
        if (_cache.TryGetValue(cacheKey, out MinimapRouteResponse cached))
        {
            return cached;
        }

        // A caller that gives up takes its scan with it; the next one waiting starts over from a warm page cache.
        var gate = _gates.GetOrAdd(clip.DirectoryPath ?? "", _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_cache.TryGetValue(cacheKey, out cached))
            {
                return cached;
            }

            var isStorable = IsStorable(clip);
            var points = isStorable ? _store.TryLoad(clip.DirectoryPath, cacheKey) : null;
            if (points == null)
            {
                (points, var isComplete) = await ExtractPointsAsync(clip, cancellationToken);
                if (isStorable && isComplete)
                {
                    _store.Save(clip.DirectoryPath, cacheKey, points);
                }
            }

            var response = new MinimapRouteResponse
            {
                Points = points,
                FallbackLocation = clip.Event?.GetStreetAndCity() ?? ""
            };
            _cache.Set(
                cacheKey,
                response,
                new MemoryCacheEntryOptions
                {
                    Size = 1,
                    SlidingExpiration = TimeSpan.FromMinutes(20),
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromHours(2)
                });

            return response;
        }
        finally
        {
            gate.Release();
        }
    }

    public void RemoveRoute(string clipDirectoryPath) => _store.Remove(clipDirectoryPath);

    // Encrypted events play from temporary decrypted copies elsewhere; their route must not outlive those.
    private static bool IsStorable(Clip clip)
        => !string.IsNullOrWhiteSpace(clip.DirectoryPath) &&
           clip.Segments
               .Select(segment => segment.CameraFront?.FilePath)
               .Where(path => !string.IsNullOrWhiteSpace(path))
               .All(path => string.Equals(Path.GetDirectoryName(path), clip.DirectoryPath, StringComparison.OrdinalIgnoreCase));

    private async Task<(List<MinimapRoutePoint> Points, bool IsComplete)> ExtractPointsAsync(
        Clip clip,
        CancellationToken cancellationToken)
    {
        var points = new List<MinimapRoutePoint>();
        var isComplete = true;
        MinimapRoutePoint previousPoint = null;
        DateTime? previousSegmentEnd = null;
        var breakBeforeNextValidPoint = true;

        foreach (var segment in clip.Segments.OrderBy(segment => segment.StartDate))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (previousSegmentEnd.HasValue &&
                segment.StartDate - previousSegmentEnd.Value > SegmentSeamTolerance)
            {
                breakBeforeNextValidPoint = true;
            }

            previousSegmentEnd = segment.EndDate;
            var front = segment.CameraFront;
            if (front == null || string.IsNullOrWhiteSpace(front.FilePath))
            {
                breakBeforeNextValidPoint = true;
                continue;
            }

            SeiTelemetry telemetry;
            try
            {
                telemetry = await _seiParser.ReadTelemetryAsync(front.FilePath, cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Warning(ex, "Minimap route skips unreadable {Path}", front.FilePath);
                isComplete = false;
                breakBeforeNextValidPoint = true;
                continue;
            }

            var (frames, timeline) = telemetry;
            if (frames.Count == 0 ||
                timeline?.FrameStartsMs == null ||
                timeline.FrameStartsMs.Length == 0)
            {
                breakBeforeNextValidPoint = true;
                continue;
            }

            var usableFrameCount = Math.Min(frames.Count, timeline.FrameStartsMs.Length);
            if (usableFrameCount == 0)
            {
                breakBeforeNextValidPoint = true;
                continue;
            }

            var eventOffsetSeconds = (segment.StartDate - clip.StartDate).TotalSeconds;
            var sampleTimesMs = BuildSampleTimes(
                timeline,
                usableFrameCount,
                Math.Max(0, (segment.EndDate - segment.StartDate).TotalMilliseconds));

            foreach (var localMilliseconds in sampleTimesMs)
            {
                var frameIndex = timeline.FindFrameIndexForMs(localMilliseconds);
                frameIndex = Math.Clamp(frameIndex, 0, usableFrameCount - 1);
                var metadata = frames[frameIndex];

                if (metadata == null || !IsValidCoordinate(metadata.LatitudeDeg, metadata.LongitudeDeg))
                {
                    breakBeforeNextValidPoint = true;
                    continue;
                }

                var eventSeconds = eventOffsetSeconds + localMilliseconds / 1_000.0;
                if (previousPoint != null && eventSeconds <= previousPoint.Seconds)
                {
                    continue;
                }

                var hasImplausibleJump = previousPoint != null &&
                    IsImplausibleJump(
                        previousPoint,
                        metadata.LatitudeDeg,
                        metadata.LongitudeDeg,
                        eventSeconds);

                var point = new MinimapRoutePoint
                {
                    Seconds = eventSeconds,
                    Latitude = metadata.LatitudeDeg,
                    Longitude = metadata.LongitudeDeg,
                    Heading = NormalizeHeading(metadata.HeadingDeg, previousPoint?.Heading ?? 0),
                    BreakBefore = breakBeforeNextValidPoint || hasImplausibleJump
                };

                points.Add(point);
                previousPoint = point;
                breakBeforeNextValidPoint = false;
            }
        }

        return (points, isComplete);
    }

    private static IReadOnlyList<double> BuildSampleTimes(
        Mp4FrameTimeline timeline,
        int usableFrameCount,
        double segmentDurationMs)
    {
        var finalFrameStartMs = Math.Max(0, timeline.FrameStartsMs[usableFrameCount - 1]);
        var finalSampleMs = segmentDurationMs > 0
            ? Math.Min(segmentDurationMs, finalFrameStartMs)
            : finalFrameStartMs;
        var times = new List<double>();

        for (double milliseconds = 0; milliseconds <= finalSampleMs; milliseconds += SampleIntervalMs)
        {
            times.Add(milliseconds);
        }

        if (times.Count == 0 || finalFrameStartMs - times[^1] > 0.001)
        {
            times.Add(finalFrameStartMs);
        }

        return times;
    }

    private static bool IsValidCoordinate(double latitude, double longitude)
        => double.IsFinite(latitude) &&
           double.IsFinite(longitude) &&
           !(latitude == 0 && longitude == 0) &&
           latitude is >= -WebMercatorLatitudeLimit and <= WebMercatorLatitudeLimit &&
           longitude is >= -180 and <= 180;

    private static bool IsImplausibleJump(
        MinimapRoutePoint previous,
        double latitude,
        double longitude,
        double seconds)
    {
        var elapsedSeconds = seconds - previous.Seconds;
        if (elapsedSeconds <= 0)
        {
            return true;
        }

        var distanceMetres = HaversineDistanceMetres(
            previous.Latitude,
            previous.Longitude,
            latitude,
            longitude);

        return distanceMetres > ImplausibleDistanceMetres ||
               (distanceMetres > SpeedCheckMinimumDistanceMetres &&
                distanceMetres / elapsedSeconds > ImplausibleSpeedMetresPerSecond);
    }

    private static double HaversineDistanceMetres(
        double latitude1,
        double longitude1,
        double latitude2,
        double longitude2)
    {
        const double earthRadiusMetres = 6_371_000;
        var latitudeDelta = DegreesToRadians(latitude2 - latitude1);
        var longitudeDelta = DegreesToRadians(longitude2 - longitude1);
        var firstLatitude = DegreesToRadians(latitude1);
        var secondLatitude = DegreesToRadians(latitude2);
        var haversine =
            Math.Sin(latitudeDelta / 2) * Math.Sin(latitudeDelta / 2) +
            Math.Cos(firstLatitude) * Math.Cos(secondLatitude) *
            Math.Sin(longitudeDelta / 2) * Math.Sin(longitudeDelta / 2);

        return earthRadiusMetres * 2 * Math.Atan2(Math.Sqrt(haversine), Math.Sqrt(1 - haversine));
    }

    private static double DegreesToRadians(double degrees)
        => degrees * Math.PI / 180;

    private static double NormalizeHeading(double heading, double fallback)
    {
        if (!double.IsFinite(heading))
        {
            return fallback;
        }

        return (heading % 360 + 360) % 360;
    }

    private static string BuildCacheKey(Clip clip)
    {
        var signature = new StringBuilder("minimap-route:");
        signature.Append(clip.DirectoryPath ?? "");
        signature.Append('|');
        signature.Append(clip.StartDate.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));

        foreach (var segment in clip.Segments.OrderBy(segment => segment.StartDate))
        {
            var front = segment.CameraFront;
            signature.Append('|');
            signature.Append((segment.EndDate - segment.StartDate).Ticks.ToString(CultureInfo.InvariantCulture));
            signature.Append(':');
            if (front == null || string.IsNullOrWhiteSpace(front.FilePath))
            {
                signature.Append("<missing>");
                continue;
            }

            signature.Append(front.FilePath);
            try
            {
                var info = new FileInfo(front.FilePath);
                signature.Append(':');
                signature.Append(info.Exists
                    ? info.Length.ToString(CultureInfo.InvariantCulture)
                    : "<absent>");
                signature.Append(':');
                signature.Append(info.Exists
                    ? info.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                    : "0");
            }
            catch
            {
                signature.Append(":<unreadable>");
            }
        }

        return signature.ToString();
    }
}
