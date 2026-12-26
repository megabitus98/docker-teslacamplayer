import assert from "node:assert/strict";
import test from "node:test";
import { SyncEngine, segmentAt, toClipSeconds, toStreamSeconds } from "../wwwroot/js/dashcam/sync-engine.mjs";

// Minimal <video>: plays against a shared fake clock, buffers up to `bufferedTo`, seeks take `seekMs`.
class FakeVideo {
    constructor(world, { bufferedTo = 1000, seekMs = 40, speed = 1 } = {}) {
        Object.assign(this, {
            world, bufferedTo, seekMs, speed, duration: 100, playbackRate: 1, paused: true, seeking: false,
            error: null, listeners: {}, time: 0, seeks: [], plays: 0, source: "", networkState: 2, lazy: false, shy: false, startMs: 0,
            dataAt: 0, footageUntil: Infinity
        });
        world.videos.push(this);
    }
    get src() { return this.source; }
    set src(value) { this.source = value; this.error = null; this.time = this.soughtTo = 0; this.paused = true; }
    // Chrome also says so after a seek behind the last frame of a video that is longer than its footage.
    get ended() { return this.time >= Math.min(this.duration, this.soughtTo > this.footageUntil ? this.footageUntil : Infinity); }
    get readyState() {
        if (!this.source || this.error) return 0;
        if (this.lazy || this.world.now < this.dataAt) return 1;
        if (this.seeking) return 1;
        if (this.shy) return 2;
        return this.time < Math.min(this.bufferedTo, this.duration) - 0.05 ? 4 : 2;
    }
    get buffered() { return { length: 1, start: () => 0, end: () => this.bufferedTo }; }
    get currentTime() { return this.time; }
    set currentTime(value) {
        // Behind the last frame Chrome reports where it was sent to, but the end of the video after a second time.
        const again = value > this.footageUntil && value === this.soughtTo;
        this.soughtTo = value;
        this.time = again ? this.duration : Math.min(value, this.duration);
        this.seeks.push(value);
        this.seeking = true;
        this.seekDone = this.world.now + this.seekMs;
    }
    play() {
        if (this.ended) this.currentTime = 0; // as the HTML standard says
        this.plays++;
        if (this.paused) this.movesAt = this.world.now + this.startMs;
        this.paused = false;
        this.lazy = false;
        return Promise.resolve();
    }
    pause() { this.paused = true; }
    load() { this.error = null; this.time = 0; }
    removeAttribute(name) { if (name === "src") this.source = ""; }
    addEventListener(type, fn) { (this.listeners[type] ??= []).push(fn); }
    removeEventListener(type, fn) { this.listeners[type] = (this.listeners[type] ?? []).filter(l => l !== fn); }
    fail() { this.error = { code: 2 }; for (const fn of this.listeners.error ?? []) fn({ target: this }); }
    advance(ms) {
        if (this.seeking && this.world.now >= this.seekDone) this.seeking = false;
        if (!this.paused && !this.seeking && this.source && !this.error && this.world.now >= Math.max(this.movesAt, this.dataAt)) {
            this.time = Math.min(this.time + ms / 1000 * this.playbackRate * this.speed, this.bufferedTo, this.duration);
        }
    }
}

function setup(options = {}, cameras = ["front", "back", "left"]) {
    const world = { now: 0, videos: [] };
    const videos = Object.fromEntries(cameras.map(name => [name, new FakeVideo(world, options[name])]));
    const engine = new SyncEngine(videos, { now: () => world.now });
    world.run = (ms, step = 16) => {
        for (let elapsed = 0; elapsed < ms; elapsed += step) {
            world.now += step;
            for (const video of world.videos) video.advance(step);
            engine.tick();
        }
    };
    world.spread = () => {
        const times = Object.values(videos).map(v => v.time);
        return Math.max(...times) - Math.min(...times);
    };
    engine.load(Object.fromEntries(cameras.map(name => [name, `/${name}.mp4`])), 100);
    world.run(200);
    return { world, videos, engine };
}

