using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed class ExportRouteResetTracker
{
    private readonly double _frameRate;
    private int? _intervalIndex;

    public ExportRouteResetTracker(double frameRate)
    {
        _frameRate = frameRate > 0 ? frameRate : 30d;
    }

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
        ElapsedSeconds += ExportTiming.ChunkOutputSeconds(durationSeconds, _frameRate);
    }
}
