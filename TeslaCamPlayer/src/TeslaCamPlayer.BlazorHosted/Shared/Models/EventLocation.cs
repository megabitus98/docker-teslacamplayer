namespace TeslaCamPlayer.BlazorHosted.Shared.Models;

/// <summary>Where an event happened, for the map.</summary>
public class EventLocation
{
    /// <summary>The folder of the event, as in <see cref="Clip.DirectoryPath"/>.</summary>
    public string Path { get; set; }
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public DateTime Date { get; set; }
    public EventKind Kind { get; set; }
}