test("all cameras start in the same turn, only after every one of them has data", () => {
    const { world, videos, engine } = setup({ back: { bufferedTo: 0 } });
    engine.play();
    world.run(500);
    assert.ok(Object.values(videos).every(v => v.paused), "nobody runs ahead of a camera without data");
    assert.equal(engine.status().buffering, true);
    videos.back.bufferedTo = 1000;
    world.run(32);
    assert.ok(Object.values(videos).every(v => !v.paused));
    world.run(1000);
    assert.ok(world.spread() < 0.005);
    assert.equal(engine.status().buffering, false);
});

test("a camera that runs dry stops the others, and all resume together at the same moment", () => {
    const { world, videos, engine } = setup({ back: { bufferedTo: 3 } });
    engine.play();
    world.run(5000);
    const waitingAt = Object.values(videos).map(v => v.time);
    world.run(1000);
    assert.deepEqual(Object.values(videos).map(v => v.time), waitingAt, "nobody moves while one waits");
    assert.ok(world.spread() < 0.1, `spread while waiting ${world.spread()}`);
    videos.back.bufferedTo = 1000;
    world.run(1000);
    assert.ok(Object.values(videos).every(v => !v.paused));
    world.run(1500);
    assert.ok(world.spread() < 0.02, `spread after resuming ${world.spread()}`);
});

test("slow drift is corrected by speed only, without a seek or a pause", () => {
    const { world, videos, engine } = setup({ left: { speed: 0.99 } });
    engine.play();
    world.run(200);
    const seeksBefore = videos.left.seeks.length;
    world.run(20000);
    assert.ok(world.spread() < 0.04, `spread ${world.spread()}`);
    assert.equal(videos.left.seeks.length, seeksBefore);
    assert.equal(videos.front.playbackRate, 1, "the reference camera keeps the exact speed");
});

test("pausing leaves every camera on the same instant", () => {
    const { world, videos, engine } = setup({ left: { speed: 0.97 } });
    engine.play();
    world.run(3000);
    videos.left.time -= 0.03;
    engine.pause();
    world.run(300);
    assert.ok(Object.values(videos).every(v => v.paused));
    assert.ok(world.spread() < 0.001, `spread ${world.spread()}`);
});

test("repeated pause and resume does not add up to a drift", () => {
    const { world, videos, engine } = setup();
    engine.play();
    for (let i = 0; i < 10; i++) {
        world.run(700);
        engine.pause();
        videos.back.time += 0.01; // browsers do not stop all elements in the same instant
        world.run(150);
        engine.play();
    }
    world.run(100);
    assert.ok(world.spread() < 0.005, `spread ${world.spread()}`);
});

test("scrubbing coalesces: only the newest position is loaded after the running seek", () => {
    const { world, videos, engine } = setup({ front: { seekMs: 100 } });
    const before = videos.front.seeks.length;
    for (let t = 1; t <= 40; t++) engine.seek(t);
    assert.equal(videos.front.seeks.length - before, 1);
    world.run(400);
    assert.deepEqual(videos.front.seeks.slice(before), [1, 40]);
    assert.equal(engine.position, 40);
});

test("a seek while playing resumes playback from the new position", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(500);
    engine.seek(50);
    world.run(1000);
    assert.ok(Object.values(videos).every(v => !v.paused && v.time > 50.5));
    assert.ok(world.spread() < 0.005);
});

test("the chosen speed applies to every camera and survives seeks and pauses", () => {
    const { world, videos, engine } = setup();
    engine.setRate(2);
    engine.play();
    world.run(500);
    engine.seek(30);
    world.run(300);
    engine.pause();
    engine.play();
    world.run(300);
    assert.ok(Object.values(videos).every(v => Math.abs(v.playbackRate - 2) < 0.05));
});

