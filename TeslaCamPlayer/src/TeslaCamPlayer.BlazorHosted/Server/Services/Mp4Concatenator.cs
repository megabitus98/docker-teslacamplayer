using System.Buffers.Binary;
using System.Text;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>
/// Joins the one-minute files of one camera into a single virtual MP4: a new <c>moov</c> up front, then
/// the untouched frame data of every file. Nothing is re-encoded or copied. The browser sees one long
/// video, so there is no source switch every minute and a seek anywhere is a single range request.
/// </summary>
public static class Mp4Concatenator
{
    // About a second. Tesla writes a whole minute as one chunk, and with chunks that long AVFoundation (Safari, every
    // browser on an iPhone) often loads the first second only and stops there for good.
    private const int FramesPerChunk = 36;

    /// <param name="StartSeconds">Where the file's first frame belongs in the joined video.</param>
    public readonly record struct Input(Mp4SampleTable Table, double StartSeconds);

    /// <summary>
    /// Frames keep their own durations; the frame before a hole (camera started later, file missing) stays
    /// on screen until the next one is due, so every camera built with the same times stays aligned.
    /// </summary>
    public static IReadOnlyList<SegmentedFileStream.Part> Build(IReadOnlyList<Input> inputs, double totalSeconds)
    {
        if (inputs.Count == 0)
            throw new ArgumentException("At least one file is required.", nameof(inputs));

        var first = inputs[0].Table;
        var timescale = first.Timescale;
        var sizes = new List<uint>();
        var durations = new List<long>();
        var syncSamples = new List<uint>();
        var compositionOffsets = new List<int>();
        // One chunk per contiguous run of frames. Tesla files are exactly one run each.
        var chunks = new List<(string Path, long Offset, long Length, uint Samples)>();
        long clock = 0;

        foreach (var (table, startSeconds) in inputs)
        {
            var fileStart = ToTicks(startSeconds, timescale);
            HoldUntil(durations, ref clock, fileStart);

            var firstSample = sizes.Count;
            long sourceClock = 0;
            for (var i = 0; i < table.Sizes.Length; i++)
            {
                // Rescaling the running total instead of each frame keeps rounding from adding up. The very
                // first frame also covers the time before the camera started: its clock is still at zero.
                sourceClock += table.Durations[i];
                var end = fileStart + sourceClock * timescale / table.Timescale;
                durations.Add(end - clock);
                clock = end;
                sizes.Add(table.Sizes[i]);
                compositionOffsets.Add(table.CompositionOffsets == null
                    ? 0
                    : (int)((long)table.CompositionOffsets[i] * timescale / table.Timescale));

                if (table.SyncSamples == null)
                    syncSamples.Add((uint)(firstSample + i + 1));

                if (i > 0 && table.Offsets[i] == table.Offsets[i - 1] + table.Sizes[i - 1])
                {
                    var last = chunks[^1];
                    chunks[^1] = last with { Length = last.Length + table.Sizes[i], Samples = last.Samples + 1 };
                }
                else
                {
                    chunks.Add((table.FilePath, table.Offsets[i], table.Sizes[i], 1));
                }
            }

            if (table.SyncSamples != null)
                syncSamples.AddRange(table.SyncSamples.Select(sample => sample + (uint)firstSample));
        }

        HoldUntil(durations, ref clock, ToTicks(totalSeconds, timescale));

        var fileType = Box("ftyp", "isom"u8.ToArray(), UInt32(512), "isomiso2mp41"u8.ToArray());
        byte[] BuildMoov(long dataStart) => Moov(first, timescale, clock, sizes, durations, syncSamples, compositionOffsets, chunks, dataStart);

        var payload = chunks.Sum(chunk => chunk.Length);
        var dataStart = fileType.Length + BuildMoov(0).Length + 16L;
        var mdatHeader = new byte[16];
        BinaryPrimitives.WriteUInt32BigEndian(mdatHeader, 1); // 64-bit size follows the type
        "mdat"u8.CopyTo(mdatHeader.AsSpan(4));
        BinaryPrimitives.WriteInt64BigEndian(mdatHeader.AsSpan(8), payload + 16);

        byte[] header = [.. fileType, .. BuildMoov(dataStart), .. mdatHeader];
        var parts = new List<SegmentedFileStream.Part> { new(0, header.Length, header, null, 0) };
        long position = header.Length;
        foreach (var chunk in chunks)
        {
            parts.Add(new SegmentedFileStream.Part(position, chunk.Length, null, chunk.Path, chunk.Offset));
            position += chunk.Length;
        }

        return parts;
    }

    private static long ToTicks(double seconds, uint timescale) => (long)Math.Round(seconds * timescale);

