# Export Minimap Size, Full Route, and Optional GPS

## Problem

The exported minimap currently occupies 20% of the output height, making it
noticeably larger than the normal playback overlay. Its route document is built
from telemetry resampled only across the selected export intervals, so the cyan
route ends with the export instead of showing the remaining active event route.
The export settings also have no independent way to place coordinates below the
street plate; the existing Location option controls the legacy fallback and must
retain that meaning.

## Approved Behavior

- Size the export minimap at 15% of output height, bounded to 96-324 pixels.
  This produces a 108-pixel disc at 720p and a 162-pixel disc at 1080p. Browser
  playback sizing is unchanged.
- Show the complete remaining route for the current telemetry segment, using the
  full SavedClip event rather than only the selected export interval.
- Never draw a connector across `BreakBefore`, missing telemetry, implausible GPS
  jumps, recording holes, or disjoint event segments.
- Keep the vehicle marker synchronized to the original event time for every
  exported frame, including exports made from multiple disjoint intervals.
- Add an export-only `Show GPS coordinates under street name` checkbox. It is
  disabled by default and available only when the minimap is selected.
- When enabled, render the current telemetry coordinate on a second plate line as
  invariant-culture decimal latitude and longitude with five fractional digits.
- Keep the existing Location checkbox and whole-job minimap-to-location fallback
  behavior unchanged.

## Architecture

### Shared full-event route

`ExportService` will depend on `IMinimapRouteService` and call
`BuildRouteAsync(clip)` for minimap exports. This is the same route used by browser
playback, so sampling, GPS validation, cache behavior, and `BreakBefore` semantics
remain defined in one place. `ExportMinimapRouteBuilder` will no longer be the
source of the normal export route.

The route JSON keeps event-relative `Seconds` values. It is written into the
per-job HUD directory exactly as today and remains the input to tile preflight and
the Python minimap renderer. The fallback location continues to come from the
event metadata.

### Export-frame to event-time mapping

While extracting front-camera telemetry, export processing already knows both:

- the sample's position in the concatenated export; and
- the sample's position in its original front-camera file.

For each sample, export processing will additionally calculate event-relative
seconds from the matching clip segment start plus the MP4 frame timestamp. A
parallel, frame-aligned route-time value will be resampled with the telemetry.
Each serialized telemetry object will include that value as `routeSeconds`. The
first valid frame after an explicit export cut or telemetry hole will also carry
`routeDiscontinuity: true`.

`MinimapRenderer.render_into` will use finite `routeSeconds` as the route clock,
falling back to output-relative frame time only for older inputs and focused unit
fixtures. Camera smoothing, current-position interpolation, history, active
segment selection, and route-ahead rendering all use the same chosen route clock.
An explicit `routeDiscontinuity`, a non-frame-contiguous clock jump, moving
backward in route time, or crossing `BreakBefore` snaps camera state rather than
interpolating across the discontinuity. It also starts the eight-second history
window at the cut, so skipped footage is not drawn as white history. The cyan
route ahead remains the full active event segment.

Black filler frames remain null telemetry and therefore do not invent a map
position. Multiple export intervals may jump forward or backward through the
event; their route clocks remain correct because each output frame carries its
own event-relative value.

### Optional coordinate plate

Add `IncludeMinimapCoordinates` to `ExportRequest`, export dialog state/result,
`HudRenderRequest`, and the Python command line. Every default is `false`.
`Show GPS coordinates under street name` is visually nested below the minimap
checkbox and disabled when the minimap is off. It does not modify the Location
checkbox or enable the minimap implicitly.

When the flag is enabled, `MinimapRenderer` reads the current frame's valid
telemetry latitude and longitude and adds a smaller, lower-emphasis second line
under the current street name. The plate grows downward while the disc retains
its bottom-left anchor and stays inside the output frame. If the current frame has
no valid coordinate, the second line is omitted without falling back to stale or
event-level coordinates.

## Failure Handling

- Empty full-event route: retain the existing legacy location fallback.
- Tile preflight or renderer failure: retain the existing whole-job legacy
  location fallback, irrespective of the explicit Location checkbox.
- Missing route-time value: retain output-relative behavior for compatibility.
- Invalid coordinate: omit only the optional coordinate line.
- Missing front telemetry in a filler range: render no minimap for those frames.

## Testing

Test-first coverage will prove:

- theme sizing at 480p, 720p, 1080p, and 4K;
- the export coordinate setting defaults off and propagates only when selected;
- route-time values map an exported subrange to the corresponding full-event
  route position;
- disjoint export intervals reset camera/history state, while route breaks never
  gain a connector;
- a route point beyond the exported duration remains available and renders cyan;
- coordinate text is absent by default, present with exactly five decimal places
  when enabled, and omitted for invalid/currently missing telemetry;
- the two-line plate remains inside representative 480p, 720p, and 1080p frames;
- existing minimap fallback, SEI HUD, Location overlay, and browser tests remain
  green.

Verification includes all .NET, JavaScript, and Python suites, the production
frontend build, a clean Docker image rebuild, and real exported-video inspection.
The real export must confirm the smaller disc, cyan geometry beyond the export
window, default-off and enabled-coordinate variants, valid video encoding, and
the absence of connectors across telemetry breaks.

## Out of Scope

- Adding GPS-coordinate controls to browser playback.
- Changing browser minimap size.
- Changing tile provider, map attribution, street matching, route colors, or
  legacy location fallback content.
- Persisting the export coordinate preference outside the existing page state.
