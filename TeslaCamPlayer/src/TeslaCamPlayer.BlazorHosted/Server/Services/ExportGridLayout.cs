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
    public bool RequiresPadding =>
        ContentWidth != CanvasWidth || ContentHeight != CanvasHeight;

    public static ExportGridLayout Create(
        int width,
        int height,
        int cameraCount,
        int columns)
    {
        var safeColumns = Math.Max(1, columns);
        var safeCameraCount = Math.Max(1, cameraCount);
        var rows = Math.Max(1, (int)Math.Ceiling((double)safeCameraCount / safeColumns));
        var cellWidth = Math.Max(1, width / safeColumns);
        var cellHeight = Math.Max(1, height / rows);

        return new ExportGridLayout(
            cellWidth,
            cellHeight,
            cellWidth * safeColumns,
            cellHeight * rows,
            width,
            height);
    }
}
