using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;

public interface ITeslaAuthService
{
    /// <summary>True when a refresh token is configured.</summary>
    bool IsConfigured { get; }

    /// <summary>
    /// Returns a valid dashcam access token, refreshing when near expiry (single-flight).
    /// Throws <see cref="TeslaNotConnectedException"/> when no token is configured and
    /// <see cref="TeslaRefreshFailedException"/> when the user has to log in again. Any other exception is a
    /// problem that may pass, such as an outage or a full disk, with a message for the user.
    /// </summary>
    Task<string> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default);

    /// <summary>Attempts to obtain a token and reports the resulting connection state (never throws).</summary>
    Task<TeslaConnectionStatus> ProbeAsync(CancellationToken cancellationToken = default);
}
