using System;
using System.Threading;
using System.Threading.Tasks;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.Tests;

internal sealed class FakeSettingsProvider : ISettingsProvider
{
    public FakeSettingsProvider(Settings settings = null) => Settings = settings ?? new Settings();

    public Settings Settings { get; }

    public AppSettingsResponse GetAppSettings() => throw new NotSupportedException();

    public SaveAppSettingsResponse SaveAppSettings(SaveAppSettingsRequest request) => throw new NotSupportedException();

    public void SetPersistedValue(string key, string value) => throw new NotSupportedException();

    public void CheckThatItCanBeSaved() => throw new NotSupportedException();
}

internal sealed class NoDecryption : IClipDecryptionService
{
    public bool IsCachePath(string fullPath) => false;

    public string GetCachePathFor(string sourcePath) => throw new NotSupportedException();

    public void RemoveCachedEvent(string eventDir) => throw new NotSupportedException();

    public Task<DecryptEventResult> EnsureEventDecryptedAsync(string eventDir, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();
}
