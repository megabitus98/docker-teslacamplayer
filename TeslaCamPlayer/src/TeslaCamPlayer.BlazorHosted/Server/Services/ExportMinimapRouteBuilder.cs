using System;
using System.Collections.Generic;
using System.Linq;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public static class ExportMinimapRouteBuilder
{
    private const double SampleIntervalSeconds = 0.25;
    private const double WebMercatorLatitudeLimit = 85.05113;
    private const double ImplausibleDistanceMetres = 500;
    private const double ImplausibleSpeedMetresPerSecond = 100;

    public static MinimapRouteResponse Build(
        IReadOnlyList<SeiMetadata> frames,
        double frameRate,
        IReadOnlyList<double> routeHistoryResetSeconds,
        string fallbackLocation)
    {
        var result = new MinimapRouteResponse
        {
            FallbackLocation = fallbackLocation ?? ""
        };
        if (frames == null || frames.Count == 0 || frameRate <= 0)
        {
            return result;
        }

        var stride = Math.Max(1, (int)Math.Round(frameRate * SampleIntervalSeconds));
        var resets = (routeHistoryResetSeconds ?? Array.Empty<double>())
            .Where(double.IsFinite)
            .OrderBy(seconds => seconds)
            .ToArray();
        var resetIndex = 0;
        var breakBeforeNext = true;
        MinimapRoutePoint previous = null;

        for (var frameIndex = 0; frameIndex < frames.Count; frameIndex += stride)
        {
            var seconds = frameIndex / frameRate;
            while (resetIndex < resets.Length && resets[resetIndex] <= seconds + 0.000_001)
            {
                breakBeforeNext = true;
                resetIndex++;
            }

            var frame = frames[frameIndex];
            if (frame is null || !IsValidCoordinate(frame.LatitudeDeg, frame.LongitudeDeg))
            {
                breakBeforeNext = true;
                continue;
            }

            var hasImplausibleJump = previous != null &&
                                     IsImplausibleJump(
                                         previous,
                                         frame.LatitudeDeg,
                                         frame.LongitudeDeg,
                                         seconds);
            var point = new MinimapRoutePoint
            {
                Seconds = seconds,
                Latitude = frame.LatitudeDeg,
                Longitude = frame.LongitudeDeg,
                Heading = NormalizeHeading(frame.HeadingDeg, previous?.Heading ?? 0),
                BreakBefore = breakBeforeNext || hasImplausibleJump
            };
            result.Points.Add(point);
            previous = point;
            breakBeforeNext = false;
        }

        var finalFrameIndex = frames.Count - 1;
        if (finalFrameIndex % stride != 0)
        {
            AddFinalPoint(
                result,
                frames[finalFrameIndex],
                finalFrameIndex / frameRate,
                breakBeforeNext);
        }

        return result;
    }

    private static void AddFinalPoint(
        MinimapRouteResponse result,
        SeiMetadata frame,
        double seconds,
        bool breakBefore)
    {
        if (frame is null || !IsValidCoordinate(frame.LatitudeDeg, frame.LongitudeDeg))
        {
            return;
        }

        var previous = result.Points.Count > 0 ? result.Points[^1] : null;
        result.Points.Add(new MinimapRoutePoint
        {
            Seconds = seconds,
            Latitude = frame.LatitudeDeg,
            Longitude = frame.LongitudeDeg,
            Heading = NormalizeHeading(frame.HeadingDeg, previous?.Heading ?? 0),
            BreakBefore = breakBefore || previous == null ||
                          IsImplausibleJump(
                              previous,
                              frame.LatitudeDeg,
                              frame.LongitudeDeg,
                              seconds)
        });
    }

    private static bool IsValidCoordinate(double? latitude, double? longitude)
        => latitude.HasValue &&
           longitude.HasValue &&
           double.IsFinite(latitude.Value) &&
           double.IsFinite(longitude.Value) &&
           latitude.Value is >= -WebMercatorLatitudeLimit and <= WebMercatorLatitudeLimit &&
           longitude.Value is >= -180 and <= 180 &&
           !(latitude.Value == 0 && longitude.Value == 0);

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
               distanceMetres / elapsedSeconds > ImplausibleSpeedMetresPerSecond;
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

        return earthRadiusMetres * 2 *
               Math.Atan2(Math.Sqrt(haversine), Math.Sqrt(1 - haversine));
    }

    private static double DegreesToRadians(double degrees)
        => degrees * Math.PI / 180;

    private static double NormalizeHeading(double heading, double fallback)
        => double.IsFinite(heading) ? (heading % 360 + 360) % 360 : fallback;
}
