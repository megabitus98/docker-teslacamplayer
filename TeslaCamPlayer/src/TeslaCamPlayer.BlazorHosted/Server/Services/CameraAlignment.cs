namespace TeslaCamPlayer.BlazorHosted.Server.Services;

/// <summary>
/// The car closes the files of one recording minute at the same instant but opens them up to about a
/// second apart (the telemetry frame numbers and speed curves of all cameras agree on the last frame,
/// not on the first). Playing every file from zero therefore shows the cameras up to a second apart,
/// so they have to be lined up at their ends.
/// </summary>
public static class CameraAlignment
{
    // Real recordings differ by up to ~1.1 s. A larger difference is a truncated file, about which
    // the shared end says nothing.
    private const double MaxSpreadSeconds = 2;

    /// <summary>Start offset of every camera inside its segment, in the order of <paramref name="durations"/>.</summary>
    public static double[] StartOffsets(IReadOnlyList<double> durations)
    {
        if (durations.Count == 0)
            return [];

        var median = durations.OrderBy(d => d).ElementAt(durations.Count / 2);
        bool IsAligned(double duration) => Math.Abs(duration - median) <= MaxSpreadSeconds;

        var sharedEnd = durations.Where(IsAligned).Max();
        return durations.Select(d => IsAligned(d) ? sharedEnd - d : 0).ToArray();
    }
}
