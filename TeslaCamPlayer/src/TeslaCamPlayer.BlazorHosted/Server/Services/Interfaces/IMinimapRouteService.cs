using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface IMinimapRouteService
{
    Task<MinimapRouteResponse> BuildRouteAsync(
        Clip clip,
        CancellationToken cancellationToken = default);

    /// <summary>Forgets the stored route of a deleted event.</summary>
    void RemoveRoute(string clipDirectoryPath);
}
