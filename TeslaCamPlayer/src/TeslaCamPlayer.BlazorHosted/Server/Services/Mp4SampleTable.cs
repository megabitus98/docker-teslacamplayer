using System.Buffers.Binary;
using System.Text;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>
/// Sample table of the first video track of an MP4 file: where every frame is, how big it is and how
/// long it is shown. Tesla writes <c>moov</c> (~20 KiB) at the end of the file, so this costs one
/// tail read instead of a walk through the 25-50 MB of video data.
/// </summary>
public sealed class Mp4SampleTable
{
    private const int TailReadSize = 64 * 1024;
    private const int MaxMoovSize = 64 * 1024 * 1024;
    private const int MaxTopLevelBoxes = 64;

    public string FilePath { get; private init; }
    public uint Timescale { get; private init; }
    public long[] Offsets { get; private init; }
    public uint[] Sizes { get; private init; }
    public uint[] Durations { get; private init; }

    /// <summary>1-based keyframe numbers, or null when every sample is a keyframe.</summary>
    public uint[] SyncSamples { get; private init; }

    /// <summary>Per-sample composition offsets, or null when frames are stored in display order.</summary>
    public int[] CompositionOffsets { get; private init; }

    // Complete boxes, header included, reusable in a rewritten moov.
    public byte[] Mvhd { get; private init; }
    public byte[] Tkhd { get; private init; }
    public byte[] Hdlr { get; private init; }
    public byte[] Vmhd { get; private init; }
    public byte[] Dinf { get; private init; }
    public byte[] Stsd { get; private init; }

    /// <summary>Start time of every frame.</summary>
    public Mp4FrameTimeline BuildTimeline()
    {
        var frameStartsMs = new double[Durations.Length];
        double acc = 0;
        for (var i = 0; i < frameStartsMs.Length; i++)
        {
            frameStartsMs[i] = acc;
            acc += Durations[i] / (double)Timescale * 1000.0;
        }

        return new Mp4FrameTimeline { FrameStartsMs = frameStartsMs, TotalDurationMs = acc, Timescale = Timescale };
    }

