// The HUD and the minimap in the page: how often they draw, on a fake clock and a fake page.
import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import { initializeMinimap } from "../wwwroot/js/dashcam/minimap-interop.js";

const FRAME_MS = 1000 / 60;
let now = 0;
let frames = new Map();
let resizeObservers = [];
let map = null;

function element() {
    const classes = new Set();
    const node = {
        writes: 0,
        children: [],
        hidden: false,
        clientWidth: 0,
        style: { setProperty: () => node.writes++ },
        classList: {
            add: name => classes.add(name),
            remove: name => classes.delete(name),
            contains: name => classes.has(name),
            toggle: (name, on) => on ? classes.add(name) : classes.delete(name)
        },
        append: (...nodes) => node.children.push(...nodes),
        appendChild: child => node.children.push(child),
        replaceChildren: () => node.children.length = 0,
        remove() {},
        querySelector: () => node.icon ??= element()
    };
    let text = "";
    Object.defineProperty(node, "textContent", { get: () => text, set: value => { text = String(value); node.writes++; } });
    return node;
}

const find = (node, className) => node.className?.split(" ").includes(className)
    ? node
    : node.children.map(child => find(child, className)).find(Boolean);
const writes = node => node.writes + node.children.reduce((sum, child) => sum + writes(child), 0) + (node.icon?.writes ?? 0);

class FakeMap {
    calls = { jumpTo: 0, setData: 0, resize: 0 };
    handlers = {};
    sources = {};

    constructor(view) { map = this; this.view = view; }
    on(name, handler) { this.handlers[name] = handler; }
    jumpTo(view) { this.calls.jumpTo++; this.view = view; }
    resize() { this.calls.resize++; }
    remove() {}
    getBounds() { return null; }
    getCanvas() { return { clientWidth: 0, clientHeight: 0 }; }
    getSource(id) { return this.sources[id] ??= { setData: data => { this.calls.setData++; this.sources[id].data = data; } }; }
}

Object.assign(globalThis, {
    window: globalThis,
    document: { hidden: false, addEventListener() {}, createElement: element, getElementById: () => null, head: element(), body: element(), readyState: "complete" },
    getComputedStyle: () => ({ position: "absolute" }),
    maplibregl: { Map: FakeMap },
    ResizeObserver: class {
        constructor(callback) { this.callback = callback; resizeObservers.push(this); }
        observe(target) { this.target = target; }
        disconnect() {}
    },
    requestAnimationFrame: callback => { frames.set(callback, callback); return callback; },
    cancelAnimationFrame: callback => frames.delete(callback)
});
globalThis.performance.now = () => now;
(0, eval)(readFileSync(new URL("../wwwroot/js/dashcam/sei-hud.js", import.meta.url), "utf8"));

/** Lets time pass; the callback runs before every frame, as the video player does. Returns the frames used. */
function run(milliseconds, beforeFrame = () => {}) {
    let used = 0;
    for (const end = now + milliseconds; now < end;) {
        now += FRAME_MS;
        beforeFrame();
        const due = [...frames.values()];
        frames = new Map();
        used += due.length;
        due.forEach(callback => callback(now));
    }
    return used;
}

function newMinimap() {
    frames = new Map();
    resizeObservers = [];
    map = null;
    const container = element();
    const minimap = initializeMinimap(container, {});
    minimap.setVisible(true);
    return { minimap, container };
}

function openMinimap() {
    const opened = newMinimap();
    opened.minimap.setRoute(route(44), "a");
    map.handlers.load();
    return opened;
}

const route = latitude =>
    ({ points: Array.from({ length: 100 }, (_, i) => ({ seconds: i, latitude: latitude + i * 1e-4, longitude: 26, heading: 0 })) });
const routeLine = () => JSON.stringify([map.sources["minimap-route-ahead"].data, map.sources["minimap-route-history"].data]);
const isFallback = container => find(container, "sei-minimap").classList.contains("is-fallback");

const drive = (minimap, seconds) =>
    minimap.updateTelemetry({ latitudeDeg: 44 + seconds * 1e-4, longitudeDeg: 26, headingDeg: 0, vehicleSpeedMps: 11 }, seconds);

test("minimap_paused_stopsDrawingOnTheLastPosition", () => {
    const { minimap } = openMinimap();
    let seconds = 10;
    run(2000, () => drive(minimap, seconds += FRAME_MS / 1000));
    run(4000);

    const { jumpTo, setData } = map.calls;
    assert.equal(run(1000), 0, "no animation frames while nothing moves");
    assert.deepEqual([map.calls.jumpTo, map.calls.setData], [jumpTo, setData]);
    assert.ok(Math.abs(map.view.center[1] - (44 + seconds * 1e-4)) < 2e-6, "the map ended where the car is");
});

