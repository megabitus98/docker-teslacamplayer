# Export Minimap Full Route and Optional GPS Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Make the export minimap smaller, drive it from the complete event route, and add an export-only default-off coordinate line below the street name.

**Architecture:** Reuse `IMinimapRouteService` as the single full-event route source. Carry each resampled export frame's original event time and discontinuity state beside its SEI payload, then let the Python renderer use that route clock for interpolation, history, and route-ahead drawing. Keep coordinate rendering as an independent export request flag that only changes the minimap street plate.

**Tech Stack:** .NET 8, Blazor WebAssembly, MudBlazor 6.11.1, Python 3, Pillow, xUnit, Node test runner, Gulp, Docker Compose, FFmpeg.

## Global Constraints

- Export disc size is 15% of output height, bounded to 96-324 pixels.
- Browser playback sizing and controls are unchanged.
- The cyan route uses the complete remaining active SavedClip segment and never crosses `BreakBefore`.
- Export cuts and telemetry holes reset camera smoothing and white history without truncating the cyan route ahead.
- `Show GPS coordinates under street name` exists only in Export settings and defaults to off at every layer.
- Coordinates use current-frame telemetry, invariant decimal formatting, and exactly five fractional digits; stale/event-level coordinates are not substituted.
- The existing Location checkbox and mandatory minimap-to-legacy-location fallback keep their current meaning.
- Work in the current dirty worktree; preserve unrelated edits and stage only task files.

---

### Task 1: Reduce Export Minimap Size

**Files:**

- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/tests/test_minimap_draw.py`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/minimap-theme.json`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/minimap_draw.py`

**Interfaces:**

- Consumes: `minimap_diameter(frame_height, theme=None) -> int`.
- Produces: the shared theme values consumed by the Python export renderer; no browser CSS change.

- [ ] **Step 1: Change the sizing test to the approved dimensions**

```python
def test_sizing_480p_720p_1080p_4k_bounds(self):
    self.assertEqual(96, minimap_diameter(480))
    self.assertEqual(108, minimap_diameter(720))
    self.assertEqual(162, minimap_diameter(1080))
    self.assertEqual(324, minimap_diameter(2160))
    self.assertEqual(324, minimap_diameter(4320))
```

- [ ] **Step 2: Run the focused test and verify the old 20% dimensions fail**

Run:

```bash
cd TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib
python3 -m unittest tests.test_minimap_draw.MinimapDrawTests.test_sizing_480p_720p_1080p_4k_bounds -v
```

Expected: FAIL because the current values are 120/144/216/432.

- [ ] **Step 3: Update only the export sizing tokens**

```json
"exportHeightRatio": 0.15,
"exportMinimumPixels": 96,
"exportMaximumPixels": 324
```

Leave `diameterCss` and all browser sizing rules unchanged.

Update the matching compatibility defaults in `minimap_diameter` so callers
without an injected theme use the same values:

```python
ratio = float(disc.get("exportHeightRatio", 0.15))
minimum = int(disc.get("exportMinimumPixels", 96))
maximum = int(disc.get("exportMaximumPixels", 324))
```

- [ ] **Step 4: Run the sizing and density tests**

Run:

```bash
cd TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib
python3 -m unittest \
  tests.test_minimap_draw.MinimapDrawTests.test_sizing_480p_720p_1080p_4k_bounds \
  tests.test_minimap_draw.MinimapDrawTests.test_small_minimaps_reduce_cross_street_density -v
```

Expected: PASS after replacing the density test with these exact
production-size assertions:

```python
def test_small_minimaps_reduce_cross_street_density(self):
    self.assertEqual(1, maximum_cross_street_labels(96, 3))
    self.assertEqual(1, maximum_cross_street_labels(108, 3))
    self.assertEqual(2, maximum_cross_street_labels(162, 3))
    self.assertEqual(3, maximum_cross_street_labels(216, 3))