test("a hidden camera neither plays nor blocks the others, and joins in sync when shown", () => {
    const { world, videos, engine } = setup({ back: { bufferedTo: 0 } });
    engine.setVisible(["front", "left"]);
    engine.play();
    world.run(4000);
    assert.ok(videos.front.time > 3.5);
    assert.ok(videos.back.paused);
    videos.back.bufferedTo = 1000;
    engine.setVisible(["front", "left", "back"]);
    while (videos.back.paused && world.now < 10_000) world.run(16);
    assert.ok(world.now < 5000, "joins within a second");
    assert.ok(world.spread() < 0.02, `spread in its very first frame ${world.spread()}`);
    assert.ok(!videos.front.paused, "the others never stopped");
});

test("a camera that needs longer than expected to join aims further ahead instead of joining late", () => {
    const { world, videos, engine } = setup({ back: { seekMs: 900 } });
    engine.setVisible(["front", "left"]);
    engine.play();
    world.run(1000);
    engine.setVisible(["front", "left", "back"]);
    while (videos.back.paused && world.now < 20_000) world.run(16);
    assert.ok(world.now < 6000);
    assert.ok(world.spread() < 0.02, `spread ${world.spread()}`);
});

test("a camera that gets no data for a long time is left behind and catches up later", () => {
    const { world, videos, engine } = setup({ back: { bufferedTo: 2 } });
    engine.play();
    world.run(2500);
    assert.ok(videos.front.paused, "first it waits");
    world.run(12000);
    assert.ok(!videos.front.paused && videos.front.time > 3, "but not forever");
    videos.back.bufferedTo = 1000;
    world.run(3000);
    assert.ok(world.spread() < 0.03, `spread ${world.spread()}`);
});

test("a camera whose stream breaks is reloaded and rejoins without stopping the others", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    videos.left.fail();
    world.run(300);
    assert.ok(!videos.front.paused);
    world.run(4000);
    assert.equal(videos.left.error, null);
    assert.ok(world.spread() < 0.03, `spread ${world.spread()}`);
});

test("the reference camera is reloaded where the others are, not at the start of the event", () => {
    const { world, videos, engine } = setup();
    engine.seek(50);
    engine.play();
    world.run(1000);
    videos.front.seeks.length = 0;
    videos.front.fail();
    world.run(1000);
    assert.ok(videos.front.seeks[0] > 50, `sent to ${videos.front.seeks}`);
});

test("the reference camera failing does not stop playback", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    videos.front.load = () => {}; // never recovers
    videos.front.fail();
    world.run(3000);
    assert.ok(videos.back.time > 3.5 && !videos.back.paused);
});

test("playback stops at the end and play starts the event again", () => {
    const { world, videos, engine } = setup();
    engine.seek(99);
    world.run(100);
    engine.play();
    world.run(2000);
    assert.deepEqual([engine.status().playing, engine.position], [false, 100]);
    engine.play();
    world.run(500);
    assert.ok(videos.front.time < 1 && !videos.front.paused);
});

test("a seek to the end while playing stops there instead of starting over", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(500);
    engine.seek(100);
    world.run(500);
    assert.equal(engine.status().playing, false);
    assert.ok(Object.values(videos).every(v => v.paused && v.time === 100), "play() on an ended video would jump to 0");
});

test("at 4x the last check before the end can be further away: play starts the event again there, too", () => {
    const { world, videos, engine } = setup();
    engine.setRate(4);
    engine.seek(95.013);
    engine.play();
    world.run(3000);
    assert.equal(engine.status().playing, false);
    engine.play();
    world.run(1000);
    assert.ok(videos.front.time > 1 && videos.front.time < 5, `at ${videos.front.time}`);
});

test("a seek to the end does not start over in browsers that never say they could play", () => {
    const { world, videos, engine } = setup();
    for (const video of Object.values(videos)) Object.assign(video, { shy: true, networkState: 1 });
    engine.play();
    world.run(1000);
    engine.seek(100);
    const { plays } = videos.front;
    world.run(1000);
    assert.deepEqual([videos.front.time, videos.front.plays], [100, plays]);
});