test("minimap_playing_followsEveryFrameButRedrawsTheRouteFiveTimesASecond", () => {
    const { minimap } = openMinimap();
    let seconds = 10;
    run(1000, () => drive(minimap, seconds += FRAME_MS / 1000));
    const before = { ...map.calls };
    run(1000, () => drive(minimap, seconds += FRAME_MS / 1000));

    assert.ok(map.calls.jumpTo - before.jumpTo >= 50, "smooth camera");
    const routeUpdates = (map.calls.setData - before.setData) / 2; // the part ahead and the part behind
    assert.ok(routeUpdates >= 4 && routeUpdates <= 6, `${routeUpdates} route updates`);
});

test("minimap_slowTraffic_stillMoves_withoutMoreRouteUpdates", () => {
    const { minimap } = openMinimap();
    drive(minimap, 10);
    run(5000);
    const before = map.calls.setData;
    let seconds = 10;
    run(5000, () => drive(minimap, seconds += FRAME_MS / 1000 / 40)); // 0.3 m/s

    assert.ok(Math.abs(map.view.center[1] - (44 + seconds * 1e-4)) < 3e-6);
    const routeUpdates = (map.calls.setData - before) / 2;
    assert.ok(routeUpdates <= 26, `${routeUpdates} route updates in 5 s`);
});

test("minimap_reverse_turnsWithTheCar", () => {
    const { minimap } = openMinimap();
    let headingDeg = 90;
    const reverse = () => minimap.updateTelemetry(
        { latitudeDeg: 44.001, longitudeDeg: 26, headingDeg, vehicleSpeedMps: -2 }, 10);
    run(300, reverse);
    headingDeg = 177;
    run(3000, reverse);

    assert.ok(Math.abs(map.view.bearing - 177) < 1, `bearing ${map.view.bearing}`);
});

test("minimap_seekWhilePaused_isDrawn", () => {
    const { minimap } = openMinimap();
    drive(minimap, 10);
    run(5000);
    minimap.updateTelemetry({ latitudeDeg: 44.008, longitudeDeg: 26, headingDeg: 0, vehicleSpeedMps: 11 }, 80, true);
    run(100);

    assert.ok(Math.abs(map.view.center[1] - 44.008) < 1e-9);
});

test("minimap_routeArrivingAfterTheTelemetry_keepsThePosition", () => {
    const { minimap } = openMinimap();
    drive(minimap, 40);
    minimap.setRoute({ points: [{ seconds: 0, latitude: 44, longitude: 26, heading: 0 }, { seconds: 99, latitude: 44.0099, longitude: 26, heading: 0 }] });
    run(100);

    assert.ok(Math.abs(map.view.center[1] - 44.004) < 1e-9);
});

test("minimap_withoutGps_keepsSayingSo_whenItIsHiddenAndShownAgain", () => {
    frames = new Map();
    const container = element();
    const minimap = initializeMinimap(container, {});
    minimap.setVisible(true);
    let timeout = null;
    const { setTimeout: original } = globalThis;
    globalThis.setTimeout = callback => { timeout = callback; return 1; };
    minimap.setRoute({ points: [], fallbackLocation: "Main Street" });
    globalThis.setTimeout = original;
    timeout();
    const reason = () => find(container, "sei-minimap__fallback-secondary").textContent;
    assert.equal(reason(), "GPS unavailable");
    minimap.clearTelemetry(); // what the player does when the map is shown again
    assert.equal(reason(), "GPS unavailable");
});

test("minimap_withoutAnyPlace_isMarked_soThatAPhoneLeavesItOut", t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const isUnknown = route => {
        const { minimap, container } = newMinimap();
        minimap.setRoute(route);
        t.mock.timers.tick(3_000);
        assert.equal(isFallback(container), true);
        return find(container, "sei-minimap").classList.contains("is-unknown");
    };

    assert.equal(isUnknown({ points: [] }), true);
    assert.equal(isUnknown({ points: [], fallbackLocation: "Main Street" }), false);
});

const at50 = { latitudeDeg: 50.001, longitudeDeg: 26, headingDeg: 90, vehicleSpeedMps: 11 };

test("minimap_anotherEvent_isNeverShownOnTheRouteOfTheLastOne", t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const { minimap, container } = openMinimap();
    drive(minimap, 10);
    run(500);
    assert.match(routeLine(), /44\.0/);

    minimap.openEvent("b");
    run(500);
    assert.ok(Math.abs(map.view.center[1] - 44) > 1, "the old place is gone at once");
    assert.doesNotMatch(routeLine(), /44\.0/);
    t.mock.timers.tick(5_000);
    assert.equal(isFallback(container), false, "a route that takes long is not an event without GPS");

    minimap.updateTelemetry(at50, 10, true);
    run(500);
    assert.ok(Math.abs(map.view.center[1] - 50.001) < 1e-9, "the telemetry knows the new place before the route does");

    minimap.setRoute(route(50), "b");
    assert.ok(Math.abs(map.view.center[1] - 50.001) < 1e-9, "no detour over the start of the route");
    run(500);
    assert.ok(Math.abs(map.view.center[1] - 50.001) < 1e-9);
    assert.match(routeLine(), /50\.0/);
});

