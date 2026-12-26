using System;
using System.Collections.Generic;
using MudBlazor;
using TeslaCamPlayer.BlazorHosted.Client.Helpers;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Pages;

public partial class Index
{
    private bool _isDecrypting;

    // Set when an encrypted event cannot be opened, before the user is told. Then the page does not try another one
    // by itself: it would ask the same question again with every reload of the list.
    private bool _unlockDeclined;

    // Their rows still say "encrypted", which is what the files in the library are
    private readonly HashSet<string> _unlockedEvents = new();

    private async Task<Clip> PrepareEncryptedClipAsync(Clip clip)
    {
        if (string.IsNullOrWhiteSpace(clip.DirectoryPath))
            return null;

        var activation = _activation;
        PrepareEventResponse result = null;
        _isDecrypting = true;
        await InvokeAsync(StateHasChanged);
        try
        {
            using var response = await HttpClient.PostAsync(
                $"Api/PrepareEvent?path={Uri.EscapeDataString(clip.DirectoryPath)}", null);
            result = await response.ReadFromNewtonsoftJsonAsync<PrepareEventResponse>();
        }
        catch
        {
            // Reported below
        }

        if (result is { Success: true, Clip: not null })
        {
            _unlockedEvents.Add(clip.DirectoryPath);
            ReplaceLoadedClip(result.Clip);
        }

        if (activation != _activation)
            return null; // another event was opened meanwhile: nothing to ask or to report

        _isDecrypting = false;
        await InvokeAsync(StateHasChanged);

        if (result is { Success: true, Clip: not null })
        {
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                Snackbar.Add(result.ErrorMessage, Severity.Warning);

            return result.Clip;
        }

        _unlockDeclined = true;

        // Only the server knows whether it needs a key: what it has decrypted before plays without an account.
        if (result?.ErrorCode is "NotConnected" or "RefreshFailed")
        {
            var openSettings = await DialogService.ShowMessageBox(
                "Encrypted clips",
                result.ErrorCode == "NotConnected" || string.IsNullOrWhiteSpace(result.ErrorMessage)
                    ? "These clips are encrypted. Connect your Tesla account in Settings to unlock them."
                    : result.ErrorMessage,
                yesText: "Open Settings", cancelText: "Not now");

            if (openSettings == true)
                await OpenSettingsDialog();
        }
        else
        {
            await DialogService.ShowMessageBox("Decryption failed", result?.ErrorMessage ?? "Something went wrong while decrypting this event.");
        }

        return null;
    }

    // Swap the freshly decrypted clip into the loaded list, so that Previous and Next open it right away.
    private void ReplaceLoadedClip(Clip decrypted)
    {
        if (decrypted?.DirectoryPath == null)
            return;

        foreach (var key in _loadedClips.Keys.ToList())
        {
            if (string.Equals(_loadedClips[key].DirectoryPath, decrypted.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                _loadedClips[key] = decrypted;
        }
    }
}
