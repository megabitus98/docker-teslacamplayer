namespace TeslaCamPlayer.BlazorHosted.Shared.Models;

public sealed class MinimapRouteResponse
{
    /// <summary>
    /// Unsimplified 250 ms route samples used for both drawing and time interpolation.
    /// </summary>
    public List<MinimapRoutePoint> Points { get; init; } = new();

    public string FallbackLocation { get; init; } = "";
}

public sealed class MinimapRoutePoint
{
    public double Seconds { get; init; }
    public double Latitude { get; init; }
    public double Longitude { get; init; }
    public double Heading { get; init; }
    public bool BreakBefore { get; init; }
}
