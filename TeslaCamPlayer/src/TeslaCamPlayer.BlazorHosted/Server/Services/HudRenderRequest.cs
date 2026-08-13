namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed class HudRenderRequest
{
    public string SeiJsonPath { get; set; }
    public string OutputDirectory { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public double FrameRate { get; init; }
    public bool UseMph { get; init; }
    public bool RenderSeiHud { get; init; } = true;
    public bool RenderLocationOverlay { get; init; }
    public bool AllowLocationFallback { get; init; }
    public bool RenderMinimap { get; init; }
    public bool ShowMinimapCoordinates { get; init; }
    public string LocationStreetCity { get; init; }
    public double? FallbackLatitude { get; init; }
    public double? FallbackLongitude { get; init; }
    public string RouteJsonPath { get; init; }
}
