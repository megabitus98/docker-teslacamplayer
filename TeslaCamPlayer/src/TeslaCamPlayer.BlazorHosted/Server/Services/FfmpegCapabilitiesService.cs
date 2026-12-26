using System.Diagnostics;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public class FfmpegCapabilitiesService : IFfmpegCapabilities
{
    private readonly Lazy<string> _preferred = new(Probe, LazyThreadSafetyMode.ExecutionAndPublication);

    public string GetPreferredEncoder() => _preferred.Value;

    private static string Probe()
    {
        foreach (var encoder in ExportEncoder.CandidatesInPriorityOrder)
        {
            // Presence in `ffmpeg -encoders` is not trusted — Ubuntu's build lists h264_nvenc
            // on GPU-less machines — so each candidate runs a real 3-frame null encode.
            if (encoder == ExportEncoder.Software || ProbeEncoder(encoder))
            {
                Log.Information("Export encoder selected: {Encoder}", encoder);
                return encoder;
            }

            Log.Debug("Export encoder probe failed: {Encoder}", encoder);
        }

        return ExportEncoder.Software;
    }

    /// <summary>
    /// Encodes three frames of the smallest size the export dialog offers. Recent GPUs refuse much smaller ones.
    /// </summary>
    public static IReadOnlyList<string> ProbeArguments(string encoder)
    {
        var suffix = ExportEncoder.FilterSuffix(encoder);
        string[] filter = suffix.Length > 0 ? ["-vf", suffix.TrimStart(',')] : [];
        return
        [
            "-hide_banner", "-v", "error", .. ExportEncoder.GlobalArgs(encoder),
            "-f", "lavfi", "-i", "color=black:size=1280x720:rate=30", .. filter,
            "-frames:v", "3", "-c:v", encoder, "-f", "null", "-"
        ];
    }

    private static bool ProbeEncoder(string encoder)
    {
        try
        {
            var psi = new ProcessStartInfo("ffmpeg")
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            foreach (var a in ProbeArguments(encoder))
                psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc == null)
                return false;

            proc.StandardOutput.ReadToEnd();
            var errors = proc.StandardError.ReadToEnd();
            if (!proc.WaitForExit(10_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            if (proc.ExitCode == 0)
                return true;

            Log.Information("Export encoder {Encoder} does not work here: {Reason}", encoder, errors.Trim().ReplaceLineEndings(" | "));
            return false;
        }
        catch
        {
            return false;
        }
    }
}
