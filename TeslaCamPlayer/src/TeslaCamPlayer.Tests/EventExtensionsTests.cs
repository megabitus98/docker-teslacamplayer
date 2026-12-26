using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class EventExtensionsTests
{
    [Theory]
    [InlineData(Cameras.Front, Cameras.Front)]
    [InlineData(Cameras.Fisheye, Cameras.Front)]
    [InlineData(Cameras.Narrow, Cameras.Front)]
    [InlineData(Cameras.Back, Cameras.Back)]
    [InlineData(Cameras.LeftRepeater, Cameras.LeftRepeater)]
    [InlineData(Cameras.RightRepeater, Cameras.RightRepeater)]
    [InlineData(Cameras.LeftBPillar, Cameras.LeftBPillar)]
    [InlineData(Cameras.RightBPillar, Cameras.RightBPillar)]
    public void TriggerTileCamera_MapsToTileCamera(Cameras camera, Cameras expected)
    {
        var e = new Event { Camera = camera };
        Assert.Equal(expected, e.TriggerTileCamera());
    }

    [Theory]
    [InlineData(Cameras.Cabin)]
    [InlineData(Cameras.Unknown)]
    public void TriggerTileCamera_UnmappableCameras_ReturnNull(Cameras camera)
    {
        var e = new Event { Camera = camera };
        Assert.Null(e.TriggerTileCamera());
    }

    [Theory]
    [InlineData(ClipType.Saved, "user_interaction_honk", EventKind.DashcamHonk)]
    [InlineData(ClipType.Saved, "user_interaction_dashcam_panel_save", EventKind.DashcamSaved)]
    [InlineData(ClipType.Saved, "user_interaction_dashcam_icon_tapped", EventKind.DashcamSaved)]
    [InlineData(ClipType.Saved, "user_interaction_dashcam_launcher_action_tapped", EventKind.DashcamSaved)]
    [InlineData(ClipType.Saved, "user_interaction_voice", EventKind.DashcamSaved)]
    [InlineData(ClipType.Saved, "vehicle_auto_emergency_braking", EventKind.DashcamOther)]
    [InlineData(ClipType.Saved, null, EventKind.DashcamOther)]
    [InlineData(ClipType.Sentry, "sentry_aware_object_detection", EventKind.SentryObjectDetection)]
    [InlineData(ClipType.Sentry, "sentry_aware_accel_0.532005", EventKind.SentryAcceleration)]
    [InlineData(ClipType.Sentry, "sentry_panic_accel_0.958652", EventKind.SentryAcceleration)]
    [InlineData(ClipType.Sentry, "sentry_locked_handle_pulled", EventKind.SentryOther)]
    [InlineData(ClipType.Sentry, null, EventKind.SentryOther)]
    [InlineData(ClipType.Recent, null, EventKind.Recent)]
    public void EventKind_ComesFromTheReason(ClipType type, string reason, EventKind expected)
        => Assert.Equal(expected, EventKinds.Of(type, reason));

    [Theory]
    [InlineData("10.5", "-20.25", 10.5, -20.25)]
    [InlineData("0", "-20.25", 0, -20.25)] // on the equator
    [InlineData("0", "0", 0, 0)]
    [InlineData(null, null, 0, 0)]
    [InlineData("10.5", "", 0, 0)]
    [InlineData("10,5", "20,25", 0, 0)]
    [InlineData("91", "20", 0, 0)]
    [InlineData("10", "-181", 0, 0)]
    [InlineData("NaN", "NaN", 0, 0)]
    public void GetLocation_IsZeroWithoutAUsablePlace(string latitude, string longitude, double expectedLatitude, double expectedLongitude)
        => Assert.Equal((expectedLatitude, expectedLongitude), new Event { EstLat = latitude, EstLon = longitude }.GetLocation());

    [Fact]
    public void TriggerTileCamera_NullEvent_ReturnsNull()
    {
        Event e = null;
        Assert.Null(e.TriggerTileCamera());
    }
}
