using System;
using System.Collections.Generic;
using System.Linq;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>
/// One piece of a camera's output timeline. A null <see cref="Path"/> is a black filler covering
/// output time the camera has no footage for.
/// </summary>
/// <param name="Start">Where to start reading, in seconds of the file.</param>
/// <param name="Duration">Output time this piece covers, <paramref name="HoldSeconds"/> included.</param>
/// <param name="HoldSeconds">How long the first frame is held, for a camera that starts later than the piece.</param>
public sealed record ExportChunk(
    string Path,
    double Start,
    double Duration,
    int IntervalIndex,
    double? EventStartSeconds,
    double HoldSeconds = 0)
{
    public bool IsFiller => Path == null;
}

/// <summary>
/// Cuts the selected intervals into chunks per camera, in output order (interval, then segment). Every camera
/// gets the same chunk boundaries, so the concatenated tiles stay the same length as the output.
/// The cameras of a segment are lined up like in the player (<see cref="CameraAlignment"/>), so an export shows
/// what was on screen when the interval was selected.
/// </summary>
public static class ExportChunkPlanner
{
    // The last frame is held up to here. A file that stops earlier is damaged and goes black.
    private const double MaxHoldSeconds = 2;

    // Less footage than this can come out of ffmpeg as zero frames, and an empty input shortens the tile.
    private const double MinFootageSeconds = 0.1;

    public static List<ExportChunk> Build(
        Clip clip,
        IReadOnlyList<ExportInterval> intervals,
        Cameras camera)
    {
        var chunks = new List<ExportChunk>();
        for (var intervalIndex = 0; intervalIndex < intervals.Count; intervalIndex++)
        {
            var interval = intervals[intervalIndex];
            var cursor = interval.StartTimeUtc;

            for (var i = 0; i < clip.Segments.Length; i++)
            {
                var segment = clip.Segments[i];
                var segmentEnd = SegmentEnd(segment, i + 1 < clip.Segments.Length ? clip.Segments[i + 1] : null);
                var start = segment.StartDate > interval.StartTimeUtc ? segment.StartDate : interval.StartTimeUtc;
                var end = segmentEnd < interval.EndTimeUtc ? segmentEnd : interval.EndTimeUtc;
                if (end <= start)
                    continue;

                AddFiller(chunks, (start - cursor).TotalSeconds, intervalIndex);
                AddFootage(
                    chunks,
                    segment,
                    CameraFile(segment, camera),
                    (start - segment.StartDate).TotalSeconds,
                    (end - segment.StartDate).TotalSeconds,
                    intervalIndex,
                    (segment.StartDate - clip.StartDate).TotalSeconds);
                cursor = end;
            }

            AddFiller(chunks, (interval.EndTimeUtc - cursor).TotalSeconds, intervalIndex);
        }

        return chunks;
    }

    /// <summary>
    /// The filters that turn one chunk into exactly <paramref name="frames"/> frames of a grid cell.
    /// </summary>
    /// <param name="input">Label of the chunk's input, not used for a filler.</param>
    /// <param name="labelDraw">Filters that draw the camera label, starting with a comma, or empty.</param>
    public static string CellFilter(ExportChunk chunk, int frames, string input, int width, int height, string labelDraw)
    {
        // The concat inputs have to agree on size, SAR, rate and pixel format.
        const string format = ",setsar=1,format=yuv420p";
        if (chunk.IsFiller)
        {
            // Filler is already cell-sized; the label lands at the cell corner instead.
            return FormattableString.Invariant($"color=c=black:size={width}x{height}:rate=30{labelDraw}{format},trim=end_frame={frames}");
        }

        // A file can end before its chunk does, and a late camera holds its first frame. tpad would go on for ever:
        // trim counts frames, because trim=duration does not cut at all when it rounds to zero frames.
        // Some files do not begin with a key frame, so their first picture comes up to 1.5 s late. start_time fills that
        // up; without it the camera would run ahead of the others for the whole minute.
        var hold = chunk.HoldSeconds > 0
            ? FormattableString.Invariant($"start_mode=clone:start_duration={chunk.HoldSeconds:0.######}:")
            : "";
        return FormattableString.Invariant(
            $"{input}scale={width}:{height}:force_original_aspect_ratio=decrease{labelDraw},pad={width}:{height}:(ow-iw)/2:(oh-ih)/2{format},fps=30:start_time=0,tpad={hold}stop_mode=clone:stop=-1,trim=end_frame={frames},setpts=PTS-STARTPTS");
    }