```

- [ ] **Step 5: Commit the size change**

```bash
git add TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/minimap-theme.json \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/minimap_draw.py \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/tests/test_minimap_draw.py
git commit -m "fix: reduce export minimap size"
```

---

### Task 2: Add the Default-Off Export Coordinate Setting

**Files:**

- Create: `TeslaCamPlayer/src/TeslaCamPlayer.Tests/ExportMinimapSettingsTests.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Shared/Models/ExportRequest.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Client/Pages/ExportSettingsDialog.razor`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Client/Pages/Index.razor.Export.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudRenderRequest.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudRendererService.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/hud_renderer.py`

**Interfaces:**

- Consumes: existing export dialog state and `HudRenderRequest` argument construction.
- Produces: `ExportRequest.IncludeMinimapCoordinates`, `HudRenderRequest.ShowMinimapCoordinates`, and Python CLI flag `--show-minimap-coordinates`; all default to `false`.

- [ ] **Step 1: Write failing defaults tests**

```csharp
using System.Collections.Generic;
using TeslaCamPlayer.BlazorHosted.Client.Pages;
using TeslaCamPlayer.BlazorHosted.Server.Services;
using TeslaCamPlayer.BlazorHosted.Shared.Models;
using Xunit;

namespace TeslaCamPlayer.Tests;

public sealed class ExportMinimapSettingsTests
{
    [Fact]
    public void CoordinateSetting_DefaultsOffAtEveryPublicBoundary()
    {
        Assert.False(new ExportRequest().IncludeMinimapCoordinates);
        Assert.False(new ExportSettingsDialog().IncludeMinimapCoordinates);
        Assert.False(new HudRenderRequest().ShowMinimapCoordinates);
    }

    [Fact]
    public void PythonArguments_IncludeCoordinateFlagOnlyWhenRequested()
    {
        var method = typeof(HudRendererService).GetMethod(
            "BuildPythonArgumentList",
            System.Reflection.BindingFlags.Instance |
            System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        var renderer = new HudRendererService();

        var disabled = Assert.IsAssignableFrom<IReadOnlyList<string>>(
            method.Invoke(renderer, new object[] { Request(showCoordinates: false) }));
        var enabled = Assert.IsAssignableFrom<IReadOnlyList<string>>(
            method.Invoke(renderer, new object[] { Request(showCoordinates: true) }));

        Assert.DoesNotContain("--show-minimap-coordinates", disabled);
        Assert.Contains("--show-minimap-coordinates", enabled);
    }

    private static HudRenderRequest Request(bool showCoordinates)
        => new()
        {
            SeiJsonPath = "/tmp/sei.json",
            OutputDirectory = "/tmp/frames",
            Width = 1280,
            Height = 720,
            FrameRate = 30,
            RenderMinimap = true,
            ShowMinimapCoordinates = showCoordinates
        };
}
```

- [ ] **Step 2: Run the focused test and verify it does not compile**

Run:

```bash
dotnet test TeslaCamPlayer/src/TeslaCamPlayer.Tests/TeslaCamPlayer.Tests.csproj \
  --filter FullyQualifiedName~ExportMinimapSettingsTests
```

Expected: FAIL with missing `IncludeMinimapCoordinates` / `ShowMinimapCoordinates` members.

- [ ] **Step 3: Add the request, dialog, and page-state properties**

Add to `ExportRequest`:

```csharp
public bool IncludeMinimapCoordinates { get; set; }
```

Add to `ExportSettingsDialog` parameters and result, preserving `false` as the CLR default:

```csharp
[Parameter] public bool IncludeMinimapCoordinates { get; set; }

public record Result(
    string Format,
    string Resolution,
    string Quality,
    bool IncludeTimestamp,
    bool IncludeLabels,
    bool IncludeMinimap,
    bool IncludeMinimapCoordinates,
    bool IncludeLocation,
    bool IncludeSeiHud);
```

Place this directly below `Include minimap overlay`:

```razor
<MudCheckBox Class="ml-4 wrap-label"
             @bind-Checked="IncludeMinimapCoordinates"
             Disabled="@(!IncludeMinimap)"
             Label="Show GPS coordinates under street name" />
```

Pass it through `Confirm`, `_exportIncludeMinimapCoordinates`, dialog parameters/result, and request construction:

```csharp
IncludeMinimapCoordinates = _exportIncludeMinimap && _exportIncludeMinimapCoordinates
```

