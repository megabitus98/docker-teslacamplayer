// Connects the sync engine to the page: event timeline, telemetry HUD, minimap and Blazor.
import { SyncEngine, segmentAt, toClipSeconds, toStreamSeconds } from "./sync-engine.mjs?v=0.7.1";
import { fetchTelemetry, telemetryAt } from "./sei-parser-interop.js?v=0.7.0";

// The first one shown is the reference clock. Telemetry belongs to the front camera.
const CAMERAS = ["front", "back", "left-repeater", "right-repeater", "left-pillar", "right-pillar"];
const REPORT_MS = 200; // timeline slider and clock; the videos themselves never wait for Blazor
const RETRY_CHECK_MS = 500;
const TELEMETRY_PRELOAD_SECONDS = 15; // at normal speed
const TELEMETRY_RETRY_MS = 5_000;
const MAX_RETRY_MS = 16_000;

export function createEventPlayer(grid, dotnet) {
    const videos = Object.fromEntries(CAMERAS.map(name =>
        [name, grid.querySelector(`.grid-tile[data-camera="${name}"] video`)]));
    const engine = new SyncEngine(videos, { onChange: wake });

    let timeline = null;
    let opening = new AbortController(); // cancelled when another event is opened, or the page is left
    let seekWhenLoaded = 0;
    let frameRequest = 0;
    let retryTimer = 0;
    let lastReport = 0;
    let lastReported = "";

    let hud = null;
    let minimap = null;
    let hudShown = true;
    let minimapShown = true;
    let telemetry = new Map(); // front video url -> data, undefined while loading, null when there is none
    const telemetryRequests = new Map(); // front video url -> AbortController
    let telemetryAvailable = null;
    let rate = 1;
    let shownFrame;
    let shownPosition = 0;
    let minimapJump = true;

    const onVisibility = () => engine.setHidden(document.hidden);
    document.addEventListener("visibilitychange", onVisibility);

    function wake() {
        if (!opening.signal.aborted) {
            frameRequest ||= requestAnimationFrame(frame);
        }
    }

    function frame(now) {
        frameRequest = 0;
        engine.tick();
        if (timeline) {
            showTelemetry();
            report(now);
        }
        if (!engine.idle) {
            wake();
        } else if (engine.reloading) {
            retryTimer ||= setTimeout(() => {
                retryTimer = 0;
                wake();
            }, RETRY_CHECK_MS);
        }
    }

    function report(now) {
        const { playing, buffering } = engine.status();
        const segment = segmentAt(timeline, engine.position);
        const state = `${playing}|${buffering}|${segment?.clipStart}`;
        if (state === lastReported && now - lastReport < REPORT_MS && !engine.idle) {
            return;
        }
        lastReport = now;
        lastReported = state;
        dotnet.invokeMethodAsync(
            "OnPlayerState", toClipSeconds(timeline, engine.position), segment?.clipStart ?? 0, playing, buffering);
    }

    function showTelemetry() {
        const position = engine.position;
        const segment = segmentAt(timeline, position);
        const front = segment?.cameras.front;
        const endsSoon = segment && segment.start + segment.length - position < TELEMETRY_PRELOAD_SECONDS * Math.max(1, rate);
        const next = endsSoon ? timeline.segments[timeline.segments.indexOf(segment) + 1]?.cameras.front : null;
        cancelTelemetry([front?.url, next?.url]);
        loadTelemetry(front?.url);
        loadTelemetry(next?.url);

        const recorded = front ? telemetry.get(front.url) : null; // undefined: still loading, so show nothing
        if (recorded !== undefined && telemetryAvailable !== Boolean(recorded)) {
            telemetryAvailable = Boolean(recorded);
            dotnet.invokeMethodAsync("OnTelemetryAvailable", telemetryAvailable);
        }

        // The front camera's file starts `offset` after the segment does.
        const seconds = front ? Math.max(0, position - segment.start - front.offset) : 0;
        const data = recorded ? telemetryAt(recorded, seconds) : null;
        minimapJump ||= Math.abs(position - shownPosition) > 1 || !data;
        shownPosition = position;
        if (data === shownFrame) {
            return;
        }
        shownFrame = data;
        if (hudShown) {
            hud?.updateTelemetry(data);
        }
        if (minimapShown && minimap) {
            if (data) {
                minimap.updateTelemetry(data, segment.clipStart + seconds, minimapJump);
                minimapJump = false;
            } else {
                minimap.clearTelemetry();
            }
        }
    }

    function loadTelemetry(url) {
        if (!url || telemetry.has(url)) {
            return;
        }
        const cache = telemetry;
        const request = new AbortController();
        const askAgain = () => {
            cache.delete(url);
            wake();
        };
        cache.set(url, undefined);
        telemetryRequests.set(url, request);
        fetchTelemetry(url, request.signal).then(data => {
            cache.set(url, data);
            wake();
        }, error => {
            if (request.signal.aborted) {
                askAgain();
                return;
            }
            console.warn(`Telemetry of ${url} could not be loaded: ${error.message}`);
            setTimeout(askAgain, TELEMETRY_RETRY_MS);
        });
    }

    /**
     * Dragging the slider passes minutes that nobody looks at. Their requests would keep the browser's connections
     * and the server's disk busy while the videos of the new position wait.
     */
    function cancelTelemetry(except = []) {
        for (const [url, request] of telemetryRequests) {
            if (!except.includes(url)) {
                request.abort();
                telemetryRequests.delete(url);
            }
        }
    }

    /** Tries until the server answers, as the videos do: it may be restarting. */
    async function fetchTimeline(path, signal) {
        for (let retryIn = 1_000; ; retryIn = Math.min(retryIn * 2, MAX_RETRY_MS)) {
            let refused = false;
            let problem;
            try {
                const response = await fetch(`Api/EventTimeline?path=${encodeURIComponent(path)}`, { signal });
                if (response.ok) {
                    return await response.json();
                }
                refused = response.status < 500;
                problem = response.status;
            } catch (error) {
                problem = error.message; // no connection, or it broke in the middle of the answer
            }
            signal.throwIfAborted();
            dotnet.invokeMethodAsync("OnPlayerState", seekWhenLoaded, 0, engine.status().playing, !refused);
            if (refused) {
                throw new Error(`The event could not be opened (${problem})`);
            }
            console.warn(`The event could not be opened yet (${problem})`);
            await new Promise(resolve => {
                setTimeout(resolve, retryIn);
                signal.addEventListener("abort", resolve);
            });
            signal.throwIfAborted();
        }
    }

    function redrawTelemetry() {
        shownFrame = undefined;
        minimapJump = true;
        wake();
    }

    return {
        async load(path) {
            // The browser has six connections per server. Requests of an event that was only clicked past
            // would keep them busy while the one that is wanted waits.
            opening.abort();
            opening = new AbortController();
            const { signal } = opening;
            timeline = null;
            seekWhenLoaded = 0;
            cancelTelemetry();
            telemetry = new Map();
            telemetryAvailable = null;
            hud?.updateTelemetry(null);
            minimap?.openEvent(path);
            engine.load({}, 0);
            try {
                const loaded = await fetchTimeline(path, signal);
                signal.throwIfAborted();
                timeline = loaded;
            } catch (error) {
                if (signal.aborted) {
                    return; // another event was picked meanwhile
                }
                throw error;
            }
            // Telemetry first: it is small, and the videos are about to occupy the browser's connections.
            loadTelemetry(timeline.segments[0]?.cameras.front?.url);
            engine.load(timeline.videos, timeline.length, toStreamSeconds(timeline, seekWhenLoaded));
            redrawTelemetry();
        },
        play: () => engine.play(),
        pause: () => engine.pause(),
        seek(clipSeconds) {
            if (timeline) {
                engine.seek(toStreamSeconds(timeline, clipSeconds));
            } else {
                seekWhenLoaded = clipSeconds;
            }
        },
        setRate(value) {
            rate = value;
            engine.setRate(value);
        },
        setVisible(names) {
            engine.setVisible(names);
            wake();
        },
        setHud(instance, shown) {
            hud = instance;
            hudShown = shown;
            redrawTelemetry();
        },
        setMinimap(instance, shown) {
            minimap = instance;
            minimapShown = shown;
            redrawTelemetry();
        },
        dispose() {
            opening.abort();
            cancelTelemetry();
            cancelAnimationFrame(frameRequest);
            clearTimeout(retryTimer);
            document.removeEventListener("visibilitychange", onVisibility);
            engine.dispose();
        }
    };
}
