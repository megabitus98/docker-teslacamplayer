using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface IHudRendererService
{
    /// <summary>
    /// Starts rendering the HUD frames for FFmpeg and returns once the renderer knows what it will draw
    /// </summary>
    /// <param name="frames">Frame-aligned SEI telemetry and minimap route clock</param>
    /// <param name="request">Renderer output, dimensions, and independently controlled overlay options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The running renderer, or null when there is nothing to draw. Dispose it to stop it.</returns>
    Task<HudFrameStream> StartAsync(
        List<HudTelemetryFrame> frames,
        HudRenderRequest request,
        CancellationToken cancellationToken);
}
