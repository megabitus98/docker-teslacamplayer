using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public class HudRendererService : IHudRendererService
{
    protected virtual string PythonExecutable =>
#if DOCKER
        "python3";
#else
        // Windows typically uses "python", Linux uses "python3"
        OperatingSystem.IsWindows() ? "python" : "python3";
#endif

    protected virtual string HudRendererScript =>
#if DOCKER
        "/app/teslacamplayer/lib/hud_renderer.py";
#else
        Path.Combine(AppContext.BaseDirectory, "lib", "hud_renderer.py");
#endif

    public async Task<HudFrameStream> StartAsync(
        List<HudTelemetryFrame> frames,
        HudRenderRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        // Allow rendering if location data is provided (and requested), even without SEI messages
        bool hasLocationData = (request.RenderLocationOverlay || request.AllowLocationFallback) &&
                               (!string.IsNullOrWhiteSpace(request.LocationStreetCity) ||
                                (request.FallbackLatitude.HasValue && request.FallbackLongitude.HasValue));

        Log.Information(
            "[LOCATION DEBUG] HudRendererService.StartAsync called: seiMessages={SeiCount}, locationStreetCity={StreetCity}, fallbackLat={Lat}, fallbackLon={Lon}, renderLocationOverlay={RenderLocationOverlay}, renderMinimap={RenderMinimap}, hasLocationData={HasLocationData}",
            frames?.Count ?? 0,
            request.LocationStreetCity ?? "(null)",
            request.FallbackLatitude?.ToString() ?? "(null)",
            request.FallbackLongitude?.ToString() ?? "(null)",
            request.RenderLocationOverlay,
            request.RenderMinimap,
            hasLocationData);

        if ((frames == null || frames.Count == 0) && !hasLocationData && !request.RenderMinimap)
        {
            Log.Warning("[LOCATION DEBUG] No SEI messages and no location data to render - returning null");
            return null;
        }

        // If no SEI messages but we have location data, create empty list to render location-only overlay
        if ((frames == null || frames.Count == 0) && hasLocationData)
        {
            Log.Information("[LOCATION DEBUG] No SEI messages, but rendering location-only overlay");
            frames = new List<HudTelemetryFrame> { new(null) }; // Single empty frame for location overlay (no HUD telemetry)
        }

        frames ??= new List<HudTelemetryFrame> { new(null) };

        Log.Information(
            "Starting HUD rendering: {Count} frames, {Width}x{Height}, {FrameRate} FPS, useMph={UseMph}",
            frames.Count,
            request.Width,
            request.Height,
            request.FrameRate,
            request.UseMph);

        // Create output directory
        Directory.CreateDirectory(request.OutputDirectory);

        // Serialize SEI messages to JSON file
        request.SeiJsonPath = Path.Combine(request.OutputDirectory, "sei-messages.json");
        await File.WriteAllTextAsync(request.SeiJsonPath, SerializeSeiMessages(frames), cancellationToken);
        Log.Debug("Wrote SEI JSON to: {Path}", request.SeiJsonPath);

        // Build Python command arguments
        var args = BuildPythonArgumentList(request);
        Log.Debug("Python arguments: {Args}", string.Join(' ', args));

        var psi = new ProcessStartInfo
        {
            FileName = PythonExecutable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in args)
        {
            psi.ArgumentList.Add(argument);
        }

        Log.Information("Starting hud_renderer.py process");
        return await HudFrameStream.StartAsync(psi, cancellationToken);
    }

    private IReadOnlyList<string> BuildPythonArgumentList(HudRenderRequest request)
    {
        var args = new List<string>
        {
            HudRendererScript,
            "--sei-json", request.SeiJsonPath,
            "--output-dir", request.OutputDirectory,
            "--width", request.Width.ToString(CultureInfo.InvariantCulture),
            "--height", request.Height.ToString(CultureInfo.InvariantCulture),
            "--framerate", request.FrameRate.ToString("0.##", CultureInfo.InvariantCulture)
        };
        if (request.UseMph)
        {
            args.Add("--use-mph");
        }

        if (request.RenderSeiHud)
        {
            args.Add("--enable-sei-hud");
        }

        if (request.RenderMinimap)
        {
            args.Add("--enable-minimap");

            if (!string.IsNullOrWhiteSpace(request.RouteJsonPath))
            {
                args.Add("--route-json");
                args.Add(request.RouteJsonPath);
            }

            if (request.ShowMinimapCoordinates)
            {
                args.Add("--show-minimap-coordinates");
            }
        }

        if (!string.IsNullOrWhiteSpace(request.LocationStreetCity))
        {
            args.Add("--location-text");
            args.Add(request.LocationStreetCity);
        }

        if (request.FallbackLatitude.HasValue)
        {
            args.Add("--fallback-lat");
            args.Add(request.FallbackLatitude.Value.ToString("0.######", CultureInfo.InvariantCulture));
        }

        if (request.FallbackLongitude.HasValue)
        {
            args.Add("--fallback-lon");
            args.Add(request.FallbackLongitude.Value.ToString("0.######", CultureInfo.InvariantCulture));
        }

        if (request.RenderLocationOverlay)
        {
            args.Add("--enable-location-overlay");
        }

        if (request.AllowLocationFallback)
        {
            args.Add("--allow-location-fallback");
        }

        return args;
    }

    private string SerializeSeiMessages(List<HudTelemetryFrame> frames)
    {
        // Convert SeiMetadata objects to JSON-friendly format
        var jsonArray = new List<object>();

        foreach (var frame in frames)
        {
            var msg = frame.Telemetry;
            if (msg == null)
            {
                jsonArray.Add(null);
                continue;
            }

            // Convert to camelCase properties for Python compatibility
            var obj = new
            {
                vehicleSpeedMps = Math.Abs(msg.VehicleSpeedMps), // negative in reverse
                steeringWheelAngle = msg.SteeringWheelAngle,
                gearState = msg.GearState.ToString(),
                brakeApplied = msg.BrakeApplied,
                throttlePct = Math.Clamp(msg.AcceleratorPedalPosition, 0f, 100f),
                leftBlinkerOn = msg.BlinkerOnLeft,
                rightBlinkerOn = msg.BlinkerOnRight,
                autopilotState = msg.AutopilotState.ToString(),
                latitude = msg.LatitudeDeg,
                longitude = msg.LongitudeDeg,
                heading = NormalizeHeading(msg.HeadingDeg),
                routeSeconds = frame.RouteSeconds,
                routeDiscontinuity = frame.RouteDiscontinuity
            };

            jsonArray.Add(obj);
        }

        return JsonSerializer.Serialize(jsonArray, new JsonSerializerOptions
        {
            WriteIndented = false
        });
    }

    private static double NormalizeHeading(double headingDeg)
    {
        var normalized = headingDeg % 360.0;
        if (normalized < 0)
        {
            normalized += 360.0;
        }

        return normalized;
    }
}
