using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Models
{
    public class EventFilterValues
    {
        public bool DashcamHonk { get; set; } = true;

        public bool DashcamSaved { get; set; } = true;

        public bool DashcamOther { get; set; } = true;

        public bool SentryObjectDetection { get; set; } = true;

        public bool SentryAccelerationDetection { get; set; } = true;

        public bool SentryOther { get; set; } = true;

        public bool Recent { get; set; } = true;

        public IEnumerable<EventKind> SelectedKinds()
        {
            if (DashcamHonk) yield return EventKind.DashcamHonk;
            if (DashcamSaved) yield return EventKind.DashcamSaved;
            if (DashcamOther) yield return EventKind.DashcamOther;
            if (SentryObjectDetection) yield return EventKind.SentryObjectDetection;
            if (SentryAccelerationDetection) yield return EventKind.SentryAcceleration;
            if (SentryOther) yield return EventKind.SentryOther;
            if (Recent) yield return EventKind.Recent;
        }

        /// <summary>"&amp;kinds=..." for each ticked box, or nothing when all of them are ticked.</summary>
        public string ToQuery()
        {
            var kinds = SelectedKinds().ToArray();
            return kinds.Length == Enum.GetValues<EventKind>().Length ? "" : string.Concat(kinds.Select(kind => $"&kinds={kind}"));
        }
    }
}
