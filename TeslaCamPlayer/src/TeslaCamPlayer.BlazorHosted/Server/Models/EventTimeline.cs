namespace TeslaCamPlayer.BlazorHosted.Server.Models;

/// <summary>
/// How one event plays as a single continuous stream per camera. All times are seconds.
/// Every camera's stream has the same length and the same moment at the same position.
/// </summary>
public sealed class EventTimeline
{
    public double Length { get; init; }
    public EventTimelineSegment[] Segments { get; init; }

    /// <summary>Stream URL per camera (keys as in the viewer's <c>data-camera</c>).</summary>
    public Dictionary<string, string> Videos { get; init; }
}

public sealed class EventTimelineSegment
{
    /// <summary>Start on the event's wall-clock timeline, counted from the clip's start date.</summary>
    public double ClipStart { get; init; }

    /// <summary>Start inside the continuous stream; recording gaps between files are skipped.</summary>
    public double Start { get; init; }

    public double Length { get; init; }

    /// <summary>Only the cameras that recorded this segment.</summary>
    public Dictionary<string, EventTimelineCamera> Cameras { get; init; }
}

public sealed class EventTimelineCamera
{
    /// <summary>Seconds after the segment's start at which this camera's first frame was recorded.</summary>
    public double Offset { get; init; }

    public string Url { get; init; }
}
