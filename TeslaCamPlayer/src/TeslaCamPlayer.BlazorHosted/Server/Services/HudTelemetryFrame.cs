namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed record HudTelemetryFrame(
    SeiMetadata Telemetry,
    double? RouteSeconds = null,
    bool RouteDiscontinuity = false);