test("a camera that is shown just before the end keeps the last picture instead of starting over", () => {
    for (let start = 96.7; start < 96.8; start += 0.01) {
        const { world, videos, engine } = setup();
        engine.setVisible(["front", "left"]);
        engine.setRate(4);
        engine.seek(start);
        engine.play();
        world.run(600);
        engine.setVisible(["front", "back", "left"]);
        world.run(2000);
        assert.deepEqual([videos.back.time, videos.back.seeks.includes(0)], [100, false]);
    }
});

for (const short of ["front", "back"]) test(`an event goes on behind the end of the ${short} camera's footage`, () => {
    const { world, videos, engine } = setup({ [short]: {} });
    videos[short].footageUntil = 70;
    engine.seek(80);
    world.run(300);
    engine.play();
    world.run(5000);
    const others = Object.entries(videos).filter(([name]) => name !== short).map(([, v]) => v);
    assert.ok(others.every(v => !v.paused && v.time > 84), `at ${others.map(v => v.time)}`);
    assert.equal(videos[short].plays, 0, "it keeps its last picture instead of starting over");
    engine.seek(20);
    world.run(2000);
    assert.ok(Object.values(videos).every(v => !v.paused && v.time > 21), "all are back before that point");
    assert.ok(world.spread() < 0.02);
});

for (const short of ["front", "back"]) test(`a ${short} camera whose video ends while the event goes on does not stop the others`, () => {
    const { world, videos, engine } = setup();
    videos[short].duration = 60;
    engine.seek(58);
    world.run(300);
    engine.play();
    world.run(8000);
    assert.ok(engine.status().playing && videos.left.time > 64, `at ${videos.left.time}`);
});

test("play does not claim to play when the only camera that is shown has no footage left", () => {
    const { world, videos, engine } = setup();
    videos.back.footageUntil = 40;
    engine.setVisible(["back"]);
    engine.seek(60);
    world.run(300);
    engine.play();
    world.run(300);
    assert.equal(engine.status().playing, false);
    engine.setVisible(["front", "back"]);
    engine.play();
    world.run(1000);
    assert.ok(videos.front.time > 60.5 && engine.status().playing, "with another camera there is something to play");
});

test("a camera without footage stays out of it after a fullscreen round trip", () => {
    const { world, videos, engine } = setup();
    videos.back.footageUntil = 40;
    engine.seek(60);
    world.run(300);
    engine.setVisible(["front"]);
    engine.setVisible(["front", "back", "left"]);
    world.run(300);
    const { plays } = videos.front;
    engine.play();
    world.run(1000);
    assert.equal(videos.front.plays, plays + 1, "the others start once and keep going");
    assert.equal(videos.back.plays, 0);
    assert.ok(videos.front.time > 60.7, `front at ${videos.front.time}`);
});

test("playback goes on when cameras are shown again after a moment without any", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    engine.setVisible([]);
    world.run(1000);
    engine.setVisible(["front", "back"]);
    world.run(1000);
    assert.ok(videos.front.time > 1.8, `front at ${videos.front.time}`);
    assert.ok(Math.abs(videos.front.time - videos.back.time) < 0.005);
});

test("playback goes on by itself after an outage that hit every camera", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    const cameras = Object.values(videos);
    const outage = () => cameras.filter(v => v.src && !v.error).forEach(v => v.fail());
    for (let i = 0; i < 60; i++) {
        outage();
        world.run(200);
    }
    world.run(20_000);
    assert.ok(cameras.every(v => !v.paused), "all play again");
    assert.ok(world.spread() < 0.03, `spread ${world.spread()}`);
});

for (const [still, other] of [["back", "front"], ["front", "back"]])
    test(`a ${still} camera whose clock never moves is left behind instead of stopping everyone for ever`, () => {
        const { world, videos, engine } = setup({ [still]: { speed: 0 } }); // says that it has data
        engine.play();
        world.run(15_000);
        const from = videos[other].time;
        world.run(20_000);
        assert.ok(videos[other].time > from + 19, `${other} only went on for ${videos[other].time - from} s`);
        videos[still].speed = 1;
        world.run(40_000);
        assert.ok(!videos[still].paused && world.spread() < 0.03, `${still} came back, spread ${world.spread()}`);
    });