Do not couple it to `IncludeLocation` and do not turn it on when the minimap checkbox is enabled.

- [ ] **Step 4: Add the HUD request and Python command-line flag**

Add to `HudRenderRequest`:

```csharp
public bool ShowMinimapCoordinates { get; init; }
```

When constructing it in `ExportService`, assign:

```csharp
ShowMinimapCoordinates = wantsMinimap && request.IncludeMinimapCoordinates
```

In `HudRendererService.BuildPythonArgumentList`, add only when true:

```csharp
if (request.RenderMinimap && request.ShowMinimapCoordinates)
{
    args.Add("--show-minimap-coordinates");
}
```

In `hud_renderer.py.parse_args`, add:

```python
parser.add_argument(
    '--show-minimap-coordinates',
    action='store_true',
    help='Show current GPS coordinates below the minimap street name',
)
```

Task 4 passes this parsed value into `MinimapRenderer`; keep Task 2 limited to
request/UI/CLI plumbing.

- [ ] **Step 5: Run focused tests and compile the client/server path**

Run:

```bash
dotnet test TeslaCamPlayer/src/TeslaCamPlayer.Tests/TeslaCamPlayer.Tests.csproj \
  --filter FullyQualifiedName~ExportMinimapSettingsTests
dotnet build TeslaCamPlayer/src/TeslaCamPlayer.sln
```

Expected: PASS.

- [ ] **Step 6: Commit the setting pipeline**

```bash
git add \
  TeslaCamPlayer/src/TeslaCamPlayer.Tests/ExportMinimapSettingsTests.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Shared/Models/ExportRequest.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Client/Pages/ExportSettingsDialog.razor \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Client/Pages/Index.razor.Export.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudRenderRequest.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudRendererService.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/hud_renderer.py
git commit -m "feat: add optional export minimap coordinates"
```

---

### Task 3: Map Export Frames to the Full Event Route

**Files:**

- Create: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudTelemetryFrame.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/ExportTelemetryResampler.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.Tests/ExportTelemetryResamplerTests.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/Interfaces/IHudRendererService.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudRendererService.cs`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/ExportService.cs`

**Interfaces:**

- Consumes: `IMinimapRouteService.BuildRouteAsync(Clip, CancellationToken)` and front-camera MP4 frame timestamps.
- Produces: `HudTelemetryFrame(SeiMetadata Telemetry, double? RouteSeconds, bool RouteDiscontinuity)` serialized as telemetry plus `routeSeconds` and `routeDiscontinuity`.

- [ ] **Step 1: Write failing route-clock resampler tests**

Replace tuple inputs in `ExportTelemetryResamplerTests` with four-field inputs and assert the new frame wrapper:

```csharp
[Fact]
public void Resample_CarriesOriginalEventSeconds()
{
    var first = Point(10);
    var second = Point(20);
    var frames = ExportTelemetryResampler.Resample(
        new[]
        {
            (outputSeconds: 0d, message: first, routeSeconds: (double?)120d, routeDiscontinuity: true),
            (outputSeconds: 1d, message: second, routeSeconds: (double?)121d, routeDiscontinuity: false)
        },
        targetFrameRate: 1,
        expectedDurationSeconds: 2);

    Assert.Equal(120d, frames[0].RouteSeconds);
    Assert.True(frames[0].RouteDiscontinuity);
    Assert.Equal(121d, frames[1].RouteSeconds);
    Assert.False(frames[1].RouteDiscontinuity);
}

[Fact]
public void Resample_DiscontinuityIsEmittedOnlyOnFirstValidFrame()
{
    var point = Point(10);
    var frames = ExportTelemetryResampler.Resample(
        new[]
        {
            (outputSeconds: 0d, message: point, routeSeconds: (double?)300d, routeDiscontinuity: true)
        },
        targetFrameRate: 2,
        expectedDurationSeconds: 1);

    Assert.True(frames[0].RouteDiscontinuity);
    Assert.False(frames[1].RouteDiscontinuity);
}
```

Keep the existing leading/interior-gap cases and change their assertions from
`frames[index]` to `frames[index].Telemetry`, for example:

```csharp
Assert.Null(frames[0].Telemetry);
Assert.Same(first, frames[1].Telemetry);
Assert.Null(frames[2].Telemetry);
Assert.Same(second, frames[3].Telemetry);
```

- [ ] **Step 2: Run the resampler tests and verify they fail**

Run:

```bash
dotnet test TeslaCamPlayer/src/TeslaCamPlayer.Tests/TeslaCamPlayer.Tests.csproj \
  --filter FullyQualifiedName~ExportTelemetryResamplerTests
```

Expected: FAIL because the wrapper and route clock do not exist.

- [ ] **Step 3: Add the frame wrapper and resample the three values atomically**

Create:

```csharp
namespace TeslaCamPlayer.BlazorHosted.Server.Services;

public sealed record HudTelemetryFrame(
    SeiMetadata Telemetry,
    double? RouteSeconds = null,
    bool RouteDiscontinuity = false);
```

Change `ExportTelemetryResampler.Resample` to consume:

```csharp
IReadOnlyList<(
    double outputSeconds,
    SeiMetadata message,
    double? routeSeconds,
    bool routeDiscontinuity)> timeline
```

and return `List<HudTelemetryFrame>`. During the existing `while` loop, OR every crossed sample's discontinuity into `pendingDiscontinuity`. Emit it only when the selected message is non-null, then clear it:

```csharp
var selected = timelineIndex >= 0 ? ordered[timelineIndex] : default;
var emitDiscontinuity = selected.message != null && pendingDiscontinuity;
result.Add(new HudTelemetryFrame(
    selected.message,
    selected.routeSeconds,
    emitDiscontinuity));
if (emitDiscontinuity)
{
    pendingDiscontinuity = false;
}
```

Preserve null telemetry gaps and never backfill from a future sample.

- [ ] **Step 4: Serialize frame route clocks beside telemetry**

Change `IHudRendererService.RenderHudFramesToDirectoryAsync` and its implementation to accept `List<HudTelemetryFrame>`. In `SerializeSeiMessages`, iterate frames, serialize null when `frame.Telemetry` is null, and add these properties to non-null objects:

```csharp
routeSeconds = frame.RouteSeconds,
routeDiscontinuity = frame.RouteDiscontinuity
```

In `ExportService`, change the HUD collection declaration to
`List<HudTelemetryFrame> hudFrames = null`; location-only placeholders become
`new HudTelemetryFrame(null)`. All SEI field extraction continues to use
`frame.Telemetry`.

- [ ] **Step 5: Attach event offsets to chunks and collect route-clock samples**

Extend the private `Chunk` record:

```csharp
private sealed record Chunk(
    string Path,
    double Start,
    double Duration,
    int IntervalIndex,
    double? EventStartSeconds)
```

For real camera chunks, set `EventStartSeconds` to:

```csharp
(seg.StartDate - clip.StartDate).TotalSeconds
```

Fillers use `null`. Change the SEI timeline declaration to:

```csharp
var seiTimeline = new List<(
    double outputSeconds,
    SeiMetadata message,
    double? routeSeconds,
    bool routeDiscontinuity)>();
```

For every extracted MP4 frame:

```csharp
var routeSeconds = segment.EventStartSeconds.HasValue
    ? segment.EventStartSeconds.Value + frameStartMs / 1000.0
    : (double?)null;
seiTimeline.Add((
    exportRelativeSeconds,
    segmentSeiMessages[i],
    routeSeconds,
    markNextValidRouteSampleDiscontinuous));
markNextValidRouteSampleDiscontinuous = false;
```

Initialize `markNextValidRouteSampleDiscontinuous = true`. Set it back to true at every interval change, filler, missing timeline, empty SEI list, or invalid frame range. Do not set it at a normal contiguous one-minute chunk seam.

Every existing null marker added to `seiTimeline` must use all tuple fields:

```csharp
seiTimeline.Add((cumulativeExportSeconds, null, null, false));
markNextValidRouteSampleDiscontinuous = true;
```

- [ ] **Step 6: Replace the selected-window route with the shared full-event route**

Inject `IMinimapRouteService` into `ExportService` and, when `wantsMinimap`, use:

```csharp
var route = await _minimapRouteService.BuildRouteAsync(clip, cancel);
```

Keep the existing empty-route fallback and camel-case JSON write. Remove the normal call to `ExportMinimapRouteBuilder.Build(hudFrames, ...)`; do not rebase route seconds to output time. Compute `hudFramesContainSei` from `hudFrames.Any(frame => frame.Telemetry != null)`.

- [ ] **Step 7: Run route-clock, route-service, and overlay regression tests**

Run:

```bash
dotnet test TeslaCamPlayer/src/TeslaCamPlayer.Tests/TeslaCamPlayer.Tests.csproj \
  --filter 'FullyQualifiedName~ExportTelemetryResamplerTests|FullyQualifiedName~MinimapRouteServiceTests|FullyQualifiedName~ExportRouteResetTrackerTests|FullyQualifiedName~ExportOverlayPlanTests'
```

Expected: PASS.

- [ ] **Step 8: Commit the full-event route plumbing**

```bash
git add \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudTelemetryFrame.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/ExportTelemetryResampler.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.Tests/ExportTelemetryResamplerTests.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/Interfaces/IHudRendererService.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/HudRendererService.cs \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/Services/ExportService.cs
git commit -m "fix: render exports from full event route"
```

---

### Task 4: Render the Full Route Clock and Coordinate Plate

**Files:**

- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/tests/test_minimap_draw.py`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/minimap_draw.py`
- Modify: `TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/hud_renderer.py`

**Interfaces:**

- Consumes: telemetry keys `routeSeconds`, `routeDiscontinuity`, `latitude`, and `longitude`, plus constructor keyword `show_coordinates=False`.
- Produces: event-clock-synchronized minimap frames and an optional two-line street plate.

- [ ] **Step 1: Write failing event-clock and discontinuity tests**

```python
def test_route_seconds_selects_full_event_position_beyond_export_duration(self):
    route = {
        "points": [
            point(0, 44.4100, 26.1600, 0, True),
            point(120, 44.4200, 26.1700, 90),
            point(240, 44.4300, 26.1800, 180),
        ]
    }
    renderer = MinimapRenderer(1280, 720, 30, route, [])
    data = telemetry(44.4200, 26.1700, 90)
    data["routeSeconds"] = 120

    renderer.render(0, data)

    self.assertEqual(renderer.route[1].world, renderer.center_world)

def test_explicit_export_cut_snaps_camera_and_resets_history_floor(self):
    route = {
        "points": [
            point(0, 44.4100, 26.1600, 0, True),
            point(60, 44.4200, 26.1700, 90),
            point(120, 44.4300, 26.1800, 180),
        ]
    }
    renderer = MinimapRenderer(1280, 720, 30, route, [])
    first = telemetry(44.4100, 26.1600, 0)
    first["routeSeconds"] = 0
    renderer.render(0, first)
    cut = telemetry(44.4200, 26.1700, 90)
    cut.update(routeSeconds=60, routeDiscontinuity=True)

    renderer.render(1, cut)

    self.assertEqual(renderer.route[1].world, renderer.center_world)
    self.assertEqual(60, renderer.history_floor_seconds)
```

- [ ] **Step 2: Write failing coordinate formatting and plate tests**

```python
def test_coordinate_text_is_default_off_and_formats_five_decimals(self):
    renderer = MinimapRenderer(
        1280,
        720,
        30,
        {"points": [point(0, 44.41, 26.16, 0, True)]},
        [],
    )
    self.assertIsNone(renderer._coordinate_text(telemetry(44.412345, 26.167891, 0)))

    enabled = MinimapRenderer(
        1280,
        720,
        30,
        {"points": [point(0, 44.41, 26.16, 0, True)]},
        [],
        show_coordinates=True,
    )
    self.assertEqual(
        "44.41235, 26.16789",
        enabled._coordinate_text(telemetry(44.412345, 26.167891, 0)),
    )

def test_invalid_current_coordinate_omits_coordinate_line(self):
    renderer = MinimapRenderer(
        1280, 720, 30,
        {"points": [point(0, 44.41, 26.16, 0, True)]},
        [], show_coordinates=True,
    )
    self.assertIsNone(renderer._coordinate_text(telemetry(0, 0, 0)))
```

