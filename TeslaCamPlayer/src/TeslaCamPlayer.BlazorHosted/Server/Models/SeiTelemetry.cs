namespace TeslaCamPlayer.BlazorHosted.Server.Models;

/// <param name="Frames">
/// Entry i belongs to video frame i and is null when that frame has no telemetry (parked). Empty when the whole
/// file has none.
/// </param>
/// <param name="Timeline">Start time of every frame, or null without telemetry.</param>
public sealed record SeiTelemetry(List<SeiMetadata> Frames, Mp4FrameTimeline Timeline);