    // Moves the clock to the target by stretching (or, for rounding and stale indexes, trimming) the last frames.
    private static void HoldUntil(List<long> durations, ref long clock, long target)
    {
        for (var i = durations.Count - 1; i >= 0 && clock != target; i--)
        {
            var adjusted = Math.Max(1, durations[i] + target - clock);
            clock += adjusted - durations[i];
            durations[i] = adjusted;
        }
    }

    private static byte[] Moov(
        Mp4SampleTable first, uint timescale, long duration, List<uint> sizes, List<long> durations, List<uint> syncSamples,
        List<int> compositionOffsets, List<(string Path, long Offset, long Length, uint Samples)> chunks, long dataStart)
    {
        var movieTimescale = BinaryPrimitives.ReadUInt32BigEndian(first.Mvhd.AsSpan(first.Mvhd[8] == 1 ? 28 : 20));
        var movieDuration = duration * movieTimescale / timescale;

        var chunkOffsets = new List<byte[]>();
        var chunkSamples = new List<byte[]>();
        var sample = 0;
        foreach (var run in chunks)
        {
            for (var end = sample + (int)run.Samples; sample < end;)
            {
                var count = Math.Min(FramesPerChunk, end - sample);
                chunkOffsets.Add(UInt64((ulong)dataStart));
                chunkSamples.Add([.. UInt32((uint)chunkOffsets.Count), .. UInt32((uint)count), .. UInt32(1)]);
                for (var last = sample + count; sample < last; sample++)
                    dataStart += sizes[sample];
            }
        }

        var stbl = new List<byte[]>
        {
            first.Stsd,
            Table("stts", RunLengths(durations.Select(d => (uint)d))),
            Table("stsc", chunkSamples),
            Box("stsz", UInt32(0), UInt32(0), UInt32((uint)sizes.Count), Concat(sizes.Select(UInt32))),
            Table("co64", chunkOffsets)
        };
        if (syncSamples.Count < sizes.Count)
            stbl.Add(Table("stss", syncSamples.Select(UInt32).ToList()));
        if (compositionOffsets.Any(offset => offset != 0))
            stbl.Add(Box("ctts", UInt32(1 << 24), Counted(RunLengths(compositionOffsets.Select(o => unchecked((uint)o))))));

        return Box("moov",
            WithDuration(first.Mvhd, first.Mvhd[8] == 1 ? 32 : 24, movieDuration),
            Box("trak",
                WithDuration(first.Tkhd, first.Tkhd[8] == 1 ? 36 : 28, movieDuration),
                Box("mdia",
                    // version 1 = 64-bit times; language "und"
                    Box("mdhd", UInt32(1 << 24), UInt64(0), UInt64(0), UInt32(timescale), UInt64((ulong)duration), UInt32(0x55C40000)),
                    first.Hdlr,
                    Box("minf", first.Vmhd, first.Dinf, Box("stbl", stbl.ToArray())))));
    }

    private static byte[] WithDuration(byte[] box, int offset, long duration)
    {
        var copy = (byte[])box.Clone();
        if (copy[8] == 1)
            BinaryPrimitives.WriteInt64BigEndian(copy.AsSpan(offset), duration);
        else
            BinaryPrimitives.WriteUInt32BigEndian(copy.AsSpan(offset), (uint)Math.Min(duration, uint.MaxValue));
        return copy;
    }

    private static List<byte[]> RunLengths(IEnumerable<uint> values)
    {
        var entries = new List<byte[]>();
        uint current = 0, count = 0;
        foreach (var value in values)
        {
            if (count > 0 && value != current)
            {
                entries.Add([.. UInt32(count), .. UInt32(current)]);
                count = 0;
            }

            current = value;
            count++;
        }

        if (count > 0)
            entries.Add([.. UInt32(count), .. UInt32(current)]);
        return entries;
    }

    private static byte[] Table(string type, List<byte[]> entries) => Box(type, UInt32(0), Counted(entries));

    private static byte[] Counted(List<byte[]> entries) => [.. UInt32((uint)entries.Count), .. Concat(entries)];

    private static byte[] Box(string type, params byte[][] contents)
    {
        var body = Concat(contents);
        return [.. UInt32((uint)body.Length + 8), .. Encoding.ASCII.GetBytes(type), .. body];
    }

    private static byte[] Concat(IEnumerable<byte[]> blocks)
    {
        using var stream = new MemoryStream();
        foreach (var block in blocks)
            stream.Write(block);
        return stream.ToArray();
    }

    private static byte[] UInt32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] UInt64(ulong value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
        return bytes;
    }
}
