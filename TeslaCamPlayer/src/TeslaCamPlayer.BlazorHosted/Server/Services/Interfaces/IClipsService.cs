using TeslaCamPlayer.BlazorHosted.Server.Services.Decryption;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface IClipsService
{
    void InvalidateCache();

    /// <summary>
    /// Removes a deleted event folder from the clip index and invalidates the in-memory cache.
    /// </summary>
    Task RemoveEventAsync(string eventDir);

    /// <summary>
    /// Returns the whole library. Expensive on a large one: use the paged list, or
    /// <see cref="GetClipByDirectoryAsync"/> for a single event.
    /// </summary>
    Task<Clip[]> GetClipsAsync(bool refreshCache = false);

    /// <summary>Starts indexing new and removed files in the background.</summary>
    Task StartRefreshAsync();

    /// <summary>
    /// For the start: refreshes when the index is empty or its last full pass was interrupted, and reads the event
    /// reasons and places that are missing.
    /// </summary>
    Task CompleteIndexAsync();

    /// <summary>
    /// Returns the event stored in the given folder, or null when the index has no event there.
    /// </summary>
    Task<Clip> GetClipByDirectoryAsync(string directoryPath);

    Task<ClipPagedResponse> GetClipsPagedAsync(
        int skip,
        int take,
        ClipType[]? clipTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        EventKind[]? kinds = null);

    Task<DateTime[]> GetAvailableDatesAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null);

    Task<int> GetClipIndexByDateAsync(DateTime date, ClipType[]? clipTypes = null, EventKind[]? kinds = null);

    /// <summary>The places of all events, for the map.</summary>
    Task<EventLocationsResponse> GetEventLocationsAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null);

    /// <summary>
    /// Decrypts an encrypted event's clips on demand and returns the rebuilt clip with decrypted
    /// video URLs and real durations, or null when nothing playable resulted. Files that are missing in
    /// the clip because they could not be decrypted are added to <paramref name="errors"/>.
    /// </summary>
    Task<Clip> PrepareEncryptedEventAsync(string eventDir, CancellationToken cancellationToken = default, ICollection<FekError>? errors = null);
}