test("minimap_routeThatIsFasterThanThePlayer_isKept", () => {
    const { minimap } = openMinimap();
    drive(minimap, 10);
    minimap.setRoute(route(50), "b");
    minimap.openEvent("b");
    minimap.updateTelemetry(at50, 10, true);
    run(500);

    assert.ok(Math.abs(map.view.center[1] - 50.001) < 1e-9);
    assert.match(routeLine(), /50\.0/);
});

test("minimap_routeThatComesLate_doesNotReplaceTheStreetThatTheMapKnows", () => {
    const { minimap, container } = newMinimap();
    const street = () => find(container, "sei-minimap__street").textContent;
    minimap.updateTelemetry(at50, 10, true);
    Object.assign(map, {
        getCanvas: () => ({ clientWidth: 148, clientHeight: 148 }),
        project: ([x, y]) => ({ x, y }),
        unproject: ({ x, y }) => ({ lng: x, lat: y }),
        queryRenderedFeatures: () =>
            [{ properties: { name: "Side Street" }, geometry: { type: "LineString", coordinates: [[0, 74], [148, 74]] } }]
    });
    map.handlers.load();
    run(2000);
    assert.equal(street(), "Side Street");

    minimap.setRoute({ ...route(50), fallbackLocation: "Main Street, Town" }, "a");
    assert.equal(street(), "Side Street");

    minimap.openEvent("b");
    assert.equal(street(), "");
});

test("minimap_loadsTheRouteOfTheEventThatIsShown_andSaysWhereItIsWithoutOne", async t => {
    const requests = [];
    t.mock.method(globalThis, "fetch", (url, { signal }) => new Promise((resolve, reject) => {
        requests.push({ url, signal, answer: body => resolve({ ok: true, json: async () => body }), fail: () => resolve({ ok: false, status: 500 }) });
        signal.addEventListener("abort", () => reject(signal.reason));
    }));
    const { minimap, container } = newMinimap();
    const first = minimap.loadRoute("/clips/a b", "Main Street");
    assert.equal(requests[0].url, "Api/MinimapRoute?clipDirectoryPath=%2Fclips%2Fa%20b");

    const second = minimap.loadRoute("/clips/c", "Side Street");
    assert.equal(requests[0].signal.aborted, true, "it must not hold a connection for an event that is gone");
    await first;
    assert.equal(map, null);
    requests[1].answer(route(50));
    await second;
    map.handlers.load();
    assert.match(routeLine(), /50\.0/);

    const third = minimap.loadRoute("/clips/d", "Side Street");
    requests[2].fail();
    await third;
    assert.equal(find(container, "sei-minimap__street").textContent, "Side Street");
    assert.doesNotMatch(routeLine(), /50\.0/);

    minimap.loadRoute("/clips/e");
    minimap.dispose();
    assert.equal(requests[3].signal.aborted, true);
});

test("minimap_routeThatCannotBeLoaded_stillGivesAMapFromTheTelemetry", t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const { minimap, container } = newMinimap();
    minimap.openEvent("a");
    minimap.setRoute({ points: [], fallbackLocation: "Main Street" }, "a");
    t.mock.timers.tick(3_000);
    assert.equal(isFallback(container), true, "nothing to show yet");

    minimap.updateTelemetry(at50, 10, true); // it can be late too: the server was away
    assert.equal(isFallback(container), false);
    assert.deepEqual([map.view.center, map.view.bearing], [[26, 50.001], 90], "no tiles of any other place are loaded");
    map.handlers.load();
    run(200);
    assert.ok(Math.abs(map.view.center[1] - 50.001) < 1e-9);
});

test("minimap_tilesInABackgroundTab_getTheirTimeWhenTheTabIsShown", t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    const listeners = [];
    t.mock.method(document, "addEventListener", (type, listener) => listeners.push(listener));
    const { minimap, container } = newMinimap();
    document.hidden = true;
    minimap.setRoute(route(44), "a");
    t.mock.timers.tick(60_000);
    assert.equal(isFallback(container), false, "a hidden page loads no tiles");

    document.hidden = false;
    listeners.forEach(listener => listener());
    t.mock.timers.tick(9_000);
    assert.equal(isFallback(container), false, "a slow connection needs a while");
    t.mock.timers.tick(1_000);
    assert.equal(isFallback(container), true);
});

