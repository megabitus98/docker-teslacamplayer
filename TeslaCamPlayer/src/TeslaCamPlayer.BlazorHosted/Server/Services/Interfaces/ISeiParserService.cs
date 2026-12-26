using TeslaCamPlayer.BlazorHosted.Server.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface ISeiParserService
{
    /// <summary>
    /// Telemetry per video frame and the frame timeline, from one pass over the file. It throws when the file
    /// cannot be read, so that callers do not store "no telemetry" for a disk error.
    /// </summary>
    Task<SeiTelemetry> ReadTelemetryAsync(string videoFilePath, CancellationToken cancellationToken = default);
}
