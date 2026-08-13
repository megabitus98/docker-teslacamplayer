using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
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

    public async Task<string> RenderHudFramesToDirectoryAsync(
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
            "[LOCATION DEBUG] HudRendererService.RenderHudFramesToDirectoryAsync called: seiMessages={SeiCount}, locationStreetCity={StreetCity}, fallbackLat={Lat}, fallbackLon={Lon}, renderLocationOverlay={RenderLocationOverlay}, renderMinimap={RenderMinimap}, hasLocationData={HasLocationData}",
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
            "Starting HUD rendering to directory: {Count} frames, {Width}x{Height}, {FrameRate} FPS, useMph={UseMph}",
            frames.Count,
            request.Width,
            request.Height,
            request.FrameRate,
            request.UseMph);

        // Create output directory
        Directory.CreateDirectory(request.OutputDirectory);

        // Create temp directory for SEI JSON
        var tempDir = Path.Combine(Path.GetTempPath(), $"hud-render-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        string seiJsonPath = null;
        Process process = null;

        try
        {
            // Serialize SEI messages to JSON file
            seiJsonPath = Path.Combine(tempDir, "sei-messages.json");
            var seiJson = SerializeSeiMessages(frames);
            await File.WriteAllTextAsync(seiJsonPath, seiJson, cancellationToken);
            Log.Debug("Wrote SEI JSON to: {Path}", seiJsonPath);
            request.SeiJsonPath = seiJsonPath;

            // Build Python command arguments
            var args = BuildPythonArgumentList(request);
            Log.Debug("Python arguments: {Args}", string.Join(' ', args));

            // Start Python process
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

            process = new Process { StartInfo = psi };

            // Capture stderr for progress/errors
            var stderrBuffer = new StringBuilder();
            process.ErrorDataReceived += (sender, e) =>
            {
                if (e.Data != null)
                {
                    stderrBuffer.AppendLine(e.Data);
                    Log.Debug("[HUD Renderer] {Message}", e.Data);
                }
            };

            Log.Information("Starting hud_renderer.py process");
            process.Start();
            process.BeginErrorReadLine();

            // Wait for process to complete
            await process.WaitForExitAsync(cancellationToken);

            var exitCode = process.ExitCode;
            if (exitCode != 0)
            {
                var stderr = stderrBuffer.ToString();
                Log.Error(
                    "HUD renderer process exited with code {ExitCode}. Stderr: {Stderr}",
                    exitCode,
                    stderr);
                throw new Exception($"HUD renderer failed with exit code {exitCode}");
            }

            Log.Information("HUD rendering completed successfully");
            return request.OutputDirectory;
        }
        catch (OperationCanceledException)
        {
            Log.Warning("HUD rendering was cancelled");
            process?.Kill(true);
            throw;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "HUD rendering failed");
            process?.Kill(true);
            throw;
        }
        finally
        {
            process?.Dispose();

            // Clean up temp files
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                    Log.Debug("Cleaned up temp directory: {TempDir}", tempDir);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to clean up temp directory: {TempDir}", tempDir);
            }
        }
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
            var throttlePct = msg.AcceleratorPedalPosition;
            if (throttlePct <= 1.2f)
            {
                throttlePct *= 100f; // some payloads report 0-1 range
            }
            throttlePct = Math.Clamp(throttlePct, 0f, 100f);

            var obj = new
            {
                vehicleSpeedMps = msg.VehicleSpeedMps,
                steeringWheelAngle = msg.SteeringWheelAngle,
                gearState = msg.GearState.ToString(),
                brakeApplied = msg.BrakeApplied,
                throttlePct,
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
