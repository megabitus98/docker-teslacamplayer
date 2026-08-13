using System.Globalization;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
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
    // Tesla one-minute files commonly have timestamp/duration seams of up to ~1.4 s even
    // though their telemetry is continuous. Larger holes still reset route history.
    private static readonly TimeSpan SegmentSeamTolerance = TimeSpan.FromSeconds(2);

    private readonly ISeiParserService _seiParser;
    private readonly IMp4TimingService _mp4Timing;
    private readonly IMemoryCache _cache;

    public MinimapRouteService(
        ISeiParserService seiParser,
        IMp4TimingService mp4Timing,
        IMemoryCache cache)
    {
        _seiParser = seiParser;
        _mp4Timing = mp4Timing;
        _cache = cache;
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

        var response = await ExtractRouteAsync(clip, cancellationToken);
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

    private async Task<MinimapRouteResponse> ExtractRouteAsync(
        Clip clip,
        CancellationToken cancellationToken)
    {
        var result = new MinimapRouteResponse
        {
            FallbackLocation = clip.Event?.GetStreetAndCity() ?? ""
        };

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

            var messages = _seiParser.ExtractSeiMessages(front.FilePath);
            var timeline = messages.Count > 0
                ? await _mp4Timing.GetFrameTimelineAsync(front.FilePath)
                : null;

            if (messages.Count == 0 ||
                timeline?.FrameStartsMs == null ||
                timeline.FrameStartsMs.Length == 0)
            {
                breakBeforeNextValidPoint = true;
                continue;
            }

            var usableFrameCount = Math.Min(messages.Count, timeline.FrameStartsMs.Length);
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
                var metadata = messages[frameIndex];

                if (!IsValidCoordinate(metadata.LatitudeDeg, metadata.LongitudeDeg))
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

                result.Points.Add(point);
                previousPoint = point;
                breakBeforeNextValidPoint = false;
            }
        }

        return result;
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

        foreach (var front in clip.Segments
                     .OrderBy(segment => segment.StartDate)
                     .Select(segment => segment.CameraFront))
        {
            signature.Append('|');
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
