using System.Linq;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using Xunit;

namespace TeslaCamPlayer.Tests;

public class ExportGridLayoutTests
{
    [Fact]
    public void Create_NonDivisibleGrid_PreservesRequestedCanvasDimensions()
    {
        var layout = ExportGridLayout.Create(1282, 722, cameraCount: 3, columns: 3);

        Assert.Equal(426, layout.CellWidth);
        Assert.Equal(722, layout.CellHeight);
        Assert.Equal(1278, layout.ContentWidth);
        Assert.Equal(1282, layout.CanvasWidth);
        Assert.Equal(722, layout.CanvasHeight);
        Assert.True(layout.RequiresPadding);
    }

    [Theory]
    [InlineData(2560, 1440, 3, 3)]
    [InlineData(2560, 1440, 6, 3)]
    [InlineData(1080, 1350, 4, 1)]
    public void Create_CellsAreEven_BecauseFfmpegRefusesOddOnes(int width, int height, int cameras, int columns)
    {
        var layout = ExportGridLayout.Create(width, height, cameras, columns);

        Assert.Equal(0, layout.CellWidth % 2);
        Assert.Equal(0, layout.CellHeight % 2);
        Assert.InRange(layout.ContentWidth, width - 2 * columns, width);
        Assert.InRange(layout.ContentHeight, height - 2 * cameras, height);
    }

    [Fact]
    public void StackFilter_PlacesTheCameras_AndLeavesACellWithoutOneBlack()
        => Assert.Equal(
            "xstack=inputs=3:layout=0_0|960_0|0_540:fill=black",
            ExportGridLayout.Create(1920, 1080, cameraCount: 3, columns: 2).StackFilter(3, 2));

    [Theory]
    [InlineData(1920, 1080, 1, 1, "")]
    [InlineData(1920, 1080, 4, 2, "1")]
    [InlineData(3840, 2160, 4, 2, "1")]
    [InlineData(1920, 1080, 6, 3, "1")]
    [InlineData(1280, 720, 6, 3, "1,2")]
    public void OnlyTheLabelsNextToTheHud_CanBeUnderIt(int width, int height, int cameras, int columns, string expected)
    {
        var layout = ExportGridLayout.Create(width, height, cameras, columns);

        Assert.Equal(expected, string.Join(",", Enumerable.Range(0, cameras).Where(i => layout.IsLabelInHudColumns(i, columns))));
    }
}