test("one camera without data costs the full wait once, not with every seek and pause", () => {
    const { world, videos, engine } = setup({ back: { bufferedTo: 0 } });
    engine.play();
    world.run(11_000);
    assert.ok(!videos.front.paused);
    engine.seek(50);
    world.run(3500);
    assert.ok(videos.front.time > 50.2, `after the seek at ${videos.front.time}`);
    engine.pause();
    world.run(500);
    engine.play();
    const from = videos.front.time;
    world.run(3500);
    assert.ok(videos.front.time > from + 0.2);
    videos.back.bufferedTo = 1000;
    world.run(5000);
    assert.ok(!videos.back.paused && world.spread() < 0.03, "and it still comes back");
});

test("a camera that joins while the others play is woken up if the browser loads nothing before play()", () => {
    const { world, videos, engine } = setup();
    engine.setVisible(["front"]);
    engine.load({ front: "/b.mp4", back: "/c.mp4" }, 100);
    engine.play();
    world.run(1000);
    Object.assign(videos.back, { lazy: true, networkState: 1 });
    engine.setVisible(["front", "back"]);
    world.run(6000);
    assert.ok(!videos.back.paused && Math.abs(videos.front.time - videos.back.time) < 0.03, `back at ${videos.back.time}`);
});

test("a returning camera is not missed when the page draws only 15 times a second", () => {
    const { world, videos, engine } = setup();
    engine.play();
    for (let i = 0; i < 20; i++) {
        engine.setVisible(["front"]);
        world.run(1000, 66);
        engine.setVisible(["front", "back", "left"]);
        world.run(700, 66);
        assert.ok(!videos.back.paused && !videos.left.paused, `round ${i}`);
    }
});

test("a camera that becomes the reference while it is being corrected plays at the exact speed", () => {
    const { world, videos, engine } = setup({ back: { speed: 0.9 } });
    engine.play();
    world.run(3000);
    assert.notEqual(videos.back.playbackRate, 1);
    engine.setVisible(["back"]);
    world.run(200);
    assert.equal(videos.back.playbackRate, 1);
});

test("one correction is one change of speed: WebKit loses time with every change", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    videos.back.time -= 0.15;
    const rates = [];
    let rate = videos.back.playbackRate;
    Object.defineProperty(videos.back, "playbackRate", { get: () => rate, set: value => rates.push(rate = value) });
    world.run(3000);
    assert.equal(rates.length, 2, `${rates}`);
    assert.ok(world.spread() < 0.02);
});

test("cameras that are not shown load nothing until they are", () => {
    const { world, videos, engine } = setup();
    engine.setVisible(["back"]);
    engine.load({ front: "/b-front.mp4", back: "/b-back.mp4" }, 100);
    engine.play();
    world.run(2000);
    assert.deepEqual([videos.front.src, videos.back.src], ["", "/b-back.mp4"]);
    engine.setVisible(["front", "back", "left"]);
    world.run(1000);
    assert.equal(videos.front.src, "/b-front.mp4");
    assert.ok(!videos.front.paused && Math.abs(videos.front.time - videos.back.time) < 0.02);
});

for (const rate of [1, 2, 4]) test(`nobody replays the same moment while a camera that ran dry claims to have a little data, at ${rate}x`, () => {
    const { world, videos, engine } = setup();
    engine.setRate(rate);
    engine.play();
    world.run(2000);
    videos.front.speed = 0; // Chrome on a slow disk: "current data" only, but half a second and more is buffered
    Object.defineProperty(videos.front, "readyState", { configurable: true, get() { return this.seeking ? 1 : 2; } });
    const starts = videos.back.plays;
    let steps = 0;
    for (let i = 0, last = videos.back.time; i < 500; i++, last = videos.back.time) {
        world.run(16);
        steps += videos.back.time < last;
    }
    assert.ok(steps <= 1 && videos.back.plays - starts <= 1, `${steps} steps back, ${videos.back.plays - starts} starts in 8 s`);
    assert.equal(engine.status().buffering, true);
    videos.front.speed = 1;
    delete videos.front.readyState;
    world.run(1000);
    assert.ok(Object.values(videos).every(v => !v.paused));
});

