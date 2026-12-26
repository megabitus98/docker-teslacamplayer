using Google.Protobuf;
using Microsoft.Win32.SafeHandles;
using Serilog;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public class SeiParserService : ISeiParserService
{
    // Telemetry sits at the head of every frame, 13-35 KB apart. Reading only those heads costs one disk request
    // per frame (2,150 for a one-minute file, 21 s at 100 IOPS); reading straight through in large chunks passes
    // over the same tracks in a few dozen.
    private const int ScanBufferSize = 1024 * 1024;

    // SPS + PPS + telemetry take under 200 bytes, a dropped frame's telemetry about 100 more.
    private const int FrameHeadSize = 2048;

    // Finds every drive of 5 s or longer. In small batches: file reads block thread pool threads, which the video
    // responses need too.
    private const int ProbeIntervalSeconds = 4;
    private const int ProbeBatchSize = 4;

    private const int MaxMissingFrames = 3;

    public async Task<SeiTelemetry> ReadTelemetryAsync(string videoFilePath, CancellationToken cancellationToken = default)
    {
        Mp4SampleTable table;
        try
        {
            table = await Mp4SampleTable.ReadAsync(videoFilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidDataException ex)
        {
            Log.Warning("No telemetry from {Path}, it has no usable sample table: {Reason}", videoFilePath, ex.Message);
            return new SeiTelemetry([], null);
        }

        using var handle = File.OpenHandle(
            videoFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
        if (!await HasTelemetryAsync(handle, table, cancellationToken).ConfigureAwait(false))
        {
            return new SeiTelemetry([], null);
        }

        var frames = ScanFrames(handle, table, cancellationToken);
        Log.Information("Read the telemetry of {Count} frames from {Path}", frames.Count(frame => frame != null), videoFilePath);
        FillShortGaps(frames);
        return new SeiTelemetry(frames, table.BuildTimeline());
    }

    // Now and then a drive has a frame or two without telemetry. Longer gaps mean that the car was parked.
    private static void FillShortGaps(List<SeiMetadata> frames)
    {
        for (var frame = 1; frame < frames.Count; frame++)
        {
            if (frames[frame] == null && frames[frame - 1] != null &&
                frames.Skip(frame + 1).Take(MaxMissingFrames).Any(next => next != null))
            {
                frames[frame] = frames[frame - 1];
            }
        }
    }

    // Parked clips have no telemetry at all, so a few frames decide. They are spread over the whole file because
    // telemetry starts and stops inside a file when the car drives off or parks.
    private static async Task<bool> HasTelemetryAsync(
        SafeFileHandle handle, Mp4SampleTable table, CancellationToken cancellationToken)
    {
        foreach (var batch in ProbeFrames(table).Chunk(ProbeBatchSize))
        {
            var found = await Task.WhenAll(batch.Select(async frame =>
            {
                var head = new byte[Math.Min(FrameHeadSize, table.Sizes[frame])];
                var read = await RandomAccess.ReadAsync(handle, head, table.Offsets[frame], cancellationToken).ConfigureAwait(false);
                return FindTelemetry(head.AsSpan(0, read)) != null;
            })).ConfigureAwait(false);
            if (found.Contains(true))
            {
                return true;
            }
        }

        return false;
    }

    // By time, not by frame number: the frame rate varies inside a file.
    private static IEnumerable<int> ProbeFrames(Mp4SampleTable table)
    {
        long time = 0, nextProbe = 0;
        for (var frame = 0; frame < table.Durations.Length; frame++)
        {
            if (time >= nextProbe || frame == table.Durations.Length - 1)
            {
                yield return frame;
                nextProbe = time + ProbeIntervalSeconds * (long)table.Timescale;
            }

            time += table.Durations[frame];
        }
    }

    private static List<SeiMetadata> ScanFrames(SafeFileHandle handle, Mp4SampleTable table, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(handle, FileAccess.Read, ScanBufferSize);
        var buffer = new byte[FrameHeadSize];
        var frames = new List<SeiMetadata>(table.Offsets.Length);
        for (var frame = 0; frame < table.Offsets.Length; frame++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var head = buffer.AsSpan(0, (int)Math.Min(FrameHeadSize, table.Sizes[frame]));
            stream.Position = table.Offsets[frame];
            stream.ReadExactly(head);
            frames.Add(FindTelemetry(head));
        }

        return frames;
    }

    // When the recorder drops a frame, its telemetry is written ahead of the next frame's own: the last one counts.
    private static SeiMetadata FindTelemetry(Span<byte> frame)
    {
        SeiMetadata telemetry = null;
        while (frame.Length >= 6)
        {
            var nalSize = BinaryPrimitives.ReadUInt32BigEndian(frame);
            var nalType = frame[4] & 0x1F;

            // Slices (1-5) end the search: SEI only comes before them.
            if (nalType is >= 1 and <= 5 || nalSize > frame.Length - 4)
            {
                break;
            }

            // NAL type 6 = SEI, payload type 5 = user data unregistered
            if (nalType == 6 && frame[5] == 5)
            {
                telemetry = DecodeSei(frame.Slice(4, (int)nalSize)) ?? telemetry;
            }

            frame = frame[(4 + (int)nalSize)..];
        }

        return telemetry;
    }

    private static SeiMetadata DecodeSei(Span<byte> nalData)
    {
        if (nalData.Length < 4)
        {
            return null;
        }

        // Skip NAL header and find UUID marker
        // Tesla SEI has signature: multiple 0x42 bytes followed by 0x69
        int i = 3;
        while (i < nalData.Length && nalData[i] == 0x42)
        {
            i++;
        }

        if (i <= 3 || i + 1 >= nalData.Length || nalData[i] != 0x69)
        {
            return null;
        }

        try
        {
            // Remove H.264 emulation prevention bytes and parse protobuf
            var payloadStart = i + 1;
            var payloadEnd = nalData.Length - 1; // Remove trailing 0x80 stop bit
            return SeiMetadata.Parser.ParseFrom(StripEmulationBytes(nalData[payloadStart..payloadEnd]));
        }
        catch (Exception ex)
        {
            Log.Debug("Failed to decode SEI protobuf: {Message}", ex.Message);
            return null;
        }
    }

    // In place: the result is never longer than the input.
    private static ReadOnlySpan<byte> StripEmulationBytes(Span<byte> data)
    {
        int length = 0, zeros = 0;

        foreach (var b in data)
        {
            // H.264 emulation prevention: skip 0x03 after two 0x00 bytes
            if (zeros >= 2 && b == 0x03)
            {
                zeros = 0;
                continue;
            }

            data[length++] = b;
            zeros = b == 0 ? zeros + 1 : 0;
        }

        return data[..length];
    }
}
