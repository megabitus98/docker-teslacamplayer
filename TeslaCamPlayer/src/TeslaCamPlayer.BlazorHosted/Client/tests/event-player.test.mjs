// The event player on a fake page: which telemetry belongs to the picture, and what happens between two events.
import test from "node:test";
import assert from "node:assert/strict";
import { createEventPlayer } from "../wwwroot/js/dashcam/event-player.js";

class FakeVideo {
    src = ""; currentTime = 0; readyState = 4; paused = true; seeking = false; ended = false; error = null;
    buffered = { length: 0 };
    play() { this.paused = false; return Promise.resolve(); }
    pause() { this.paused = true; }
    load() {}
    removeAttribute() { this.src = ""; }
    listeners = {};
    addEventListener(type, listener) { this.listeners[type] = listener; }
    removeEventListener() {}
}

function setup() {
    let frame = null;
    const requests = [];
    Object.assign(globalThis, {
        document: { hidden: false, addEventListener() {}, removeEventListener() {} },
        requestAnimationFrame: callback => { frame = callback; return 1; },
        cancelAnimationFrame: () => { frame = null; },
        fetch: (url, { signal } = {}) => new Promise((resolve, reject) => {
            signal?.addEventListener("abort", () => reject(new DOMException("left", "AbortError")));
            requests.push({
                url: decodeURIComponent(url), signal,
                answer: body => resolve({ ok: true, status: 200, json: async () => body }),
                refuse: status => resolve({ ok: false, status }),
                drop: () => reject(new TypeError("Failed to fetch"))
            });
        })
    });
    const videos = { front: new FakeVideo(), back: new FakeVideo() };
    const calls = [];
    const shown = [];
    const player = createEventPlayer(
        { querySelector: selector => videos[selector.match(/"(.+?)"/)[1]] ?? new FakeVideo() },
        { invokeMethodAsync: (...call) => calls.push(call) });
    player.setHud({ updateTelemetry: data => shown.push(data?.speed ?? null) }, true);
    const settle = async () => {
        for (let i = 0; i < 5; i++) {
            await new Promise(resolve => setImmediate(resolve));
            const callback = frame;
            frame = null;
            callback?.(performance.now());
        }
    };
    const runFrame = () => {
        const callback = frame;
        frame = null;
        callback?.(performance.now());
    };
    const request = part => requests.findLast(r => r.url.includes(part));
    return { player, videos, calls, shown, requests, request, settle, frame: runFrame, waitsForFrame: () => frame !== null };
}

const minute = (name, clipStart, start, offset = 0) =>
    ({ clipStart, start, length: 60, cameras: { front: { url: `/Api/Video/${name}.mp4`, offset } } });
const event = (name, ...segments) =>
    ({ length: segments.length * 60, segments, videos: { front: `/${name}/front`, back: `/${name}/back` } });
const telemetry = (...speeds) =>
    ({ frames: speeds.map(speed => speed === null ? null : { speed }), frameStartsMs: speeds.map((_, i) => i * 1000) });

const hour = name => event(name, ...Array.from({ length: 60 }, (_, i) => minute(`${name}${i}.`, i * 60, i * 60)));

async function open({ player, request, settle }, name, timeline) {
    const loaded = player.load(name);
    await settle();
    request(`EventTimeline?path=${name}`).answer(timeline);
    await loaded;
    await settle();
}

test("telemetry follows the front camera's own file, which starts later than the minute", async () => {
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0, 0.5)));
    page.request("SeiData/one").answer(telemetry(10, 11, 12, 13));
    await page.settle();
    page.player.seek(2.6); // 2.1 s into the front file
    await page.settle();
    assert.equal(page.shown.at(-1), 12);
    page.player.seek(2.4); // 1.9 s
    await page.settle();
    assert.equal(page.shown.at(-1), 11);
});

test("no values of the old position stay on screen while those of the new one load", async () => {
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0), minute("two", 70, 60)));
    page.request("SeiData/one").answer(telemetry(10));
    await page.settle();
    assert.equal(page.shown.at(-1), 10);
    page.player.seek(75);
    await page.settle();
    assert.equal(page.shown.at(-1), null);
    page.request("SeiData/two").answer(telemetry(20));
    await page.settle();
    assert.equal(page.shown.at(-1), 20);
});

test("opening another event clears the telemetry at once and cancels what the old one still loads", async () => {
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0)));
    page.request("SeiData/one").answer(telemetry(10));
    await page.settle();
    const skipped = page.player.load("b");
    await page.settle();
    assert.equal(page.shown.at(-1), null);
    const loaded = page.player.load("c");
    await page.settle();
    assert.equal(page.request("path=b").signal.aborted, true);
    await skipped; // not an error
    page.request("path=c").answer(event("c", minute("three", 0, 0)));
    await loaded;
    assert.equal(page.videos.front.src, "/c/front");
});

test("a paused page with a broken camera looks after it a few times a second, not with every frame", async () => {
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0)));
    page.request("SeiData/one").answer({ frames: [] });
    await page.settle();
    const { setTimeout: original } = globalThis;
    const timers = [];
    globalThis.setTimeout = (callback, delay) => timers.push([callback, delay]);
    page.videos.back.error = { code: 2 };
    page.videos.back.listeners.error();
    page.frame();
    page.frame();
    globalThis.setTimeout = original;
    assert.equal(page.waitsForFrame(), false, "nothing moves");
    assert.equal(timers.length, 1);
    timers[0][0]();
    assert.equal(page.waitsForFrame(), true, "the timer looks again");
});