test("a camera comes back by itself, however long its server was away", () => {
    const { world, videos, engine } = setup();
    engine.play();
    for (let i = 0; i < 300; i++) { // a minute
        if (videos.back.src && !videos.back.error) videos.back.fail();
        world.run(200);
    }
    assert.ok(videos.front.time > 55, "the others went on");
    world.run(20_000);
    assert.ok(!videos.back.paused && world.spread() < 0.03, `spread ${world.spread()}`);
});

test("after a long outage, play tries again at once", () => {
    const { world, videos, engine } = setup();
    const cameras = Object.values(videos);
    engine.play();
    for (let i = 0; i < 300; i++) { // a minute of errors: longer than all retries
        cameras.filter(v => v.src && !v.error).forEach(v => v.fail());
        world.run(200);
    }
    engine.pause();
    world.run(100);
    engine.play();
    world.run(3000);
    assert.ok(cameras.every(v => !v.error && !v.paused));
});

test("a paused page comes to rest even when the browser loads nothing before play()", () => {
    const { world, videos, engine } = setup();
    engine.load({ front: "/b.mp4", back: "/c.mp4", left: "/d.mp4" }, 100);
    for (const video of Object.values(videos)) Object.assign(video, { lazy: true, networkState: 1 });
    world.run(11_000);
    assert.equal(engine.idle, true);
    engine.play();
    world.run(3000);
    assert.ok(Object.values(videos).every(v => !v.paused && v.time > 1));
});

test("a paused page shows the pictures of a browser that loads nothing before play()", () => {
    const { world, videos, engine } = setup();
    engine.load({ front: "/b.mp4", back: "/c.mp4", left: "/d.mp4" }, 100, 20);
    for (const video of Object.values(videos)) Object.assign(video, { lazy: true, networkState: 1 });
    world.run(1000);
    assert.ok(Object.values(videos).every(v => v.paused && v.readyState >= 2 && Math.abs(v.time - 20) < 0.005));
    assert.equal(engine.idle, true);
});

test("a camera that gets its first data late does not play on its own while the page is paused", () => {
    const { world, videos, engine } = setup();
    engine.load({ front: "/b.mp4", back: "/c.mp4", left: "/d.mp4" }, 100, 20);
    videos.back.dataAt = world.now + 15_000;
    world.run(20_000);
    assert.ok(videos.back.plays > 0, "it was asked to load");
    assert.ok(Object.values(videos).every(v => v.paused && Math.abs(v.time - 20) < 0.005), `${Object.values(videos).map(v => v.time)}`);
});

test("a new speed while playing reaches every camera, also one that is being corrected", () => {
    const { world, videos, engine } = setup({ left: { speed: 0.98 } });
    engine.play();
    world.run(3000);
    engine.setRate(2);
    const from = videos.front.time;
    world.run(4000);
    assert.ok(Math.abs(videos.front.time - from - 8) < 0.1, `moved ${videos.front.time - from}`);
    assert.ok(world.spread() < 0.1, `spread ${world.spread()}`);
});

test("a background tab pauses everyone, and they go on together from the same moment", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    engine.setHidden(true);
    const position = engine.position;
    world.run(5000);
    assert.ok(Object.values(videos).every(v => v.paused));
    engine.setHidden(false);
    world.run(1000);
    assert.ok(videos.front.time > position + 0.8 && videos.front.time < position + 1.1);
    assert.ok(world.spread() < 0.005);
});

test("after running dry everyone waits for a cushion, not for the first frame", () => {
    const { world, videos, engine } = setup({ back: { bufferedTo: 3 } });
    engine.play();
    world.run(4000);
    Object.defineProperty(videos.back, "readyState", { get() { return this.seeking ? 1 : this.time < this.bufferedTo - 0.05 ? 3 : 2; } });
    videos.back.bufferedTo = videos.back.time + 0.5;
    world.run(500);
    assert.ok(Object.values(videos).every(v => v.paused), "half a second would run dry again at once");
    videos.back.bufferedTo += 0.7;
    world.run(100);
    assert.ok(Object.values(videos).every(v => !v.paused));
});

