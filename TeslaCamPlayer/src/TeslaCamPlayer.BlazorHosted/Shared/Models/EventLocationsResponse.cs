namespace TeslaCamPlayer.BlazorHosted.Shared.Models;

public class EventLocationsResponse
{
    /// <summary>Newest first.</summary>
    public EventLocation[] Items { get; set; } = Array.Empty<EventLocation>();

    /// <summary>Events that pass the filter but are not in <see cref="Items"/>: drives, encrypted events, no GPS, or not read yet.</summary>
    public int WithoutLocation { get; set; }

    /// <summary>Locations are being read from the disk right now, as after an upgrade: ask again later for the rest.</summary>
    public bool IsReading { get; set; }
}