Add this rendered-frame boundary test:

```python
def test_coordinate_plate_stays_inside_480p_720p_1080p_frames(self):
    for width, height in ((854, 480), (1280, 720), (1920, 1080)):
        renderer = MinimapRenderer(
            width,
            height,
            30,
            {
                "points": [point(0, 44.41, 26.16, 0, True)],
                "fallbackLocation": "Test Street, Test City",
            },
            [],
            show_coordinates=True,
        )
        frame = renderer.render(0, telemetry(44.412345, 26.167891, 0))
        bounds = frame.getbbox()
        margin = max(10, int(round(height * 0.018)))

        self.assertIsNotNone(bounds)
        self.assertLessEqual(bounds[3], height - margin)
```

- [ ] **Step 3: Run the new Python tests and verify the old renderer fails**

Run:

```bash
cd TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib
python3 -m unittest tests.test_minimap_draw.MinimapDrawTests -v
```

Expected: FAIL because route time is still derived from `frame_index` and coordinate support does not exist.

- [ ] **Step 4: Use the telemetry route clock consistently**

Add state:

```python
self.last_route_seconds: float | None = None
self.history_floor_seconds = float("-inf")
self.show_coordinates = bool(show_coordinates)
```

In `render_into`, choose the clock before `_route_at`:

```python
output_seconds = frame_index / self.frame_rate
route_seconds = _pick_number(telemetry, "routeSeconds", default=output_seconds)
if route_seconds is None or not math.isfinite(route_seconds):
    route_seconds = output_seconds
explicit_cut = telemetry.get("routeDiscontinuity") is True
clock_jump = (
    self.last_route_seconds is not None
    and (
        route_seconds < self.last_route_seconds
        or route_seconds - self.last_route_seconds > max(0.25, 3 / self.frame_rate)
    )
)
discontinuity = explicit_cut or clock_jump or self._crossed_route_break(route_seconds)
if discontinuity:
    self.history_floor_seconds = route_seconds
```

Use `route_seconds`—not output seconds—for `_route_at`, `_draw_disc`, current-street hysteresis, break checks, and `last_route_seconds`. Replace `self.last_elapsed_seconds` inside `_crossed_route_break` with `self.last_route_seconds` so there is only one route-clock state name. In `_draw_route`, clamp the history lookup:

```python
history_start_seconds = max(
    elapsed_seconds - history_seconds,
    self.history_floor_seconds,
)
```

The route-ahead query remains from current route time to the active segment end, so points beyond the export duration stay cyan.

- [ ] **Step 5: Add the optional two-line plate**

Add `show_coordinates: bool = False` to `MinimapRenderer.__init__`. Implement:

```python
def _coordinate_text(self, telemetry: dict | None) -> str | None:
    if not self.show_coordinates or telemetry is None:
        return None
    latitude = _pick_number(telemetry, "latitude", "Latitude")
    longitude = _pick_number(telemetry, "longitude", "Longitude")
    if (
        latitude is None
        or longitude is None
        or not math.isfinite(latitude)
        or not math.isfinite(longitude)
        or not (-85.05113 <= latitude <= 85.05113)
        or not (-180 <= longitude <= 180)
        or (latitude == 0 and longitude == 0)
    ):
        return None
    return f"{latitude:.5f}, {longitude:.5f}"
```

Calculate the coordinate text before positioning the overlay:

```python
coordinate_text = self._coordinate_text(telemetry)
single_line_height = max(24, int(round(self.diameter * 0.135)))
plate_height = (
    max(single_line_height + 14, int(round(self.diameter * 0.22)))
    if coordinate_text
    else single_line_height
)
```

Pass `coordinate_text` to `_draw_plate`. Preserve the current 94%-of-disc plate
width when it is absent; when present, use `min(frame_width - 2 * margin,
round(diameter * 1.18))` so five-decimal coordinates remain legible on the
96-pixel disc. Draw the street at 34% of plate height with the existing bold
fitting font and coordinates at 72% with `_load_font(max(7,
round(height * 0.22)), bold=False)` in `(255, 255, 255, 185)`. Recalculate disc
Y from `plate_height` before compositing so the complete overlay remains
bottom-left and inside the frame.

