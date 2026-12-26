using MudBlazor;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Helpers;

public static class EventIcons
{
    public static string[] Of(EventKind kind) => kind switch
    {
        EventKind.DashcamHonk => new[] { Icons.Material.Filled.CameraAlt, Icons.Material.Filled.Campaign },
        EventKind.DashcamSaved => new[] { Icons.Material.Filled.CameraAlt, Icons.Material.Filled.Archive },
        EventKind.DashcamOther => new[] { Icons.Material.Filled.CameraAlt },
        EventKind.SentryObjectDetection => new[] { Icons.Material.Filled.RadioButtonChecked, Icons.Material.Filled.Animation },
        EventKind.SentryAcceleration => new[] { Icons.Material.Filled.RadioButtonChecked, Icons.Material.Filled.OpenWith },
        EventKind.SentryOther => new[] { Icons.Material.Filled.RadioButtonChecked },
        _ => new[] { Icons.Material.Filled.History }
    };
}