test("loading another event keeps playing and ignores what the old one was doing", () => {
    const { world, videos, engine } = setup();
    engine.setRate(1.5);
    engine.play();
    world.run(500);
    engine.seek(80);
    engine.load({ front: "/b-front.mp4", back: "/b-back.mp4" }, 60);
    world.run(1000);
    assert.equal(videos.front.src, "/b-front.mp4");
    assert.equal(videos.left.src, "", "a camera the new event does not have is released");
    assert.ok(videos.front.time > 0.5 && videos.front.time < 2);
    assert.ok(Math.abs(videos.front.playbackRate - 1.5) < 0.05);
});

test("a browser that loads nothing before play() is asked is woken up without running ahead", () => {
    const { world, videos, engine } = setup();
    for (const video of Object.values(videos)) Object.assign(video, { lazy: true, networkState: 1 });
    videos.back.bufferedTo = 0;
    engine.play();
    world.run(1000);
    assert.ok(Object.values(videos).every(v => v.plays > 0 && v.time < 0.12), "asked to load, but held at the start");
    videos.back.bufferedTo = 1000;
    world.run(1500);
    assert.ok(Object.values(videos).every(v => !v.paused && v.time > 1));
    assert.ok(world.spread() < 0.01, `spread ${world.spread()}`);
});

for (const buffered of [true, false]) {
    test(`WebKit never reports enough data after a seek (buffered range ${buffered ? "known" : "unknown"})`, () => {
        const { world, videos, engine } = setup();
        for (const video of Object.values(videos)) {
            video.shy = true;
            if (!buffered) Object.defineProperty(video, "buffered", { value: { length: 0 } });
        }
        engine.play();
        world.run(3000);
        engine.seek(50);
        world.run(4000);
        assert.ok(Object.values(videos).every(v => !v.paused && v.time > 51), `at ${videos.front.time}`);
        const starts = videos.front.plays;
        world.run(5000);
        assert.equal(videos.front.plays, starts, "no stop-and-go");
        assert.ok(world.spread() < 0.01, `spread ${world.spread()}`);
        if (buffered) {
            engine.setVisible(["back"]);
            world.run(2000);
            engine.setVisible(["front", "back", "left"]);
            world.run(1000);
            assert.ok(Object.values(videos).every(v => !v.paused), "all are back after fullscreen");
            assert.ok(world.spread() < 0.02, `spread ${world.spread()}`);
        }
    });
}

test("a camera that silently stops moving is noticed", () => {
    const { world, videos, engine } = setup();
    engine.play();
    world.run(1000);
    videos.back.speed = 0; // claims to have data, does not advance
    world.run(1000);
    assert.ok(videos.front.time < 1.6, `front went on to ${videos.front.time}`);
    videos.back.speed = 1;
    world.run(2000);
    assert.ok(videos.back.time > 2 && world.spread() < 0.03, `spread ${world.spread()}`);
});

test("a browser that needs half a second to get going is not taken for one that stands still", () => {
    const { world, videos, engine } = setup();
    Object.values(videos).forEach(v => { v.startMs = 600; });
    engine.play();
    world.run(5000);
    assert.ok(videos.front.time > 4, `front at ${videos.front.time}`);
    assert.equal(videos.front.plays, 1);
});

test("a stream that breaks while everyone waits is woken up again if the browser loads nothing before play()", () => {
    const { world, videos, engine } = setup();
    const cameras = Object.values(videos);
    engine.play();
    world.run(1000);
    for (const video of cameras) Object.assign(video, { bufferedTo: video.time, networkState: 1 });
    world.run(3500);
    videos.back.fail();
    videos.back.lazy = true; // its new source has to be asked for
    world.run(1000);
    for (const video of cameras) video.bufferedTo = 1000;
    world.run(20_000);
    assert.ok(cameras.every(v => !v.paused) && world.spread() < 0.03, `at ${cameras.map(v => v.time)}`);
});

