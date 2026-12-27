# Release notes

Each section header `## vX.Y.Z` matches a git tag. The release pipeline
extracts the matching section verbatim and uses it as the release body.
If no section matches the tag, the pipeline falls back to a short
default template plus the auto-generated commit list.

---

## v1.0.2

One fix for the minimap. What is new in 1.0, with the map of all events and the player for the phone, is in [the notes of v1.0.0](https://github.com/megabitus98/docker-teslacamplayer/blob/main/RELEASE_NOTES.md#v100).

- **The minimap shows the route of the whole event** — the car sometimes starts its next one-minute file a few seconds late. The blue line ended there and went on only when the video reached the next file. Now it goes on through such a pause, in the player and in exports. Where recording or GPS is missing for longer there is a gap in the line, and the route after it is shown too.

The route of an event is read again the first time you open it after the update. On hard disks its line can take some seconds to appear, once.

From v1.0.1 on, releases come as Docker images only, without packages for Windows, Linux and macOS. To run the player without Docker, build it yourself: see [Portable Distribution Builds](https://github.com/megabitus98/docker-teslacamplayer#portable-distribution-builds).

## v1.0.1

One fix, for the first start after the update to 1.0. What is new in 1.0, with the map of all events and the player for the phone, is in [the notes of v1.0.0](https://github.com/megabitus98/docker-teslacamplayer/blob/main/RELEASE_NOTES.md#v100).

- **The event list answers during the first start** — the first start reads the location of every event for the map. With thousands of events on a slow or busy disk, the event list could stay without an answer until that was done, in one case for about 9 minutes. Now it can be used all the time.

If v1.0.0 has already finished its first start for you, nothing changes: the locations are stored and are not read again.

## v1.0.0

The first 1.0: a map of all your events and a player made for the phone, on top of the rebuilt playback, the faster library and the many bug fixes of v0.7.0.

Coming from v0.6.0 or older? Please read [the notes of v0.7.0](https://github.com/megabitus98/docker-teslacamplayer/blob/main/RELEASE_NOTES.md#v070) before you update: for example, deleting events is off by default since then.

### Map of all events

- **Where everything happened** — the new map button in the top bar shows all events on one map: a heat map from far away, then groups with their number of events, then a dot for each event. Click a place to list its events, and click an event there to open it.
- The event filter can be changed in the map too. It is the same one as in the event list.
- Drives in RecentClips, encrypted events and events without GPS are not on the map. Its title bar says how many events have no location.
- The background comes from `tiles.openfreemap.org`, as in the minimap: your browser asks it for the tiles of the area you look at. Without internet the events are shown on a dark background.
- The first start after the update reads the location of every event once, in the background. For a large library on hard disks this can take a few minutes; until then the map shows what is there so far. You can go back to v0.7.0 with the same database.

### On the phone

- **The cameras fill the screen** — held upright, the front camera takes the full width and the others lie in rows below it. Held sideways, the cameras are on the left and the controls on the right. Tap a camera to see it large.
- **The timeline follows your finger** wherever you touch it. The buttons are large enough for a thumb and lie at the bottom of the screen.
- **The event list** closes when you pick an event. The calendar opens with its own button, and the filter fits on the screen.
- **Settings, exports and the export history** fill the screen, with their buttons always in reach. A finished export can be watched right away with "Watch".
- **Faster start** — the page downloads a quarter less, opens the event first and loads the rest after it. Until then it says that it is loading, instead of staying white.
- **iPhone and iPad:** the pictures of an event appear by themselves, not only after the first Play. The list, the settings and the history open at once while the videos load; before, they could wait for many seconds.
- **iPhone with iOS 27:** Safari runs pages with an `http://` address several times slower, on purpose. Behind a reverse proxy with an `https://` address the player starts much faster. The `http://` address keeps working.
- The layout on a computer is unchanged.

## v0.7.0

Playback is rebuilt so that all cameras run on one clock. Opening events, browsing the library and exporting are much faster, above all on a NAS with hard disks. A check of the whole project also fixed about a hundred bugs, most of them old.

### Please read before you update

- **Export clean-up** — earlier versions deleted every file older than `EXPORT_RETENTION_HOURS` in the export folder, not only exports. If that folder held other files (your own videos, the clip index, the settings), they were deleted too. Now only files made by the app are removed.
- **Decrypted cache** — the same was true for the size limit of the decrypted cache when `DECRYPTED_CACHE_PATH` pointed to the clips folder or to a shared folder. Now only decrypted copies are removed.
- **Deleting events is off by default** — to keep the delete button, set `ENABLE_DELETE=true` or switch it on in Settings. If you have already set it, nothing changes.
- Reload a page that was open during the update. Until then it cannot start exports or change anything.
- The first start adds indexes to the database, which takes up to a minute for a large library, and then runs one refresh by itself. You can go back to v0.6.0 with the same database.
- If you changed `TESLA_REFRESH_TOKEN` in docker-compose before this update and the old token still wins, reset the token once in Settings.

### Playback

- **Cameras stay together** — all cameras now start, pause, resume and seek as one. When one camera has to wait for data, the others wait with it instead of running ahead and staying seconds apart.
- **Same moment in every tile** — Tesla closes the files of one minute at the same instant but opens them up to a second apart. Cameras are now lined up by that shared end, in the player and in exports.
- **No stops between minutes** — the server hands out each camera of an event as one continuous video. Nothing is re-encoded and nothing is written to disk. Recording gaps are skipped, as before.
- **Telemetry on the right frame** — in clips where the car drove off or parked, the HUD, map and export overlays could show values from up to half a minute away.
- **Six cameras in Chrome** — their streams used all connections that a browser opens to one server, so everything else had to wait. They are now sent in parts.
- After a server restart or a network error, playback goes on by itself, also for an event that was just being opened.
- Playback pauses while the browser tab is in the background.
- **Safari** — playback often stopped after a second or two, because Apple's player loads the car's files in pieces of a whole minute. They are now announced in pieces of about a second.
- The HUD shows the real speed in reverse instead of 0, and the pedal bar no longer jumps to 40, 80 or 100 % when the pedal is only touched.
- After another event is opened, the map no longer shows the place and route of the previous one. It also appears when its route could not be loaded or the connection is slow.

### Library

- **RecentClips are in the event list**, one entry per drive. They can be played and exported, but not deleted from the app.
- **The boxes of the event filter work** — Honk, Saved, Other, Object detection and Acceleration detection each show or hide their own events. Clips saved from the car's launcher or by voice count as Saved.
- Refresh, a filter change and saving settings keep the event you are watching. Previous and Next always work.
- Links to an event and "Open Event" in the export history open every event, not only recent ones.
- Two events with the same folder name, for example a decrypted copy next to the encrypted original, are two entries now.
- A refresh while the media share is not mounted no longer empties the index, also in the Docker image.
- One folder that cannot be read no longer stops the indexing, and an indexing that was interrupted continues after a restart. A new installation fills its list by itself.
- A damaged `clips.db` is kept as `clips.db.corrupt` and filled again by itself.
- Events in the recycle bin or in the snapshots of a network share are left out, like every folder whose name starts with a dot.
- Folders with `+` or `%` in their name work.
- Clip lengths stored by the first releases are corrected once.

### Deleting

- Only the event you were asked about is ever deleted. Before, pressing Enter and then clicking Delete twice could delete the newest event as well.
- A wrong path sent to the API can no longer delete the whole library.
- The decrypted copy of an encrypted event is deleted with it.

### Exports

- An export contains every camera that has video in the selected range, wherever the playhead stands.
- Exports no longer go black for almost a second at every minute; the last picture stays.
- A camera file that begins late or ends early no longer brings the cameras of an export apart.
- In long exports the HUD and map fell behind the picture, by 0.8 s after ten minutes.
- Exports with HUD and map overlays take about a third of the time when the processor encodes.
- Exports with 2560x1440 and three columns always failed, and those with five cameras had a green tile.
- The HUD no longer covers a camera name, the speed is rounded as in the player, and the location box shows where the car is, not where the event was.
- Chinese, Japanese and Korean street names are readable.
- After a server restart the page says that the export was stopped, and a new one can be started. Unfinished files are removed.
- Refused or failed exports show the reason, for example a full disk or too little memory.
- MOV exports with a minimap keep their location and "Open Event".
- Hardware encoders that refuse very small pictures should now be used (not tested on such a card), and the log says why one is not used.
- The resolution "Original (auto)" is now called "Auto (1920 x 1080)", which is what it always was.

### Encrypted clips and settings

- The Tesla login is no longer lost when you close the page during a renewal, when the disk is full, when you restart, or when two devices open the page at once.
- A new `TESLA_REFRESH_TOKEN` replaces the stored one as soon as Tesla accepts it. Removing the token in Settings disconnects the account.
- Events that were decrypted before open without a Tesla connection, and the page no longer asks again and again to connect the account.
- When some cameras cannot be decrypted, the page says how many and why. An outage at Tesla is no longer reported as an expired session.
- Without `DECRYPTED_CACHE_PATH`, decrypted clips now really go to `/config/decrypted`. Before, they were lost with every update.
- The settings file is replaced in one step, so a full disk can no longer empty it, and only its owner can read it.
- The settings dialog opens by itself when the clips folder is missing or invalid, shows its values at once and no longer overwrites what you type.
- Quotes around a value in docker-compose, such as `ENABLE_DELETE="true"`, no longer make the app ignore it.

### On a phone and in other languages

- The newest event opens by itself, and all buttons, the filter, the speed menu and the event list can be reached.
- Timeline and export markers are at the right place in browsers set to German, Romanian, French and other languages. Dates are shown in English for everybody.
- The speed menu works on a touch screen. Before, a tap closed the menu without changing the speed.
- A click anywhere closes the filter and the speed menu, and Esc closes dialogs.

### Installation

- After the update the page reloads itself once if the browser still has the old version.
- The container no longer creates folders in an empty `/media` and no longer changes the owner of files in the export folder.
- `docker-compose.yaml` works on x86-64 and arm64 and takes your TeslaCam folder from `TESLACAM_PATH` in `.env`.
- The portable packages work when they are started from another folder, and their Linux instructions work on current systems.
- Libraries with known security advisories (Microsoft.AspNetCore, SQLite) are updated.
- An image or package that you build yourself shows its real version instead of 1.0.0.0.
- Other websites that are open in the same browser can no longer follow or cancel your exports.
- The documentation now says clearly that there is no login.
- The second Dockerfile in `TeslaCamPlayer/src`, which was never the released image, is removed.

### Speed

- The event list, calendar and filters answer from memory instead of reading the whole index for every request.
- Opening an event no longer scans the whole library. Map routes are stored next to the index database, so a second visit is immediate; they are removed together with the event.
- Clicking quickly through events cancels everything the skipped ones were still loading.
- A library refresh reads only what changed.
- The page itself does less: no work while paused, fewer redraws while playing, and it starts without waiting for fonts or the map.

### For users of the HTTP API

`GET Api/GetClips?refreshCache=true` still works. The web page now uses `POST Api/StartRefresh`, `GET Api/GetClip`, `GET Api/EventTimeline` and `GET Api/EventVideo`. `GetClipsPaged`, `GetAvailableDates` and `GetClipIndexByDate` accept `kinds`.

## v0.6.0

Adds a live, game-style telemetry minimap to playback and exports, with a
full-event route view and resilient fallbacks for recordings or systems that
cannot render the map.

### Highlights

- **Live playback minimap** — a compact rotating street map follows the car,
  draws recent travel in white and the full remaining active route in cyan,
  and labels the current and nearby streets. The map adapts to grid and
  fullscreen layouts without covering the footage.
- **Export minimap** — burn the same map into exported MP4/MOV files. Export
  routes use the complete event even when only a few seconds or several
  disjoint intervals are selected, and never draw false connectors across
  telemetry gaps or cuts.
- **Optional export coordinates** — a new export-only option adds five-decimal
  GPS coordinates beneath the street name. It is disabled by default.
- **Smaller export footprint** — the export minimap is now 15% of output
  height (clamped to 96-324 px), keeping it subordinate to the incident
  footage while browser playback retains its responsive sizing.

### Reliability and safety

- Front-camera SEI remains the authoritative map telemetry even when the
  front camera tile is omitted from an export.
- Normal one-minute recording seams stay continuous; true telemetry gaps,
  explicit export cuts and route discontinuities reset map state cleanly.
- Missing GPS, unavailable map assets, tile failures and renderer failures
  fall back to the legacy location overlay instead of leaving a broken or
  retrying map.
- Long and GPS-jittered routes are spatially bounded without turning the cyan
  line into disconnected dashes. Browser and export render the same active
  route topology and stop at event boundaries.
- TileJSON and vector-tile downloads are size-bounded before their response
  bodies are materialized.
- Clean production images include the MapLibre browser assets and all Python
  renderer dependencies for both amd64 and arm64.

### Fixes

- Playback speed now remains selected when playback advances to the next
  segment or seeks across segment boundaries.
- Timeline scrubs, jumps and seek controls reset minimap smoothing so the map
  snaps to the selected moment rather than gliding from stale telemetry.
- Map failure remains stable until the user explicitly toggles the map off and
  on to retry; telemetry updates no longer cause a fallback/retry loop.

### Attribution

Exports containing map tiles carry OpenFreeMap/OpenStreetMap attribution in
their MP4 metadata. The project documentation includes the OpenStreetMap
copyright URL.

### Compatibility

No migration or configuration change is required. The minimap and existing
legacy location overlay are independently selectable. GPS coordinates are
opt-in and export-only; existing export API clients continue to work because
the new field defaults to false.

## v0.5.2

### Fixes

- Playback speed now stays at the selected rate when playback advances to
  the next segment of the same clip. Cross-segment timeline seeks preserve
  the selected rate as well, instead of replacing the video at `1x`.

### Compatibility

No migration or configuration change is required.

## v0.5.1

Hardware-accelerated exports plus a wave of quality-of-life features
inspired by the Sentry Studio feature set.

### Highlights

- **Hardware-accelerated export** — exports now use GPU encoding when a
  working encoder is available (Apple VideoToolbox, NVIDIA NVENC, Intel
  QuickSync, VAAPI — probed once at startup with a real test encode, not
  just listed capabilities). Decode uses `-hwaccel auto` the same way. If
  a hardware encode fails mid-export, the export automatically retries
  once on CPU. `EXPORT_HWACCEL=off` restores the exact previous
  software-only pipeline. VAAPI/QuickSync need `--device /dev/dri`;
  NVENC needs `--gpus all` — see the README.
- **Time & date format settings** — `TIME_FORMAT` (12h/24h) and
  `DATE_FORMAT` (four layouts) drive every clock in the UI *and* the
  timestamp burned into exports, so the video always matches the screen.
- **Event-trigger camera highlight** — the camera that fired the event
  gets an amber dot in its tile label, so you look at the right footage
  first. Exports carry the same mark: a round amber dot inside the
  label chip of the trigger camera.
- **Export overlays match the UI** — camera labels in exports are now
  the same dark chips the player shows, drawn inside the footage
  instead of on the letterbox bars.
- **Faster review** — playback speeds now go up to 4x.
- **Glass chrome** — the app bar, drawer and control bar get a
  frosted-glass blur (`UI_BLUR_PX`, 0 disables it entirely).
- **Update notification** — the app checks GitHub for a newer release at
  most once per day and shows a badge on the version number linking to
  the release. `UPDATE_CHECK=false` disables the outbound call
  completely.

### Fixes

- Camera labels stay inside the video frame when a tile letterboxes,
  instead of floating over the black bars, and no longer flash scaled
  text during the fullscreen animation.
- Event-list rows keep a visible gap between hover/active highlights.
- The telemetry HUD's speed block no longer touches the video content
  below the HUD strip.

### Compatibility

No migration required. All new settings default to the previous behavior
or a gentle extension of it; `EXPORT_HWACCEL=off` reproduces the previous
export pipeline byte for byte. Air-gapped setups: the update check fails
silently and never surfaces an error. Portable builds that use a
system-installed ffmpeg now need ffmpeg 6.1 or newer (the export label
chips use per-side box borders).

## v0.5.0

Export several moments from one event into a single video, plus a defect
sweep across the export pipeline, the timeline and the build.

### Highlights

- **Multi-interval export** — pick more than one range on the timeline and
  get **one** file. Drag the markers to a range, press **Add interval** to
  commit it, repeat. Committed ranges show as green bands on the timeline
  and as deletable chips, and the duration readout is the sum of what will
  actually be exported, not the span it covers. Intervals are joined with a
  hard cut, sorted and merged if they overlap.
- Each interval keeps **its own burned-in wall clock**, so the timestamp
  jumps to the correct time at every join instead of counting straight
  through the gaps. Telemetry HUD and GPS follow the same way.
- A camera missing from one of the selected ranges no longer freezes its
  tile on the last frame for the rest of the export — the gap is filled
  with black of exactly the right length so all tiles stay in sync.

### Fixes

- Exports could silently lose up to a second off the end. The HUD overlay
  determines output length, and with non-whole-frame ranges it came out
  fractionally shorter than the video, so ffmpeg trimmed the video and
  still reported success.
- Telemetry HUD could show the wrong speed and GPS for the remainder of an
  export: if a segment failed to parse mid-selection, every later reading
  was placed early by that segment's duration. The output clock now cannot
  be skipped.
- Timeline markers no longer stick to the cursor. Releasing the mouse
  outside the timeline left the marker dragging, so the next hover — with
  no button held — moved it.
- The timeline slider now seeks when driven by the keyboard. Arrow/Home/
  End moved the thumb without moving the video, which then snapped back.
- Parsed telemetry is capped at 10 cached segments in the browser. Scrubbing
  a long Sentry event previously pinned every segment it touched (~1 MB
  each) for the lifetime of the page.
- Local and non-Windows builds no longer compile with the Windows platform
  define. On macOS this selected a Windows `ffprobe.exe` that cannot run, so
  a clip the native MP4 parser could not read was dropped from the index
  instead of falling back. `linux-arm` / `linux-musl-arm` publishes were
  affected the same way.

### Internal

- Interval and frame-grid arithmetic extracted to `ExportInterval` /
  `ExportTiming` and covered by the repo's first unit tests (27).
- Dead code removed (`ExtractSeiMessagesForTimeRange`, an unread timeline
  field) and the ffprobe registration collapsed to a single Windows /
  non-Windows branch.
- The protobuf C# for the telemetry schema is now generated from
  `SeiMetadata.proto` at build time instead of being checked in, so editing
  the schema can no longer leave the generated code silently stale. The
  generated output is byte-identical to the file it replaced.
- The camera filter is compared by value rather than field by field, and
  the audit artifacts from the architecture sweep were removed now that
  every item in them has landed.
- Container images are built on every pull request. Previously the images
  were only ever built during a release, so a build break could not surface
  until after the tag existed — which is exactly how an arm64-only failure
  slipped through: it left macOS, the unit tests and the amd64 image all
  green.

### Compatibility

No migration required. The export API keeps the existing
`startTimeUtc`/`endTimeUtc` fields — a request without the new `intervals`
list behaves exactly as before — so older clients keep working.

## v0.4.0

Server-side SEI telemetry and a wave of long-standing bug fixes from the
architecture audit.

### Highlights

- **Server-side SEI telemetry** — new `/Api/SeiData` endpoint parses the
  per-frame HUD telemetry on the server. The browser HUD now fetches a
  small JSON payload instead of re-downloading the entire MP4 for every
  clip it plays, and the protobufjs CDN dependency is gone — the player
  now works fully offline / self-contained.

### Fixes

- Failed or in-progress exports no longer surface as completed downloads:
  ffmpeg writes to a temp name that is renamed only on success, and
  partial files are cleaned up on failure.
- Deleting an event now removes it from the clip index immediately
  instead of leaving a stale entry until the next full refresh.
- Export progress broadcasts are throttled (250 ms) like refresh
  progress, instead of firing on every ffmpeg progress line.
- API error responses no longer leak raw exception text.
- `ClipsService` is now a proper singleton — the ffprobe concurrency
  gate is app-wide as intended.
- HUD throttle-pedal heuristic unified across renderers (live playback
  and export previously disagreed), and the export HUD no longer
  re-inflates genuinely low pedal values to 100 %.

### Compatibility

No DB migration required; API and client remain backward compatible.
Clips without embedded SEI telemetry (pre-2026 firmware) behave as
before — the HUD simply stays hidden.

## v0.3.0

Adds native decryption of **encrypted TeslaCam clips** (firmware 2026.20+)
and a WebUI settings dialog for managing configuration without editing
environment variables.

### Highlights

- **Encrypted clip decryption** — clips Tesla encrypts on newer firmware
  (`EncryptedClips/`) are indexed with a lock badge and decrypted on
  demand when opened, using your Tesla account. Decrypted clips are
  cached under `/config/decrypted` (LRU-evicted, 10 GB cap by default).
- **Tesla account connection** — connect once with a refresh token
  (set-and-forget, auto-rotates) or paste a short-lived access token for
  a quick try. Configure it in **Settings → Tesla account** or via
  `TESLA_REFRESH_TOKEN` / `TESLA_ACCESS_TOKEN`.
- **WebUI settings dialog** — manage app configuration in the browser
  with persistent storage; environment variables still take precedence.
  Speed-unit changes now update the SEI HUD live without a full reinit.
- **Export supports encrypted clips** — exporting an encrypted event now
  decrypts it first instead of producing a black video.

### Compatibility

No DB migration required; the existing `clips.db` is reused. Decryption
is opt-in — without a Tesla token the app behaves exactly as before, and
encrypted clips simply show as locked.

### Artifacts

- **Docker (multi-arch amd64 / arm64)**:
  - `docker.io/megabitus/teslacamplayer:0.3.0`
  - `ghcr.io/megabitus98/teslacamplayer:0.3.0`
- **Windows x64**: `TeslaCamPlayer-0.3.0-Windows-x64.zip`
- **Linux x64**: `TeslaCamPlayer-0.3.0-Linux-x64.tar.gz`
- **Linux arm64**: `TeslaCamPlayer-0.3.0-Linux-arm64.tar.gz`
- **macOS x64**: `TeslaCamPlayer-0.3.0-macOS-x64.tar.gz`
- **macOS arm64**: `TeslaCamPlayer-0.3.0-macOS-arm64.tar.gz`

Self-contained archives bundle the .NET runtime; you still need
`ffmpeg` / `ffprobe` on `PATH` (and `python3` + `Pillow` if you use
the HUD renderer).

---

## v0.2.0

First release after the indexing-performance overhaul. On large
libraries the cold-cache "scan for new media" pass is **roughly 32%
faster** (now disk-bound on spinning arrays) and warm-cache refreshes
are effectively instant.

### Highlights

- **Native MP4 parser** replaces the per-file `ffprobe` process spawn —
  reads the `mvhd` atom directly with a single tail-first disk read.
  `ffprobe` is kept as a fallback for files the parser can't read.
- **Refresh is no longer O(N²)** — the per-batch full cache rebuild
  and the per-clip `Directory.Exists` check are gone. Incremental
  refreshes merge results in-place instead of reloading the entire DB.
- **No more double full-refresh on cold start** — the incremental pass
  is skipped when the DB is empty.
- **SQLite tuned for write throughput** during indexing
  (`synchronous=NORMAL`, `temp_store=MEMORY`, 20 MiB page cache).
- **SignalR refresh-status broadcasts throttled** to ~4 Hz instead of
  firing per file (previously thousands of frames per scan).
- **Regex updated** to accept event folders with truncated timestamps
  (e.g. `RecentClips/2025-12-22/...`) — picks up the upstream fix from
  TylerB260 while preserving pillar camera support.
- **New release pipeline** publishes a multi-arch Docker image
  (`amd64` + `arm64`) to Docker Hub and GHCR, plus self-contained
  binaries for Windows, Linux, and macOS.

### Compatibility

No DB migration or configuration change required. The existing
`clips.db` is reused as-is; the first refresh on the new version uses
the cached entries.

### Artifacts

- **Docker (multi-arch amd64 / arm64)**:
  - `docker.io/megabitus/teslacamplayer:0.2.0`
  - `ghcr.io/megabitus98/teslacamplayer:0.2.0`
- **Windows x64**: `TeslaCamPlayer-0.2.0-Windows-x64.zip`
- **Linux x64**: `TeslaCamPlayer-0.2.0-Linux-x64.tar.gz`
- **Linux arm64**: `TeslaCamPlayer-0.2.0-Linux-arm64.tar.gz`
- **macOS x64**: `TeslaCamPlayer-0.2.0-macOS-x64.tar.gz`
- **macOS arm64**: `TeslaCamPlayer-0.2.0-macOS-arm64.tar.gz`

Self-contained archives bundle the .NET runtime; you still need
`ffmpeg` / `ffprobe` on `PATH` (and `python3` + `Pillow` if you use
the HUD renderer).
