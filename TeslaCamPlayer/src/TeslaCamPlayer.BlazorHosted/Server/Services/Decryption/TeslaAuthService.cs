using System.Net;
using System.Text.Json;
using Serilog;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;

/// <summary>
/// Holds the live Tesla dashcam credential and refreshes it. The user provides a refresh token
/// once (minted with scope=offline_access on client_id=dashcam); this exchanges it for 8h access
/// tokens as needed. Refresh tokens are single-use and rotate on every exchange, so each refresh
/// persists the new token back through <see cref="ISettingsProvider"/>. Losing one means that the user
/// has to log in with the script again: a started refresh is never cancelled, and none is started when
/// its result could not be saved.
/// </summary>
public sealed class TeslaAuthService : ITeslaAuthService, IDisposable
{
    private const string TokenEndpoint = "https://auth.tesla.com/oauth2/v3/token";
    private const string ClientId = "dashcam";
    private const string Scope = "openid profile email offline_access";
    private const string DashcamAudience = "https://dashcam.tesla.com/";
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(120);

    private readonly ISettingsProvider _settingsProvider;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    private string _currentRefreshToken = "";
    private string _configuredRefreshToken = ""; // the setting as seen last; not the current one while that could not be saved
    private string _accessToken;
    private string _seededAccessToken = "";
    private DateTimeOffset _expiresAt;
    private bool _audienceOk;
    private bool _hasXEnc;

    public TeslaAuthService(ISettingsProvider settingsProvider, IHttpClientFactory httpClientFactory)
    {
        _settingsProvider = settingsProvider;
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>At shutdown: the last chance for a refresh token that there was no room for when it was new.</summary>
    public void Dispose()
    {
        if (_configuredRefreshToken != _currentRefreshToken)
            SaveRefreshToken();
    }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(_settingsProvider.Settings.TeslaRefreshToken)
        || !string.IsNullOrWhiteSpace(_settingsProvider.Settings.TeslaAccessToken);

    // Optional quick-start path: a pre-obtained access token (env TESLA_ACCESS_TOKEN or the Settings UI,
    // both surface through the settings provider). Used until it expires; with no refresh token it
    // simply expires.
    private void SeedAccessToken(string token)
    {
        if (_accessToken == _seededAccessToken)
            _accessToken = null; // replaced or removed

        _seededAccessToken = token;
        if (token.Length == 0)
            return;

        _accessToken = token;
        _expiresAt = ReadExpiryFromJwt(token) ?? DateTimeOffset.UtcNow.AddHours(8);
        InspectClaims(token);
    }

    public async Task<string> GetAccessTokenAsync(bool forceRefresh = false, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            // Read behind the gate: the refresh this call has waited for replaced the token.
            var settings = _settingsProvider.Settings;
            var configured = settings.TeslaRefreshToken?.Trim() ?? "";
            var seededAccess = settings.TeslaAccessToken?.Trim() ?? "";

            // A newly pasted access token (Settings UI) supersedes whatever we're holding.
            if (seededAccess != _seededAccessToken)
                SeedAccessToken(seededAccess);

            if (configured != _configuredRefreshToken)
            {
                // The user pasted a different refresh token or removed it — start over.
                _configuredRefreshToken = _currentRefreshToken = configured;
                _accessToken = null;
                SeedAccessToken(seededAccess);
            }
            else if (configured != _currentRefreshToken)
            {
                SaveRefreshToken(); // there was no room for it when it was new
            }

            if (configured.Length == 0 && seededAccess.Length == 0)
                throw new TeslaNotConnectedException("No Tesla refresh token is configured.");

            var stillValid = !string.IsNullOrEmpty(_accessToken)
                && DateTimeOffset.UtcNow < _expiresAt - RefreshMargin;
            if (stillValid && !forceRefresh)
                return _accessToken;

            if (string.IsNullOrEmpty(_currentRefreshToken))
            {
                // No refresh token: rely on the seeded access token while it lasts.
                if (!string.IsNullOrEmpty(_accessToken) && DateTimeOffset.UtcNow < _expiresAt)
                    return _accessToken;
                throw new TeslaRefreshFailedException("Tesla access token expired and no refresh token is configured. Reconnect your account.");
            }

            try
            {
                await RefreshLockedAsync();
            }
            catch (TeslaRefreshFailedException) when (_currentRefreshToken == configured && settings.ReplacedTeslaRefreshToken != null)
            {
                // The new token in the environment is no good. The one it replaced may still be.
                _currentRefreshToken = settings.ReplacedTeslaRefreshToken;
                try
                {
                    await RefreshLockedAsync();
                }
                finally
                {
                    if (_currentRefreshToken == settings.ReplacedTeslaRefreshToken)
                        _currentRefreshToken = configured;
                }
            }

            return _accessToken;
        }
        finally
        {
            _gate.Release();
        }
    }

