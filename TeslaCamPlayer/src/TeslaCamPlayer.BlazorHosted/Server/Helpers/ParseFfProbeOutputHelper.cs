using System.Globalization;
using System.Text.RegularExpressions;

namespace TeslaCamPlayer.BlazorHosted.Server.Helpers;

public static partial class ParseFfProbeOutputHelper
{
    [GeneratedRegex("Duration: (?<time>\\d{2}:\\d{2}:\\d{2}(?:\\.\\d{1,7})?)", RegexOptions.Compiled)]
    private static partial Regex DurationRegex();

    public static TimeSpan? GetDuration(string output)
    {
        using var reader = new StringReader(output);
        while (reader.ReadLine() is { } line)
        {
            if (!line.TrimStart().StartsWith("Duration: "))
                continue;

            // The digits after the point are a fraction: ".97" is 970 ms
            return TimeSpan.TryParse(DurationRegex().Match(line).Groups["time"].Value, CultureInfo.InvariantCulture, out var duration)
                ? duration
                : null;
        }

        return null;
    }
}
