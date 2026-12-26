namespace TeslaCamPlayer.BlazorHosted.Shared.Models;

/// <summary>What the event filter tells apart: the clip type, and within it why the car kept the event.</summary>
public enum EventKind
{
    Recent,
    DashcamHonk,
    DashcamSaved,
    DashcamOther,
    SentryObjectDetection,
    SentryAcceleration,
    SentryOther
}

public static class EventKinds
{
    /// <param name="reason">The reason in event.json, or null when it is missing or not known yet.</param>
    public static EventKind Of(ClipType type, string reason) => (type, reason) switch
    {
        (ClipType.Recent, _) => EventKind.Recent,
        (ClipType.Saved, "user_interaction_honk") => EventKind.DashcamHonk,
        // By button, icon, launcher or voice; the car's names for that change with its software.
        (ClipType.Saved, not null) when reason.StartsWith("user_interaction_") => EventKind.DashcamSaved,
        (ClipType.Saved, _) => EventKind.DashcamOther,
        (_, "sentry_aware_object_detection") => EventKind.SentryObjectDetection,
        (_, not null) when reason.StartsWith("sentry_") && reason.Contains("_accel_") => EventKind.SentryAcceleration,
        _ => EventKind.SentryOther
    };
}