test("the minimap hears which event is opened, before anything of the new one is shown", async () => {
    const page = setup();
    const map = [];
    page.player.setMinimap({
        openEvent: path => map.push(path), updateTelemetry: data => map.push(data.speed), clearTelemetry: () => map.push(null)
    }, true);
    await open(page, "a", event("a", minute("one", 0, 0)));
    page.request("SeiData/one").answer(telemetry(10));
    await page.settle();
    page.player.load("b");
    assert.deepEqual(map, ["a", null, 10, "b"]);
});

test("a seek made while the event is still opening is not lost", async () => {
    const page = setup();
    const loaded = page.player.load("a");
    page.player.seek(80);
    await page.settle();
    page.request("path=a").answer(event("a", minute("one", 0, 0), minute("two", 70, 60)));
    await loaded;
    assert.equal(page.videos.front.currentTime, 70, "10 s into the second minute; the 10 s gap is not in the video");
    await open(page, "b", event("b", minute("three", 0, 0)));
    assert.equal(page.videos.front.currentTime, 0, "it belongs to one event only");
});

test("an event that is opened while the server restarts loads by itself, and says meanwhile that it waits", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    t.mock.method(console, "warn", () => {});
    const page = setup();
    const loaded = page.player.load("a");
    page.player.play();
    page.player.seek(12);
    await page.settle();
    page.request("path=a").drop();
    await page.settle();
    assert.deepEqual(page.calls.at(-1), ["OnPlayerState", 12, 0, true, true], "playing, but waiting");
    t.mock.timers.tick(1_000);
    await page.settle();
    page.request("path=a").refuse(502);
    await page.settle();
    t.mock.timers.tick(1_999);
    await page.settle();
    assert.equal(page.requests.length, 2, "not all the time");
    t.mock.timers.tick(1);
    await page.settle();
    page.request("path=a").answer(event("a", minute("one", 0, 0)));
    await loaded;
    await page.settle();
    assert.equal(page.videos.front.src, "/a/front");
    assert.deepEqual([page.videos.front.currentTime, page.videos.front.paused], [12, false]);
    assert.deepEqual(page.calls.at(-1).slice(3), [true, false], "playing, not waiting any more");
});

test("another event ends the waiting for one that did not open", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    t.mock.method(console, "warn", () => {});
    const page = setup();
    const first = page.player.load("a");
    page.request("path=a").refuse(503);
    await page.settle();
    const second = page.player.load("b");
    await first; // at once, not after the pause between two tries
    t.mock.timers.tick(60_000);
    await page.settle();
    assert.deepEqual(page.requests.map(r => r.url.slice(-1)), ["a", "b"]);
    page.request("path=b").answer(event("b", minute("two", 0, 0)));
    await second;
    assert.equal(page.videos.front.src, "/b/front");
});

test("an event that the server refuses is not asked for again", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    t.mock.method(console, "warn", () => {});
    const page = setup();
    const loaded = assert.rejects(page.player.load("a"), /404/);
    page.request("path=a").refuse(502);
    await page.settle();
    t.mock.timers.tick(1_000);
    await page.settle();
    page.request("path=a").refuse(404);
    await loaded;
    assert.equal(page.calls.at(-1)[4], false, "nothing to wait for");
    t.mock.timers.tick(60_000);
    await page.settle();
    assert.equal(page.requests.length, 2);
});

test("dragging the slider loads the telemetry of the minute it stops at, not of all it passes", async () => {
    const page = setup();
    await open(page, "a", hour("a"));
    page.request("SeiData/a0.").answer(telemetry(10));
    await page.settle();
    const dragTo = async seconds => {
        page.player.seek(seconds);
        page.videos.front.seeking = page.videos.back.seeking = false;
        await page.settle();
    };
    for (let i = 1; i <= 9; i++) {
        await dragTo(i * 60 + 5);
    }
    const loading = () => page.requests.filter(r => r.url.includes("SeiData") && !r.signal.aborted).map(r => r.url.match(/a(\d+)/)[1]);
    assert.deepEqual(loading(), ["9"]);
    await dragTo(5 * 60 + 5);
    page.request("SeiData/a5.").answer(telemetry(50));
    await page.settle();
    assert.equal(page.shown.at(-1), 50, "a minute that was cancelled can come back");
    await dragTo(5);
    assert.equal(page.shown.at(-1), 10, "what was loaded is kept");
});

test("telemetry that failed to load is asked for again, and is not taken for a drive without any", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    t.mock.method(console, "warn", () => {});
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0)));
    page.request("SeiData/one").refuse(502);
    await page.settle();
    assert.equal(page.calls.some(([method]) => method === "OnTelemetryAvailable"), false);
    t.mock.timers.tick(5_000);
    await page.settle();
    page.request("SeiData/one").answer(telemetry(10));
    await page.settle();
    assert.equal(page.shown.at(-1), 10);
});

test("at 4x the telemetry of the next minute is loaded four times as early", async () => {
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0), minute("two", 60, 60)));
    page.request("SeiData/one").answer(telemetry(10));
    page.player.seek(10);
    await page.settle();
    assert.equal(page.request("SeiData/two"), undefined);
    page.player.setRate(4);
    page.player.seek(11);
    await page.settle();
    assert.ok(page.request("SeiData/two"));
});

test("a page that was left gets no more calls, and nothing keeps running", async t => {
    t.mock.timers.enable({ apis: ["setTimeout"] });
    t.mock.method(console, "warn", () => {});
    const page = setup();
    await open(page, "a", event("a", minute("one", 0, 0)));
    const calls = page.calls.length;
    page.player.dispose();
    await page.settle();
    t.mock.timers.tick(60_000);
    await page.settle();
    assert.equal(page.request("SeiData/one").signal.aborted, true);
    assert.equal(page.calls.length, calls);
    assert.equal(page.waitsForFrame(), false);
});