test("the frame loop can stop when nothing moves", () => {
    const { world, engine } = setup();
    assert.equal(engine.idle, true);
    engine.play();
    assert.equal(engine.idle, false);
    world.run(500);
    engine.pause();
    world.run(300);
    assert.equal(engine.idle, true);
});

test("whatever is clicked, and whatever fails, the cameras end up together and doing what was asked", () => {
    const names = ["front", "back", "left", "right"];
    for (let seed = 1; seed <= 400; seed++) {
        let state = seed;
        const random = () => (state = state * 48271 % 2147483647) / 2147483647;
        const pick = list => list[Math.floor(random() * list.length)];
        const { world, videos, engine } = setup(Object.fromEntries(names.map(name =>
            [name, { seekMs: 20 + random() * 400, speed: 0.995 + random() * 0.01 }])), names);
        Object.values(videos).forEach(v => { v.duration = 600; });
        const steps = [];
        let playing = false;
        let shown = names;
        let rate = 1;
        const actions = {
            play() { engine.play(); playing = true; },
            pause() { engine.pause(); playing = false; },
            seek: () => engine.seek(random() * 400),
            speed: () => engine.setRate(rate = pick([0.25, 0.5, 1, 1.5, 2, 4])),
            show: () => engine.setVisible(shown = names.filter(() => random() < 0.6)),
            background: () => engine.setHidden(true),
            foreground: () => engine.setHidden(false),
            starve() { const v = videos[pick(names)]; v.bufferedTo = v.time + random() * 2; },
            feed: () => Object.values(videos).forEach(v => { v.bufferedTo = 1000; }),
            fail: () => videos[pick(names)].fail(),
            outage: () => Object.values(videos).filter(v => v.src).forEach(v => v.fail()),
            open: () => engine.load(Object.fromEntries(names.filter(n => n === "front" || random() < 0.8).map(n => [n, `/${n}`])), 600)
        };
        actions.open();
        for (let i = 0; i < 20; i++) {
            const action = pick(Object.keys(actions));
            steps.push(action);
            actions[action]();
            world.run(random() < 0.5 ? random() * 100 : random() * 4000, 14 + random() * 20);
        }
        actions.foreground();
        actions.feed();
        engine.setVisible(shown = ["front", ...shown.filter(name => name !== "front")]);
        engine.seek(100);
        world.run(45_000);

        const cameras = shown.map(name => videos[name]).filter(v => v.src);
        const times = cameras.map(v => v.time);
        const what = `seed ${seed}: ${steps.join(", ")} -> ${cameras.map(v => `${v.time.toFixed(2)}${v.paused ? " paused" : ""}`)}`;
        assert.ok(cameras.every(v => v.paused !== playing), what);
        assert.ok(Math.max(...times) - Math.min(...times) < (playing ? 0.045 * Math.max(1, rate) : 0.005), what);
        assert.equal(engine.idle, !playing, what);
    }
});

const TIMELINE = {
    length: 120,
    segments: [
        { clipStart: 0, start: 0, length: 59.5 },
        { clipStart: 60, start: 59.5, length: 60.5 }
    ]
};

test("clip time and stream time convert both ways and skip the recording gap", () => {
    assert.equal(toStreamSeconds(TIMELINE, 10), 10);
    assert.equal(toStreamSeconds(TIMELINE, 59.8), 59.5, "inside the gap: the next recorded moment");
    assert.equal(toStreamSeconds(TIMELINE, 70), 69.5);
    assert.equal(toStreamSeconds(TIMELINE, 999), 120);
    assert.equal(toClipSeconds(TIMELINE, 69.5), 70);
    assert.equal(segmentAt(TIMELINE, 59.4), TIMELINE.segments[0]);
    assert.equal(segmentAt(TIMELINE, 59.5), TIMELINE.segments[1]);
    assert.equal(segmentAt(TIMELINE, 120), TIMELINE.segments[1]);
});
