using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface IEventVideoService
{
    EventTimeline BuildTimeline(Clip clip);

    /// <summary>The whole event of one camera as a single MP4, or null when that camera has nothing playable.</summary>
    Task<EventVideo> GetVideoAsync(Clip clip, string camera, CancellationToken cancellationToken = default);
}

/// <param name="IsComplete">False when a file could not be read this time. Opening the event again tries again.</param>
public sealed record EventVideo(
    IReadOnlyList<SegmentedFileStream.Part> Parts, string ETag, DateTimeOffset LastModified, bool IsComplete);