    private static DateTimeOffset? ReadExpiryFromJwt(string jwt)
    {
        try
        {
            var parts = jwt.Split('.');
            if (parts.Length < 2)
                return null;

            using var doc = JsonDocument.Parse(Base64UrlDecode(parts[1]));
            if (doc.RootElement.TryGetProperty("exp", out var exp) && exp.TryGetInt64(out var seconds))
                return DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch
        {
            // ignore — fall back to a default lifetime
        }

        return null;
    }

    public async Task<TeslaConnectionStatus> ProbeAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
            return new TeslaConnectionStatus { HasToken = false, Connected = false };

        string error = null;
        try
        {
            await GetAccessTokenAsync(cancellationToken: cancellationToken);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        return new TeslaConnectionStatus
        {
            HasToken = true,
            Connected = error == null,
            AudienceOk = _audienceOk,
            HasXEnc = _hasXEnc,
            LastError = error
        };
    }

    // Takes no cancellation token: Tesla has replaced the refresh token as soon as it gets the request, and the
    // answer is the only copy of the new one, whether or not the caller is still there.
    private async Task RefreshLockedAsync()
    {
        try
        {
            _settingsProvider.CheckThatItCanBeSaved();
        }
        catch (Exception ex)
        {
            throw new IOException($"The Tesla session was not renewed, because the new token cannot be saved: {ex.Message}", ex);
        }

        var client = _httpClientFactory.CreateClient("tesla");
        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["client_id"] = ClientId,
                ["refresh_token"] = _currentRefreshToken,
                ["scope"] = Scope
            })
        };

        HttpStatusCode status;
        string body;
        try
        {
            using var response = await client.SendAsync(request);
            status = response.StatusCode;
            body = await response.Content.ReadAsStringAsync();
        }
        catch (Exception ex)
        {
            throw new HttpRequestException($"Tesla's login server cannot be reached ({ex.Message}). Try again later.", ex);
        }

        if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized)
        {
            _accessToken = null;
            Log.Warning("Tesla token refresh failed with status {Status}.", (int)status);
            throw new TeslaRefreshFailedException($"Tesla rejected the refresh token ({(int)status}). Reconnect your account.");
        }

        if ((int)status is < 200 or > 299)
            throw new HttpRequestException($"Tesla's login server answered {(int)status}. Try again later.");

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            // First of all, so that nothing below can lose it.
            if (root.TryGetProperty("refresh_token", out var rt) && rt.GetString() is { Length: > 0 } rotated
                && !string.Equals(rotated, _currentRefreshToken, StringComparison.Ordinal))
            {
                _currentRefreshToken = rotated;
                SaveRefreshToken();
            }

            var accessToken = root.GetProperty("access_token").GetString() ?? throw new KeyNotFoundException();
            var expiresIn = root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 28800;
            _accessToken = accessToken;
            _expiresAt = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            throw new HttpRequestException("Tesla's login server gave an unreadable answer. Try again later.", ex);
        }

        InspectClaims(_accessToken);
    }

    private void SaveRefreshToken()
    {
        try
        {
            // Not over a token that the user has saved in the meantime, or after he removed it.
            if ((_settingsProvider.Settings.TeslaRefreshToken?.Trim() ?? "") != _configuredRefreshToken)
                return;

            // Persist the rotated (single-use) token so a restart keeps working.
            _settingsProvider.SetPersistedValue(nameof(Settings.TeslaRefreshToken), _currentRefreshToken);
            _configuredRefreshToken = _currentRefreshToken;
        }
        catch (Exception ex)
        {
            // Not fatal: the in-memory token still works, and the next call tries to save it again.
            Log.Warning(ex, "Failed to persist rotated Tesla refresh token; keeping it in memory only.");
        }
    }

    private void InspectClaims(string accessToken)
    {
        _audienceOk = false;
        _hasXEnc = false;
        try
        {
            var parts = accessToken.Split('.');
            if (parts.Length < 2)
                return;

            var payload = Base64UrlDecode(parts[1]);
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;

            if (root.TryGetProperty("aud", out var aud))
            {
                _audienceOk = aud.ValueKind == JsonValueKind.Array
                    ? aud.EnumerateArray().Any(a => a.GetString() == DashcamAudience)
                    : aud.GetString() == DashcamAudience;
            }

            _hasXEnc = root.TryGetProperty("x-enc", out _);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Could not inspect Tesla access token claims.");
        }
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
    }
}
