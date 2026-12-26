using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Components;
using TeslaCamPlayer.BlazorHosted.Client.Models;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

public partial class ClipViewer
{
    private enum Tile
    {
        Front,
        Back,
        LeftRepeater,
        RightRepeater,
        LeftPillar,
        RightPillar
    }

    private enum GridMode
    {
        Locked,
        Scale
    }

    private sealed class TileDefinition
    {
        private readonly Func<ClipVideoSegment, VideoFile> _segmentSelector;
        private readonly Func<CameraFilterValues, bool> _isEnabledPredicate;

        public TileDefinition(
            Tile tile,
            string label,
            string dataCamera,
            Func<ClipVideoSegment, VideoFile> segmentSelector,
            Func<CameraFilterValues, bool> isEnabledPredicate,
            string gridArea)
        {
            Tile = tile;
            Label = label;
            DataCamera = dataCamera;
            _segmentSelector = segmentSelector;
            _isEnabledPredicate = isEnabledPredicate;
            GridArea = gridArea;
        }

        public Tile Tile { get; }
        public string Label { get; }
        public string DataCamera { get; }
        public string GridArea { get; }
        public ElementReference ElementRef { get; set; }

        public string SourceFor(ClipVideoSegment segment)
            => _segmentSelector?.Invoke(segment)?.Url;

        public bool IsEnabled(CameraFilterValues filter)
            => _isEnabledPredicate?.Invoke(filter) ?? true;
    }

    private readonly TileDefinition[] _tiles;
    private readonly Dictionary<Tile, TileDefinition> _tileLookup;

    public ClipViewer()
    {
        _tiles = new[]
        {
            new TileDefinition(Tile.LeftPillar, "Left Pillar", "left-pillar", segment => segment?.CameraLeftBPillar, filter => filter.ShowLeftPillar, "left-pillar"),
            new TileDefinition(Tile.Front, "Front", "front", segment => segment?.CameraFront, filter => filter.ShowFront, "front"),
            new TileDefinition(Tile.RightPillar, "Right Pillar", "right-pillar", segment => segment?.CameraRightBPillar, filter => filter.ShowRightPillar, "right-pillar"),
            new TileDefinition(Tile.LeftRepeater, "Left Repeater", "left-repeater", segment => segment?.CameraLeftRepeater, filter => filter.ShowLeftRepeater, "left-repeater"),
            new TileDefinition(Tile.Back, "Back", "back", segment => segment?.CameraBack, filter => filter.ShowBack, "back"),
            new TileDefinition(Tile.RightRepeater, "Right Repeater", "right-repeater", segment => segment?.CameraRightRepeater, filter => filter.ShowRightRepeater, "right-repeater")
        };

        _tileLookup = _tiles.ToDictionary(t => t.Tile);
    }

    private bool IsTileVisible(Tile tile)
    {
        if (!_tileLookup.TryGetValue(tile, out var definition))
        {
            return false;
        }

        return definition.IsEnabled(CameraFilter) && !string.IsNullOrWhiteSpace(definition.SourceFor(_currentSegment));
    }

    private int VisibleTileCount()
        => _tiles.Count(tile => IsTileVisible(tile.Tile));

    private string GridStyle()
    {
        if (IsGridLocked)
        {
            return "grid-template-columns: repeat(3, minmax(0, 1fr)); grid-template-rows: repeat(2, minmax(0, 1fr)); grid-template-areas: \"left-pillar front right-pillar\" \"left-repeater back right-repeater\"; grid-auto-rows: minmax(0, 1fr);";
        }

        var visible = VisibleTileCount();
        int cols = visible switch
        {
            >= 5 => 3,
            4 => 2,
            3 => 3,
            2 => 2,
            1 => 1,
            _ => 3
        };

        return $"grid-template-columns: repeat({cols}, minmax(0, 1fr)); grid-auto-rows: minmax(0, 1fr);";
    }

    private bool IsGridLocked => _gridMode == GridMode.Locked;

    private string GetTileStyle(TileDefinition tile)
    {
        var gridArea = !IsGridLocked || _fullscreenTile == tile.Tile ? null : $"grid-area: {tile.GridArea}; ";
        var portrait = PortraitTiles();
        var order = Array.FindIndex(portrait, t => t.Tile == tile.Tile);

        return order < 0 ? gridArea : $"{gridArea}--portrait-column: {portrait[order].Column}; --portrait-order: {order};";
    }

    private static readonly Tile[] PhoneOrder = [Tile.Front, Tile.LeftPillar, Tile.RightPillar, Tile.LeftRepeater, Tile.RightRepeater, Tile.Back];

    private string PhoneCss(Tile tile)
        => !IsTileVisible(tile) ? null
            : tile == PhoneOrder.First(IsTileVisible) ? "is-first"
            : tile == PhoneOrder.Last(IsTileVisible) ? "is-last"
            : null;

    /// <summary>
    /// The visible cameras for a viewer that is higher than wide, as on a phone: the first one over the full width, the
    /// others below it in pairs, or in a pair and a row of three. The @container rules in _viewer.scss use this.
    /// </summary>
    private (Tile Tile, string Column)[] PortraitTiles()
    {
        var tiles = PhoneOrder.Where(IsTileVisible).ToArray();
        string[] columns = tiles.Length switch
        {
            2 => ["1 / span 6"],
            4 => ["1 / span 3", "4 / span 3", "4 / span 3"], // the small map is left of the last one
            6 => ["1 / span 3", "4 / span 3", "1 / span 2", "5 / span 2", "3 / span 2"],
            _ => ["1 / span 3", "4 / span 3", "1 / span 3", "4 / span 3"]
        };

        return tiles.Zip(columns.Prepend("1 / span 6")).OrderBy(t => t is (Tile.RightRepeater, "5 / span 2") ? 1 : 0).ToArray();
    }

    /// <summary>The height of all rows together, in heights of the first camera.</summary>
    private string ViewerStyle()
        => $"--portrait-rows: {VisibleTileCount() switch { <= 1 => "1", 3 => "1.5", 6 => "1.8334", _ => "2" }};";

    private async Task ToggleGridMode()
    {
        _gridMode = _gridMode == GridMode.Locked ? GridMode.Scale : GridMode.Locked;

        await InvokeAsync(StateHasChanged);
    }
}
