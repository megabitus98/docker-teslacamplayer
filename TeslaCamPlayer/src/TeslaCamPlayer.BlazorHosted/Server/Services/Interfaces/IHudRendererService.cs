using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface IHudRendererService
{
    /// <summary>
    /// Renders HUD frames to a directory as PNG files for FFmpeg consumption
    /// </summary>
    /// <param name="frames">Frame-aligned SEI telemetry and minimap route clock</param>
    /// <param name="request">Renderer output, dimensions, and independently controlled overlay options</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Path to the output directory</returns>
    Task<string> RenderHudFramesToDirectoryAsync(
        List<HudTelemetryFrame> frames,
        HudRenderRequest request,
        CancellationToken cancellationToken);
}
