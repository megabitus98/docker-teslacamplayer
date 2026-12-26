using System.Collections.Generic;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using TeslaCamPlayer.BlazorHosted.Client.Models;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Client.Components;

public partial class ClipViewer
{
    private Clip _clip;
    private bool _isPlaying;
    private bool _isBuffering;
    private ClipVideoSegment _currentSegment;
    private double _timelineMaxSeconds;
    private bool _wasPlayingBeforeScrub;
    private bool _isScrubbing;
    private double _timelineValue;
    private CameraFilterValues _lastAppliedCameraFilter = new();
    private Tile? _fullscreenTile;
    private GridMode _gridMode = GridMode.Locked;
    private bool _isFullscreenPending;
    private double[] _pendingFullscreenStartRect;
    private ElementReference _gridElement;
    private RenderPart _timelinePart;
    private DotNetObjectReference<ClipViewer> _objRef;
    private (double Start, double End) _exportRange;
    // Committed export intervals, seconds from _clip.StartDate — same basis as _exportRange.
    private readonly List<(double Start, double End)> _exportIntervals = new();
    private enum DragMarker { None, Start, End }
    private DragMarker _draggingMarker = DragMarker.None;
    private ElementReference _sliderContainerRef;
}
