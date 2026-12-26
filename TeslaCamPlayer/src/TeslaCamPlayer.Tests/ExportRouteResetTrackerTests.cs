using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportRouteResetTrackerTests
{
    [Fact]
    public void BeginChunk_ReportsWhereTheNextIntervalStarts()
    {
        var tracker = new ExportRouteResetTracker();

        Assert.Null(tracker.BeginChunk(intervalIndex: 0));
        tracker.Advance(8.12);
        Assert.Equal(8.12, tracker.BeginChunk(intervalIndex: 1));
    }

    [Fact]
    public void BeginChunk_DoesNotResetBetweenChunksOfSameInterval()
    {
        var tracker = new ExportRouteResetTracker();

        Assert.Null(tracker.BeginChunk(0));
        tracker.Advance(1.1);
        Assert.Null(tracker.BeginChunk(0));
    }
}