    /// <summary>
    /// The filters that join the chunks of one camera. Every chunk has its exact number of frames, so the frame number is
    /// the time. The time stamps of concat are rounded to microseconds: cameras with different chunks can be one apart, and
    /// xstack puts out the whole grid once for every time stamp it finds, which plays the rest of the export in slow motion.
    /// </summary>
    public static string JoinFilter(IReadOnlyCollection<string> chunkLabels)
        => string.Concat(chunkLabels) + (chunkLabels.Count > 1 ? $"concat=n={chunkLabels.Count}:v=1:a=0," : "") + "settb=1/30,setpts=N";

    /// <param name="from">Start of the piece, in seconds since the segment started.</param>
    /// <param name="to">End of the piece, in seconds since the segment started.</param>
    private static void AddFootage(
        List<ExportChunk> chunks,
        ClipVideoSegment segment,
        VideoFile file,
        double from,
        double to,
        int intervalIndex,
        double eventStartSeconds)
    {
        if (file == null)
        {
            AddFiller(chunks, to - from, intervalIndex);
            return;
        }

        var lateBy = StartsLateBySeconds(segment, file);
        // Files without a known length are read as far as they go.
        var fileEnd = file.Duration > TimeSpan.Zero ? lateBy + file.Duration.TotalSeconds : double.PositiveInfinity;
        var footageEnd = to - fileEnd > MaxHoldSeconds ? fileEnd : to;
        if (footageEnd < to && footageEnd - from < MinFootageSeconds)
        {
            AddFiller(chunks, to - from, intervalIndex);
            return;
        }

        chunks.Add(new ExportChunk(
            file.FilePath,
            // An interval can start where only the last picture is left to be held.
            Math.Max(0, Math.Min(from, fileEnd - MinFootageSeconds) - lateBy),
            footageEnd - from,
            intervalIndex,
            eventStartSeconds,
            Math.Clamp(lateBy - from, 0, footageEnd - from)));
        AddFiller(chunks, to - footageEnd, intervalIndex);
    }

    private static double StartsLateBySeconds(ClipVideoSegment segment, VideoFile file)
        => FileOffsets(segment).FirstOrDefault(f => f.File == file).Offset;

    // Files without a known length are missing here: they start with the segment.
    private static List<(VideoFile File, double Offset)> FileOffsets(ClipVideoSegment segment)
    {
        var files = segment.VideoFiles.Where(f => f?.Duration > TimeSpan.Zero).ToList();
        return files.Zip(CameraAlignment.StartOffsets(files.Select(f => f.Duration.TotalSeconds).ToList())).ToList();
    }

    // Tesla leaves up to a second between two minutes. The player skips it; here the last picture stays, like it
    // does for a camera that stops early.
    private static DateTime SegmentEnd(ClipVideoSegment segment, ClipVideoSegment next)
        => next?.StartDate > segment.EndDate && (next.StartDate - segment.EndDate).TotalSeconds < MaxHoldSeconds
            ? next.StartDate
            : segment.EndDate;

    private static void AddFiller(List<ExportChunk> chunks, double seconds, int intervalIndex)
    {
        if (seconds > 0)
            chunks.Add(new ExportChunk(null, 0, seconds, intervalIndex, null));
    }

    private static VideoFile CameraFile(ClipVideoSegment segment, Cameras camera)
        => camera switch
        {
            Cameras.Front => segment.CameraFront,
            Cameras.Back => segment.CameraBack,
            Cameras.LeftRepeater => segment.CameraLeftRepeater,
            Cameras.RightRepeater => segment.CameraRightRepeater,
            Cameras.LeftBPillar => segment.CameraLeftBPillar,
            Cameras.RightBPillar => segment.CameraRightBPillar,
            _ => null
        };
}
