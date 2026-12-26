using System;

namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed record ExportGridLayout(
    int CellWidth,
    int CellHeight,
    int ContentWidth,
    int ContentHeight,
    int CanvasWidth,
    int CanvasHeight)
{
    // The strip hud_renderer.py draws on: centred at the top of the frame, with a fixed size in every resolution.
    private const int HudWidth = 520;
    public const int HudHeight = 65;

    public bool RequiresPadding =>
        ContentWidth != CanvasWidth || ContentHeight != CanvasHeight;

    /// <summary>The filter that joins the cells. xstack leaves a cell without a camera undefined, which is green.</summary>
    public string StackFilter(int cameraCount, int columns)
    {
        var positions = Enumerable.Range(0, cameraCount).Select(i => $"{i % columns * CellWidth}_{i / columns * CellHeight}");
        return $"xstack=inputs={cameraCount}:layout={string.Join('|', positions)}:fill=black";
    }

    /// <summary>
    /// Whether the label of a camera, at the top left of its cell, is in the columns of the HUD strip. In the first
    /// column it is always left of the strip.
    /// </summary>
    public bool IsLabelInHudColumns(int cameraIndex, int columns)
        => cameraIndex > 0 && cameraIndex < columns && cameraIndex * CellWidth < (CanvasWidth + HudWidth) / 2;

    public static ExportGridLayout Create(
        int width,
        int height,
        int cameraCount,
        int columns)
    {
        var safeColumns = Math.Max(1, columns);
        var safeCameraCount = Math.Max(1, cameraCount);
        var rows = Math.Max(1, (int)Math.Ceiling((double)safeCameraCount / safeColumns));
        // Even: ffmpeg's pad rounds odd sizes of yuv420p pictures down and then refuses the footage as too big.
        var cellWidth = Math.Max(2, width / safeColumns & ~1);
        var cellHeight = Math.Max(2, height / rows & ~1);

        return new ExportGridLayout(
            cellWidth,
            cellHeight,
            cellWidth * safeColumns,
            cellHeight * rows,
            width,
            height);
    }
}