test("minimap_withoutInternet_saysSoAtOnce", () => {
    const { minimap, container } = newMinimap();
    minimap.setRoute(route(44), "a");
    map.handlers.error({ sourceId: "openmaptiles", tile: {}, error: new Error("one tile is missing") });
    assert.equal(isFallback(container), false);
    map.handlers.error({ sourceId: "openmaptiles", error: new Error("Failed to fetch") });
    assert.equal(isFallback(container), true);
});

test("minimap_unchangedVisibility_doesNothing", () => {
    const { minimap } = openMinimap();
    run(5000);
    const { resize } = map.calls;
    for (let i = 0; i < 10; i++) {
        minimap.setVisible(true);
        run(FRAME_MS);
    }

    assert.equal(map.calls.resize, resize);
});

test("minimap_northBadge_isPlacedWithoutReadingTheLayout", () => {
    const { minimap, container } = openMinimap();
    const disc = find(container, "sei-minimap__disc");
    Object.defineProperty(disc, "clientWidth", { get: () => assert.fail("forces a layout in every frame") });
    resizeObservers.find(observer => observer.target === disc).callback([{ contentRect: { width: 148 } }]);
    minimap.updateTelemetry({ latitudeDeg: 44.001, longitudeDeg: 26, headingDeg: 90, vehicleSpeedMps: 11 }, 10, true);
    run(100);

    // Heading east: north is on the left edge, 60 px from the centre of the 148 px disc.
    assert.equal(find(container, "sei-minimap__north").style.transform, "translate(-50%, -50%) translate(-60.0px, 60.0px)");
});

test("minimap_growsWhilePaused_drawsTheRouteForTheNewSize", () => {
    const { minimap, container } = openMinimap();
    drive(minimap, 10);
    run(5000);
    const { setData } = map.calls;
    const disc = find(container, "sei-minimap__disc");
    resizeObservers.find(observer => observer.target === disc).callback([{ contentRect: { width: 215 } }]);
    run(100);

    assert.ok(map.calls.setData > setData);
});

function openHud() {
    frames = new Map();
    const container = element();
    const hud = window.SeiHud.mount({ videoEl: container, useMph: false });
    return { hud, container, root: container.children[0] };
}

const telemetry = { vehicleSpeedMps: 10, steeringWheelAngle: 90, gearState: 1, acceleratorPedalPosition: 20 };

test("hud_showsTheTelemetryAtOnce", () => {
    const { hud, root } = openHud();
    assert.ok(root.classList.contains("sei-hud-hidden"));

    hud.update(telemetry);
    assert.ok(!root.classList.contains("sei-hud-hidden"));
    assert.equal(find(root, "speed-val").textContent, "36");
    assert.equal(find(root, "gear-chip").textContent, "D");
    assert.equal(find(root, "wheel-chip").icon.style.transform, "rotate(90deg)");

    hud.update(null);
    assert.ok(root.classList.contains("sei-hud-hidden"));
});

test("hud_pedalPosition_isAlreadyInPercent", () => {
    const { hud, root } = openHud();
    const fill = {};
    find(root, "throttle").style.setProperty = (name, value) => { fill[name] = value; };
    hud.update({ ...telemetry, acceleratorPedalPosition: 0.8 }); // Tesla writes steps of 0.4 %

    assert.equal(fill["--fill"], "0.8%");
});

test("hud_reverse_showsHowFastTheCarMoves", () => {
    const { hud, root } = openHud();
    hud.update({ ...telemetry, vehicleSpeedMps: -2, gearState: 2 });

    assert.equal(find(root, "speed-val").textContent, "7");
    assert.equal(find(root, "gear-chip").textContent, "R");
});

test("hud_unchangedTelemetry_writesNothingToThePage", () => {
    const { hud, root } = openHud();
    hud.update(telemetry);
    const before = writes(root);
    for (let i = 0; i < 10; i++) {
        hud.update({ ...telemetry });
    }

    assert.equal(writes(root), before);
});

test("hud_wheelTurnsSmoothly_thenTheAnimationStops", () => {
    const { hud, root } = openHud();
    hud.update({ ...telemetry, steeringWheelAngle: 0 });
    hud.update(telemetry);
    const angle = () => Number(/rotate\((.*)deg\)/.exec(find(root, "wheel-chip").icon.style.transform)[1]);
    run(FRAME_MS * 3);
    assert.ok(angle() > 0 && angle() < 90, `${angle()} is on the way`);
    run(1000);

    assert.equal(angle(), 90);
    assert.equal(run(1000), 0, "no animation frames while nothing moves");
});
