using Newtonsoft.Json;

namespace TeslaCamPlayer.BlazorHosted.Shared.Models;

public class ClipVideoSegment
{
    public DateTime StartDate { get; init; }
    public DateTime EndDate { get; init; }
    public VideoFile CameraFront { get; init; }
    public VideoFile CameraLeftRepeater { get; init; }
    public VideoFile CameraRightRepeater { get; init; }
    public VideoFile CameraLeftBPillar { get; init; }
    public VideoFile CameraRightBPillar { get; init; }
    public VideoFile CameraBack { get; init; }

    // Only repeats the camera properties above; both ends compute it, so it stays out of the JSON.
    [JsonIgnore]
    public VideoFile[] VideoFiles => [CameraFront, CameraLeftRepeater, CameraRightRepeater, CameraLeftBPillar, CameraRightBPillar, CameraBack];

    public int CameraAnglesCount() => VideoFiles.Count(f => f != null);

}
