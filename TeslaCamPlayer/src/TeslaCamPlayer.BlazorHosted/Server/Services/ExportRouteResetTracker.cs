namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed class ExportRouteResetTracker
{
    private int? _intervalIndex;

    public double ElapsedSeconds { get; private set; }

    public double? BeginChunk(int intervalIndex)
    {
        if (_intervalIndex is null)
        {
            _intervalIndex = intervalIndex;
            return null;
        }

        if (_intervalIndex == intervalIndex)
        {
            return null;
        }

        _intervalIndex = intervalIndex;
        return ElapsedSeconds;
    }

    public void Advance(double durationSeconds)
    {
        ElapsedSeconds += durationSeconds;
    }
}
