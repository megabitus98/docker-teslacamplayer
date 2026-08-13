using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportGridLayoutTests
{
    [Fact]
    public void Create_NonDivisibleGrid_PreservesRequestedCanvasDimensions()
    {
        var layout = ExportGridLayout.Create(1282, 722, cameraCount: 3, columns: 3);

        Assert.Equal(427, layout.CellWidth);
        Assert.Equal(722, layout.CellHeight);
        Assert.Equal(1281, layout.ContentWidth);
        Assert.Equal(1282, layout.CanvasWidth);
        Assert.Equal(722, layout.CanvasHeight);
        Assert.True(layout.RequiresPadding);
    }
}
