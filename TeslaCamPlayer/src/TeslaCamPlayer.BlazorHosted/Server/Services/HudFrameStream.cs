using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Serilog;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>One rectangle of the output frame that the HUD renderer draws on.</summary>
public readonly record struct HudRegion(int X, int Y, int Width, int Height);

/// <summary>
/// A running hud_renderer.py. Every frame is one raw RGBA image with the <see cref="Regions"/> stacked top
/// to bottom, which ffmpeg reads from the pipe while it is being rendered. Dispose stops the renderer.
/// </summary>
public sealed class HudFrameStream : IDisposable
{
    private readonly Process _process;
    private readonly StringBuilder _stderr = new();
    private CancellationTokenRegistration _killOnCancel;

    private HudFrameStream(ProcessStartInfo startInfo)
        => _process = new Process { StartInfo = startInfo };

    public IReadOnlyList<HudRegion> Regions { get; private set; }
    public int Width => Regions.Max(r => r.Width);
    public int Height => Regions.Sum(r => r.Height);

    /// <summary>Starts the renderer and waits until it has announced its regions.</summary>
    public static async Task<HudFrameStream> StartAsync(ProcessStartInfo startInfo, CancellationToken cancellationToken)
    {
        var stream = new HudFrameStream(startInfo);
        try
        {
            stream._process.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrEmpty(e.Data)) return;
                lock (stream._stderr) stream._stderr.AppendLine(e.Data);
                Log.Debug("[HUD Renderer] {Message}", e.Data);
            };
            stream._process.Start();
            stream._process.BeginErrorReadLine();
            // A blocked pipe read does not see the token on every OS; the end of the process always ends it.
            stream._killOnCancel = cancellationToken.Register(stream.Kill);

            var header = await ReadLineAsync(stream._process.StandardOutput.BaseStream, cancellationToken);
            if (header == null)
                await stream.ThrowIfFailedAsync(cancellationToken);
            stream.Regions = ParseRegions(header);
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Copies all frames to <paramref name="destination"/>. Throws when the renderer did not finish cleanly or sent
    /// less than <paramref name="frameCount"/> frames: ffmpeg would end the video there and report success.
    /// </summary>
    public async Task CopyToAsync(Stream destination, int frameCount, CancellationToken cancellationToken)
    {
        var missing = (long)frameCount * Width * Height * 4;
        var buffer = new byte[128 * 1024];
        int read;
        while ((read = await _process.StandardOutput.BaseStream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            missing -= read;
        }

        await ThrowIfFailedAsync(cancellationToken);
        if (missing > 0)
            throw new InvalidOperationException("The HUD renderer stopped early.");
    }

    public void Dispose()
    {
        _killOnCancel.Dispose();
        Kill();
        _process.Dispose();
    }

    /// <summary>Parses the renderer's first output line: "x,y,width,height" per region, separated by spaces.</summary>
    public static IReadOnlyList<HudRegion> ParseRegions(string header)
    {
        var regions = (header ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(region => region.Split(',').Select(n => int.Parse(n, CultureInfo.InvariantCulture)).ToArray())
            .Select(n => new HudRegion(n[0], n[1], n[2], n[3]))
            .ToList();
        return regions.Count > 0 ? regions : throw new InvalidDataException("HUD renderer announced no regions.");
    }

    private void Kill()
    {
        try
        {
            if (_process.HasExited)
                return;
            _process.Kill(entireProcessTree: true);
            // Windows cannot delete the job directory while the renderer still has a file open in it.
            _process.WaitForExit(5_000);
        }
        catch (Exception ex)
        {
            // Never started, or exited in between.
            Log.Debug(ex, "HUD renderer was not running");
        }
    }

    private async Task ThrowIfFailedAsync(CancellationToken cancellationToken)
    {
        await _process.WaitForExitAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (_process.ExitCode == 0)
            return;

        lock (_stderr)
            Log.Error("HUD renderer process exited with code {ExitCode}. Stderr: {Stderr}", _process.ExitCode, _stderr);
        throw new InvalidOperationException($"HUD renderer failed with exit code {_process.ExitCode}");
    }

    // Byte by byte on purpose: a buffered reader would swallow the start of the first frame.
    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var one = new byte[1];
        while (await stream.ReadAsync(one, cancellationToken) > 0)
        {
            if (one[0] == '\n')
                return line.ToString();
            line.Append((char)one[0]);
        }

        return null;
    }
}
