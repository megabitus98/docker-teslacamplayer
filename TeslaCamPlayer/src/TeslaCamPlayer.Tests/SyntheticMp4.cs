using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Google.Protobuf;
using TeslaCamPlayer.BlazorHosted.Server.Models;

namespace TeslaCamPlayer.Tests;

/// <summary>Smallest MP4 the server-side readers accept, in the layouts the tests need.</summary>
internal static class SyntheticMp4
{
    public const uint Timescale = 10_000;

    public static byte[] Build(
        IReadOnlyList<byte[]> samples,
        uint[] durations = null,
        int samplesPerChunk = int.MaxValue,
        bool moovFirst = false,
        bool co64 = false,
        int moovPadding = 0,
        int chunkGap = 0,
        uint timescale = Timescale,
        uint[] syncSamples = null,
        uint[] compositionOffsets = null)
    {
        durations ??= Enumerable.Repeat(300u, samples.Count).ToArray();
        samplesPerChunk = Math.Min(samplesPerChunk, samples.Count);
        var head = Concat(Box("ftyp", new byte[24]), Box("free"));

        byte[] Moov(long dataStart) => BuildMoov(
            samples, durations, samplesPerChunk, co64, dataStart, moovPadding, chunkGap, timescale,
            syncSamples, compositionOffsets);

        var dataStart = head.Length + 8 + (moovFirst ? Moov(0).Length : 0);
        var mdat = Box("mdat", samples
            .SelectMany((sample, i) => new[] { new byte[i > 0 && i % samplesPerChunk == 0 ? chunkGap : 0], sample })
            .ToArray());
        return moovFirst
            ? Concat(head, Moov(dataStart), mdat)
            : Concat(head, mdat, Moov(dataStart));
    }

    /// <summary>
    /// A frame as Tesla writes it: SPS+PPS (keyframes), telemetry SEI (when driving), slice. When the recorder drops a
    /// frame, the telemetry of the dropped one comes first in the next frame.
    /// </summary>
    public static byte[] Frame(
        SeiMetadata telemetry = null, bool keyframe = false, int sliceSize = 400, SeiMetadata droppedTelemetry = null)
    {
        var units = new List<byte[]>();
        if (keyframe)
        {
            units.Add(NalUnit([0x67, 0x64, 0x00, 0x0A]));
            units.Add(NalUnit([0x68, 0xCE, 0x01]));
        }

        foreach (var message in new[] { droppedTelemetry, telemetry }.Where(message => message != null))
        {
            units.Add(TelemetryNalUnit(message));
        }

        var slice = new byte[sliceSize];
        Array.Fill(slice, (byte)0x5A);
        slice[0] = (byte)(keyframe ? 0x65 : 0x41);
        units.Add(NalUnit(slice));
        return Concat(units.ToArray());
    }

    public static byte[] Concat(params byte[][] parts) => parts.SelectMany(part => part).ToArray();

    private static byte[] TelemetryNalUnit(SeiMetadata telemetry)
    {
        var unit = new List<byte> { 0x06, 0x05, 0x4D, 0x42, 0x42, 0x42, 0x69 };
        var zeros = 0;
        foreach (var value in telemetry.ToByteArray())
        {
            if (zeros >= 2 && value <= 3)
            {
                unit.Add(0x03);
                zeros = 0;
            }

            unit.Add(value);
            zeros = value == 0 ? zeros + 1 : 0;
        }

        unit.Add(0x80);
        return NalUnit(unit.ToArray());
    }

    private static byte[] NalUnit(byte[] content) => Concat(UInt32((uint)content.Length), content);

    private static byte[] BuildMoov(
        IReadOnlyList<byte[]> samples, uint[] durations, int samplesPerChunk, bool co64, long dataStart, int padding,
        int chunkGap, uint timescale, uint[] syncSamples, uint[] compositionOffsets)
    {
        var chunkOffsets = new List<long>();
        var position = dataStart;
        for (var i = 0; i < samples.Count; i++)
        {
            if (i % samplesPerChunk == 0)
            {
                position += i > 0 ? chunkGap : 0;
                chunkOffsets.Add(position);
            }

            position += samples[i].Length;
        }

        var fullChunks = samples.Count / samplesPerChunk;
        var lastChunk = samples.Count % samplesPerChunk;
        var runs = new List<byte[]> { UInt32(1), UInt32((uint)samplesPerChunk), UInt32(1) };
        if (lastChunk > 0)
        {
            runs.AddRange([UInt32((uint)fullChunks + 1), UInt32((uint)lastChunk), UInt32(1)]);
        }

        var stbl = Box("stbl",
            Box("stsd", UInt32(0), UInt32(1), Box("avc1", new byte[78])),
            Box("stts", UInt32(0), UInt32((uint)durations.Length), Concat(durations.Select(value => Concat(UInt32(1), UInt32(value))).ToArray())),
            Box("stsc", UInt32(0), UInt32((uint)runs.Count / 3), Concat(runs.ToArray())),
            syncSamples == null ? [] : Box("stss", UInt32(0), UInt32((uint)syncSamples.Length), Concat(syncSamples.Select(UInt32).ToArray())),
            compositionOffsets == null ? [] : Box("ctts", UInt32(0), UInt32((uint)compositionOffsets.Length), Concat(compositionOffsets.Select(value => Concat(UInt32(1), UInt32(value))).ToArray())),
            Box("stsz", UInt32(0), UInt32(0), UInt32((uint)samples.Count), Concat(samples.Select(sample => UInt32((uint)sample.Length)).ToArray())),
            co64
                ? Box("co64", UInt32(0), UInt32((uint)chunkOffsets.Count), Concat(chunkOffsets.Select(value => Concat(UInt32((uint)(value >> 32)), UInt32((uint)value))).ToArray()))
                : Box("stco", UInt32(0), UInt32((uint)chunkOffsets.Count), Concat(chunkOffsets.Select(value => UInt32((uint)value)).ToArray())));

        return Box("moov",
            Box("mvhd", new byte[12], UInt32(timescale), UInt32((uint)durations.Sum(value => value)), new byte[80]),
            Box("udta", new byte[padding]),
            Box("trak",
                Box("tkhd", new byte[84]),
                Box("mdia",
                    Box("mdhd", UInt32(0), UInt32(0), UInt32(0), UInt32(timescale), UInt32((uint)durations.Sum(value => value)), UInt32(0)),
                    Box("hdlr", UInt32(0), UInt32(0), Encoding.ASCII.GetBytes("vide"), new byte[13]),
                    Box("minf", Box("vmhd", new byte[12]), Box("dinf", new byte[28]), stbl))));
    }

    private static byte[] Box(string type, params byte[][] content)
    {
        var body = Concat(content);
        return Concat(UInt32((uint)body.Length + 8), Encoding.ASCII.GetBytes(type), body);
    }

    private static byte[] UInt32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }
}

internal sealed class TempDirectory : IDisposable
{
    public string FullPath { get; } = Directory.CreateTempSubdirectory("teslacam-tests-").FullName;

    public string Write(string name, byte[] content)
    {
        var path = System.IO.Path.Combine(FullPath, name);
        File.WriteAllBytes(path, content);
        return path;
    }

    public void Dispose() => Directory.Delete(FullPath, recursive: true);
}