- [ ] **Step 6: Pass the CLI setting to the renderer and run Python tests**

Construct with:

```python
minimap_renderer = MinimapRenderer(
    args.width,
    args.height,
    args.framerate,
    route_document,
    preflight.features,
    theme,
    show_coordinates=args.show_minimap_coordinates,
)
```

Run:

```bash
cd TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib
python3 -m unittest discover -s tests -v
```

Expected: all Python tests PASS.

- [ ] **Step 7: Commit renderer behavior**

```bash
git add \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/tests/test_minimap_draw.py \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/minimap_draw.py \
  TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Server/lib/hud_renderer.py
git commit -m "feat: sync full export route and show optional GPS"
```

---

### Task 5: Full Verification and Real Docker Exports

**Files:**

- Modify only if verification exposes a defect in files already owned by Tasks 1-4.
- Create temporary outputs outside the repository or in ignored export directories.

**Interfaces:**

- Consumes: completed size, setting, route-clock, and renderer tasks.
- Produces: requirement-by-requirement evidence for the user's requested behavior.

- [ ] **Step 1: Run every automated suite from the exact worktree**

Run:

```bash
dotnet test TeslaCamPlayer/src/TeslaCamPlayer.Tests/TeslaCamPlayer.Tests.csproj
cd TeslaCamPlayer/src/TeslaCamPlayer.BlazorHosted/Client && npm test
cd ../Server/lib && python3 -m unittest discover -s tests -v
cd ../../Client && npx gulp default
cd /Users/megabitus/GitHub/Tesla/docker-teslacamplayer && git diff --check
```

Expected: all suites and build commands PASS; `git diff --check` prints nothing.

- [ ] **Step 2: Build and start the exact Docker Compose image**

Run from repository root:

```bash
docker compose config --services
docker compose build --no-cache
docker compose up -d --force-recreate
docker compose ps
```

Expected: the TeslaCamPlayer service is healthy/running from the rebuilt local image.

- [ ] **Step 3: Export a short interval from the middle of a longer real event with coordinates off**

Use the application's `Api/StartExport` request with `IncludeMinimap=true`, `IncludeMinimapCoordinates=false`, and a 5-15 second interval whose event has valid route points well beyond the interval. Poll export status to completion, then verify:

```bash
ffprobe -v error -show_entries stream=codec_name,profile,pix_fmt,width,height,r_frame_rate \
  -show_entries format=duration:format_tags -of json <export.mp4>
ffmpeg -v error -i <export.mp4> -f null -
```

Extract first/middle/last PNG frames. Measure the circular disc as 108 pixels for 720p (or 162 pixels for 1080p), confirm no coordinate line, and confirm cyan route pixels continue toward full-event points beyond the selected export end.

- [ ] **Step 4: Repeat with coordinates enabled**

Export the same interval with `IncludeMinimapCoordinates=true`. Confirm the street plate contains a second line matching the current frame telemetry to five decimals, remains inside the frame, and does not alter the legacy Location fallback setting.

- [ ] **Step 5: Verify discontinuity and fallback behavior**

Use focused renderer fixtures or a real event containing `BreakBefore` to confirm no cyan connector crosses route segments. Export disjoint intervals and confirm the first frame after each cut snaps rather than glides and has no white history from skipped footage. Run a no-GPS or forced tile-failure export and confirm the legacy location box still renders even when the explicit Location checkbox is off.

- [ ] **Step 6: Record durable project memory and inspect the final diff**

Append one new curated-memory note under `/Users/megabitus/.claude/projects/-Users-megabitus/memory/` describing the full-event export clock, default-off coordinate flag, and final verified size. Add exactly one `[[wikilink]]` index line to that directory's `MEMORY.md`, with no credentials.

Run:

```bash
git status --short
git diff --stat HEAD~4..HEAD
git log -5 --oneline
```

Confirm only in-scope files were changed and all prior unrelated dirty-worktree edits remain intact.