    /// <summary>Length of the video, or null when the file does not say: then ffprobe has to find out.</summary>
    public static async Task<TimeSpan?> TryReadDurationAsync(string path)
    {
        try
        {
            await using var stream = Open(path);
            var moov = await ReadMoovAsync(stream, CancellationToken.None).ConfigureAwait(false);
            return ReadDuration(Require(moov, "mvhd"));
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "No duration in the header of {Path}", path);
            return null;
        }
    }

    private static TimeSpan? ReadDuration(ReadOnlySpan<byte> mvhd)
    {
        var isLong = mvhd[0] == 1;
        var timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd[(isLong ? 20 : 12)..]);
        var duration = isLong ? BinaryPrimitives.ReadUInt64BigEndian(mvhd[24..]) : BinaryPrimitives.ReadUInt32BigEndian(mvhd[16..]);
        return (double)duration / timescale is > 0 and <= 24 * 60 * 60 and var seconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static FileStream Open(string path) => new(
        path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
        bufferSize: 0, FileOptions.Asynchronous | FileOptions.RandomAccess);

    /// <summary>Reads the table, or throws <see cref="InvalidDataException"/> when the file has no usable one.</summary>
    public static async Task<Mp4SampleTable> ReadAsync(string path, CancellationToken cancellationToken = default)
    {
        await using var stream = Open(path);
        var moov = await ReadMoovAsync(stream, cancellationToken).ConfigureAwait(false);
        try
        {
            return Parse(path, moov, stream.Length);
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            throw new InvalidDataException("A box is shorter than its fields.", ex);
        }
    }

    private static async Task<byte[]> ReadMoovAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var length = stream.Length;
        var tail = new byte[(int)Math.Min(TailReadSize, length)];
        stream.Position = length - tail.Length;
        await stream.ReadExactlyAsync(tail, cancellationToken).ConfigureAwait(false);

        // moov is the last box: its size field has to reach exactly to the end of the file.
        for (var at = tail.AsSpan().IndexOf("moov"u8); at >= 0;)
        {
            if (at >= 4 && BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(at - 4)) == tail.Length - at + 4)
                return tail[(at + 4)..];

            var next = tail.AsSpan(at + 1).IndexOf("moov"u8);
            at = next < 0 ? -1 : at + 1 + next;
        }

        // Any other layout (faststart, moov larger than the tail read): walk the top-level boxes.
        var header = new byte[16];
        long position = 0;
        for (var i = 0; i < MaxTopLevelBoxes && position + 8 <= length; i++)
        {
            stream.Position = position;
            var read = await stream.ReadAtLeastAsync(header, 8, throwOnEndOfStream: true, cancellationToken).ConfigureAwait(false);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var headerSize = 8;
            if (size == 1 && read >= 16)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0)
            {
                size = length - position;
            }

            if (size < headerSize || size > length - position)
                break;

            if (header.AsSpan(4, 4).SequenceEqual("moov"u8))
            {
                if (size > MaxMoovSize)
                    break;

                var moov = new byte[size - headerSize];
                stream.Position = position + headerSize;
                await stream.ReadExactlyAsync(moov, cancellationToken).ConfigureAwait(false);
                return moov;
            }

            position += size;
        }

        throw new InvalidDataException("No readable moov box.");
    }

    private static Mp4SampleTable Parse(string path, ReadOnlySpan<byte> moov, long fileLength)
    {
        for (var rest = moov; TryReadBox(ref rest, out var type, out var box, out var content);)
        {
            if (type != "trak" || !TryFind(content, "mdia", out _, out var mdia) ||
                !TryFind(mdia, "hdlr", out var hdlr, out var hdlrContent) ||
                hdlrContent.Length < 12 || !hdlrContent.Slice(8, 4).SequenceEqual("vide"u8))
            {
                continue;
            }

            var mdhd = Require(mdia, "mdhd");
            var timescale = BinaryPrimitives.ReadUInt32BigEndian(mdhd[(mdhd[0] == 1 ? 20 : 12)..]);
            var minf = Require(mdia, "minf");
            var stbl = Require(minf, "stbl");
            var sizes = ReadSizes(Require(stbl, "stsz"));
            if (timescale == 0 || sizes.Length == 0)
                throw new InvalidDataException("Empty video track.");

            var offsets = ReadOffsets(stbl, sizes);
            for (var i = 0; i < sizes.Length; i++)
            {
                if (offsets[i] < 0 || offsets[i] > fileLength - sizes[i])
                    throw new InvalidDataException("Sample table points outside the file.");
            }

            return new Mp4SampleTable
            {
                FilePath = path,
                Timescale = timescale,
                Offsets = offsets,
                Sizes = sizes,
                Durations = ReadRuns(Require(stbl, "stts"), sizes.Length),
                SyncSamples = TryFind(stbl, "stss", out _, out var stss) ? ReadUInt32s(stss[4..]) : null,
                CompositionOffsets = TryFind(stbl, "ctts", out _, out var ctts)
                    ? Array.ConvertAll(ReadRuns(ctts, sizes.Length), value => unchecked((int)value))
                    : null,
                Mvhd = RequireBox(moov, "mvhd"),
                Tkhd = RequireBox(content, "tkhd"),
                Hdlr = hdlr.ToArray(),
                Vmhd = RequireBox(minf, "vmhd"),
                Dinf = RequireBox(minf, "dinf"),
                Stsd = RequireBox(stbl, "stsd")
            };
        }

        throw new InvalidDataException("No video track.");
    }

    private static uint[] ReadSizes(ReadOnlySpan<byte> stsz)
    {
        var uniform = BinaryPrimitives.ReadUInt32BigEndian(stsz[4..]);
        if (uniform == 0)
            return ReadUInt32s(stsz[8..]);

        var sizes = new uint[CheckedCount(BinaryPrimitives.ReadUInt32BigEndian(stsz[8..]))];
        Array.Fill(sizes, uniform);
        return sizes;
    }

    private static long[] ReadOffsets(ReadOnlySpan<byte> stbl, uint[] sizes)
    {
        long[] chunks;
        if (TryFind(stbl, "stco", out _, out var stco))
        {
            chunks = Array.ConvertAll(ReadUInt32s(stco[4..]), value => (long)value);
        }
        else
        {
            var co64 = Require(stbl, "co64");
            chunks = new long[Math.Min(CheckedCount(BinaryPrimitives.ReadUInt32BigEndian(co64[4..])), (co64.Length - 8) / 8)];
            for (var i = 0; i < chunks.Length; i++)
                chunks[i] = BinaryPrimitives.ReadInt64BigEndian(co64[(8 + i * 8)..]);
        }

        var stsc = Require(stbl, "stsc");
        var runs = Math.Min(CheckedCount(BinaryPrimitives.ReadUInt32BigEndian(stsc[4..])), (stsc.Length - 8) / 12);
        var offsets = new long[sizes.Length];
        var sample = 0;
        for (var run = 0; run < runs; run++)
        {
            var firstChunk = BinaryPrimitives.ReadUInt32BigEndian(stsc[(8 + run * 12)..]) - 1L;
            var perChunk = BinaryPrimitives.ReadUInt32BigEndian(stsc[(12 + run * 12)..]);
            var endChunk = run + 1 < runs
                ? BinaryPrimitives.ReadUInt32BigEndian(stsc[(20 + run * 12)..]) - 1L
                : chunks.Length;
            if (firstChunk < 0 || endChunk > chunks.Length)
                throw new InvalidDataException("Invalid chunk table.");

            for (var chunk = firstChunk; chunk < endChunk; chunk++)
            {
                var offset = chunks[chunk];
                for (var i = 0; i < perChunk && sample < sizes.Length; i++)
                {
                    offsets[sample] = offset;
                    offset += sizes[sample++];
                }
            }
        }

        if (sample != sizes.Length)
            throw new InvalidDataException("Chunk table does not cover every sample.");

        return offsets;
    }

    // stts and ctts share one layout: (sample count, value) pairs.
    private static uint[] ReadRuns(ReadOnlySpan<byte> content, int sampleCount)
    {
        var entries = Math.Min(CheckedCount(BinaryPrimitives.ReadUInt32BigEndian(content[4..])), (content.Length - 8) / 8);
        var values = new uint[sampleCount];
        var sample = 0;
        for (var i = 0; i < entries && sample < sampleCount; i++)
        {
            var count = BinaryPrimitives.ReadUInt32BigEndian(content[(8 + i * 8)..]);
            var value = BinaryPrimitives.ReadUInt32BigEndian(content[(12 + i * 8)..]);
            for (; count > 0 && sample < sampleCount; count--)
                values[sample++] = value;
        }

        return values;
    }

    private static uint[] ReadUInt32s(ReadOnlySpan<byte> countedList)
    {
        var values = new uint[Math.Min(CheckedCount(BinaryPrimitives.ReadUInt32BigEndian(countedList)), (countedList.Length - 4) / 4)];
        for (var i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadUInt32BigEndian(countedList[(4 + i * 4)..]);
        return values;
    }

    // The counts come from the file; a damaged one must not turn into a multi-gigabyte allocation.
    private static int CheckedCount(uint count)
        => count <= 10_000_000 ? (int)count : throw new InvalidDataException("Implausible table size.");

    private static ReadOnlySpan<byte> Require(ReadOnlySpan<byte> parent, string type)
        => TryFind(parent, type, out _, out var content) ? content : throw new InvalidDataException($"Missing {type} box.");

    private static byte[] RequireBox(ReadOnlySpan<byte> parent, string type)
        => TryFind(parent, type, out var box, out _) ? box.ToArray() : throw new InvalidDataException($"Missing {type} box.");

    private static bool TryFind(ReadOnlySpan<byte> parent, string type, out ReadOnlySpan<byte> box, out ReadOnlySpan<byte> content)
    {
        var rest = parent;
        while (TryReadBox(ref rest, out var found, out box, out content))
        {
            if (found == type)
                return true;
        }

        box = content = default;
        return false;
    }

    private static bool TryReadBox(scoped ref ReadOnlySpan<byte> rest, out string type, out ReadOnlySpan<byte> box, out ReadOnlySpan<byte> content)
    {
        type = null;
        box = content = default;
        if (rest.Length < 8)
            return false;

        long size = BinaryPrimitives.ReadUInt32BigEndian(rest);
        var headerSize = 8;
        if (size == 1 && rest.Length >= 16)
        {
            size = BinaryPrimitives.ReadInt64BigEndian(rest[8..]);
            headerSize = 16;
        }
        else if (size == 0)
        {
            size = rest.Length;
        }

        if (size < headerSize || size > rest.Length)
            return false;

        type = Encoding.ASCII.GetString(rest.Slice(4, 4));
        box = rest[..(int)size];
        content = box[headerSize..];
        rest = rest[(int)size..];
        return true;
    }
}
