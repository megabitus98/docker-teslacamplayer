using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services.Interfaces;

public interface IClipIndexRepository
{
    /// <summary>The database was damaged, and a new, empty one is in use.</summary>
    event Action DatabaseReplaced;

    Task<IReadOnlyList<VideoFile>> LoadVideoFilesAsync();
    Task UpsertVideoFilesAsync(IEnumerable<VideoFile> videoFiles);
    Task RemoveByDirectoriesAsync(IEnumerable<string> directories);

    // Paginated queries for performance with large datasets
    Task<IReadOnlyList<EventFolderInfo>> GetDistinctEventFoldersPagedAsync(
        int skip,
        int take,
        ClipType[]? clipTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        EventKind[]? kinds = null);

    /// <summary>The event with this <see cref="EventFolderInfo.EventPath"/>, or null.</summary>
    Task<EventFolderInfo> FindEventAsync(string eventPath);

    Task<IReadOnlyList<VideoFile>> LoadVideoFilesAsync(EventFolderInfo indexedEvent);

    Task<int> GetTotalEventCountAsync(
        ClipType[]? clipTypes = null,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        EventKind[]? kinds = null);

    Task<IReadOnlyList<DateTime>> GetAvailableDatesAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null);

    Task<int> GetEventIndexByDateAsync(DateTime date, ClipType[]? clipTypes = null, EventKind[]? kinds = null);

    Task<EventLocationsResponse> GetEventLocationsAsync(ClipType[]? clipTypes = null, EventKind[]? kinds = null);

    /// <summary>Folders of the events whose reason and place (see event.json) are not stored yet.</summary>
    Task<IReadOnlyList<string>> GetDirectoriesWithoutReasonAsync();

    /// <summary>Stores the reasons with the places, 0/0 for an event without one.</summary>
    Task SaveReasonsAsync(IReadOnlyCollection<(string DirectoryPath, string Reason, (double Latitude, double Longitude) Location)> reasons);

    /// <summary>False until a full pass has finished, and during a refresh: after a restart its rest is missing.</summary>
    Task<bool> IsCompleteAsync();
    Task SetCompleteAsync(bool complete);

    Task<long?> GetMaxStartTicksAsync();
    Task<HashSet<string>> GetAllFilePathsAsync();
    Task RemoveByFilePathsAsync(IEnumerable<string> filePaths);
}

public class EventFolderInfo
{
    /// <summary>
    /// Identifies the event: its folder. A drive in RecentClips has none of its own and gets a made-up one below the
    /// folder of its files.
    /// </summary>
    public string EventPath { get; set; } = string.Empty;

    /// <summary>The folder its files are in.</summary>
    public string DirectoryPath { get; set; } = string.Empty;
    public long FirstTicks { get; set; }
    public long LastTicks { get; set; }
    public ClipType ClipType { get; set; }
    public long LatestTicks { get; set; }
}
