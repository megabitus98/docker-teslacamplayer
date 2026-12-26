using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Memory;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed class EventVideoService : IEventVideoService
{
    // Six cameras open the same event together; more parallel reads only make a hard disk seek more.
    private readonly SemaphoreSlim _tableReads = new(8);
    private readonly IMemoryCache _cache;

    public EventVideoService(IMemoryCache cache)
    {
        _cache = cache;
    }

    public EventTimeline BuildTimeline(Clip clip)
    {
        var segments = new List<EventTimelineSegment>();
        var signature = new StringBuilder();
        double position = 0;
        foreach (var segment in clip.Segments)
        {
            var cameras = CamerasOf(segment)
                .Where(c => c.File is { IsEncrypted: false } && c.File.Duration > TimeSpan.Zero)
                .ToList();
            if (cameras.Count == 0)
                continue;

            var offsets = CameraAlignment.StartOffsets(cameras.Select(c => c.File.Duration.TotalSeconds).ToList());
            var length = cameras.Select((c, i) => offsets[i] + c.File.Duration.TotalSeconds).Max();
            segments.Add(new EventTimelineSegment
            {
                ClipStart = (segment.StartDate - clip.StartDate).TotalSeconds,
                Start = position,
                Length = length,
                Cameras = cameras.Select((c, i) => (c.Name, Camera: new EventTimelineCamera
                {
                    Offset = offsets[i],
                    Url = c.File.Url
                })).ToDictionary(c => c.Name, c => c.Camera)
            });
            position += length;

            foreach (var (name, file) in cameras)
                signature.Append(name).Append('|').Append(file.FilePath).Append('|').Append(file.Duration.Ticks).Append('\n');
        }

        // The version makes the URL change with the files.
        var version = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature.ToString())))[..16];
        var path = Uri.EscapeDataString(clip.DirectoryPath ?? "");
        return new EventTimeline
        {
            Length = position,
            Segments = segments.ToArray(),
            Videos = segments.SelectMany(s => s.Cameras.Keys).Distinct()
                .ToDictionary(name => name, name => $"/Api/EventVideo?path={path}&camera={name}&v={version}")
        };
    }

    public async Task<EventVideo> GetVideoAsync(Clip clip, string camera, CancellationToken cancellationToken = default)
    {
        var timeline = BuildTimeline(clip);
        if (!timeline.Videos.TryGetValue(camera, out var key))
            return null;

        var cacheKey = $"event-video:{key}";
        while (true)
        {
            // Browsers send several range requests at once: share one build between them. It ends together with
            // the request that started it, so that events somebody only clicked past do not keep the disk busy.
            var build = _cache.GetOrCreate(cacheKey, entry =>
            {
                entry.Size = 1;
                entry.SlidingExpiration = TimeSpan.FromMinutes(20);
                return (Clip: clip, Video: new Lazy<Task<EventVideo>>(() => BuildVideoAsync(clip, timeline, camera, cancellationToken)));
            });

            try
            {
                var video = await build.Video.Value.WaitAsync(cancellationToken);
                if (video is { IsComplete: true } || video != null && build.Clip == clip)
                    return video;

                // Files could not be read. Try again, but not while the event is open (that is one Clip
                // object): the browser would get another layout than the header it has says.
                _cache.Remove(cacheKey);
                if (build.Clip == clip)
                    return null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                _cache.Remove(cacheKey); // the other request is gone, this one is not: start again
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _cache.Remove(cacheKey);
                throw;
            }
        }
    }

    private async Task<EventVideo> BuildVideoAsync(Clip clip, EventTimeline timeline, string camera, CancellationToken cancellationToken)
    {
        var files = clip.Segments
            .Select(segment => (ClipStart: (segment.StartDate - clip.StartDate).TotalSeconds,
                CamerasOf(segment).FirstOrDefault(c => c.Name == camera).File))
            .Where(s => s.File != null)
            .Join(timeline.Segments.Where(s => s.Cameras.ContainsKey(camera)), s => s.ClipStart, s => s.ClipStart,
                (source, segment) => (source.File.FilePath, Start: segment.Start + segment.Cameras[camera].Offset))
            .ToList();

        var tables = await Task.WhenAll(files.Select(file => ReadTableAsync(file.FilePath, cancellationToken)));
        var inputs = files
            .Zip(tables, (file, read) => (read.Table, file.Start))
            .Where(input => input.Table != null)
            .Select(input => new Mp4Concatenator.Input(input.Table, input.Start))
            .ToList();
        if (inputs.Count == 0)
            return null;

        // One sample description has to fit all files. It does within an event; a file that was replaced by
        // another codec or resolution is left out instead of breaking the whole camera.
        var usual = inputs.MaxBy(input => inputs.Count(other => HasSameFormat(other.Table, input.Table))).Table;
        inputs = inputs.Where(input => HasSameFormat(input.Table, usual)).ToList();

        var lastModified = files.Max(file => File.GetLastWriteTimeUtc(file.FilePath));
        var parts = Mp4Concatenator.Build(inputs, timeline.Length);
        var etag = Convert.ToHexString(SHA256.HashData(parts[0].Memory))[..16];
        return new EventVideo(parts, $"\"{etag}\"", new DateTimeOffset(lastModified, TimeSpan.Zero), tables.All(read => read.IsFinal));
    }

    // Final: reading the file again would give the same answer. A disk error or a file that is missing may pass.
    private async Task<(Mp4SampleTable Table, bool IsFinal)> ReadTableAsync(string path, CancellationToken cancellationToken)
    {
        await _tableReads.WaitAsync(cancellationToken);
        try
        {
            return (await Mp4SampleTable.ReadAsync(path, cancellationToken), true);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            Log.Warning(ex, "Leaving unreadable video {Path} out of the event stream.", path);
            return (null, ex is InvalidDataException);
        }
        finally
        {
            _tableReads.Release();
        }
    }

    // Codec type and frame size inside stsd; the rest of it (bit rate) differs from file to file.
    private static bool HasSameFormat(Mp4SampleTable a, Mp4SampleTable b)
        => a.Stsd.Length >= 52 && b.Stsd.Length >= 52 &&
           a.Stsd.AsSpan(20, 4).SequenceEqual(b.Stsd.AsSpan(20, 4)) &&
           a.Stsd.AsSpan(48, 4).SequenceEqual(b.Stsd.AsSpan(48, 4));

    private static IEnumerable<(string Name, VideoFile File)> CamerasOf(ClipVideoSegment segment) =>
    [
        ("front", segment.CameraFront),
        ("back", segment.CameraBack),
        ("left-repeater", segment.CameraLeftRepeater),
        ("right-repeater", segment.CameraRightRepeater),
        ("left-pillar", segment.CameraLeftBPillar),
        ("right-pillar", segment.CameraRightBPillar)
    ];
}
