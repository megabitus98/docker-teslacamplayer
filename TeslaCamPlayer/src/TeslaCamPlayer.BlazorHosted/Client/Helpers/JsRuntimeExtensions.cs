using Microsoft.JSInterop;

namespace TeslaCamPlayer.BlazorHosted.Client.Helpers;

public static class JsRuntimeExtensions
{
    /// <summary>Asks a CSS media query right away, so that the page is drawn correctly the first time.</summary>
    public static bool MatchesMedia(this IJSRuntime runtime, string query)
        => runtime is IJSInProcessRuntime browser && browser.Invoke<bool>("matchesMedia", query);
}
