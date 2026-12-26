namespace TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;

public enum DecryptStatus
{
    /// <summary>Every cloud-keyed clip in the event is decrypted and cached.</summary>
    Success,

    /// <summary>The folder held no encrypted clips.</summary>
    NothingToDecrypt,

    /// <summary>At least one clip failed (e.g. ownership error, or no account key).</summary>
    PartialErrors
}

/// <summary>Result of decrypting one event folder: source clip path → decrypted cache path.</summary>
public sealed record DecryptEventResult(
    DecryptStatus Status,
    IReadOnlyDictionary<string, string> DecryptedBySource,
    IReadOnlyList<FekError> Errors);

public interface IClipDecryptionService
{
    /// <summary>
    /// Ensures every encrypted, cloud-decryptable clip in <paramref name="eventDir"/> is decrypted
    /// into the cache (mirroring the source tree), reusing already-cached copies. Concurrent calls
    /// for the same folder are coalesced. Throws <see cref="TeslaNotConnectedException"/> /
    /// <see cref="TeslaRefreshFailedException"/> when auth is unavailable.
    /// </summary>
    Task<DecryptEventResult> EnsureEventDecryptedAsync(string eventDir, CancellationToken cancellationToken = default);

    /// <summary>Maps a source clip path to its decrypted cache path (whether or not it exists yet).</summary>
    string GetCachePathFor(string sourcePath);

    /// <summary>Deletes the decrypted copies of an event, for when the event itself was deleted.</summary>
    void RemoveCachedEvent(string eventDir);

    /// <summary>True when the path is inside the decrypted cache directory (used to allow serving it).</summary>
    bool IsCachePath(string fullPath);
}
