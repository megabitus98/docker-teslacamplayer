// Keeps several <video> elements that show the same moments on one common position.
//
// Browsers give every element its own clock, buffer and start-up delay. Starting them one by one and
// hoping for the best lets a camera that had to wait for data stay behind for good. The rules here:
//  - nobody plays until every camera can, and then all start in the same turn;
//  - when one runs dry all wait, and all resume from the same moment;
//  - small differences are corrected by playing slightly faster or slower, which is invisible;
//  - a paused picture shows the same instant on every camera.

const NETWORK_IDLE = 1;
const HAVE_CURRENT_DATA = 2;
const HAVE_FUTURE_DATA = 3;
const HAVE_ENOUGH_DATA = 4;

const ALIGNED = 0.004; // seconds; well below one frame (28-42 ms)
const IN_SYNC = 0.008; // drift correction stops here ...
const DRIFTING = 0.02; // ... and starts here
const JUMP = 0.5; // too far off for a speed correction
const MAX_CORRECTION = 0.15;
const DRIFT_CHECK_MS = 100;
const RESUME_CUSHION = 1; // seconds of video wanted after running dry, against stop-and-go
const FIRST_LEAD = 0.25; // how far ahead of the others a joining camera waits for them, in seconds ...
const MAX_LEAD = 4;
const ONE_TICK = 0.012; // ... and when it starts: about half a display frame before they arrive ...
const LATE_START = 0.25; // ... or, on a page that draws rarely, soon after; drift correction does the rest
const SOME_BUFFER = 0.5; // seconds of data that count as "can play" when the browser does not say so ...
const SETTLE_MS = 300; // ... after giving it this long to say so
const WAKE_UP_MS = 1_500; // then find out by trying
const PROOF_SECONDS = 0.08; // a few frames: more than the rest that is left when a buffer runs dry
const STALLED_MS = 400; // a playing video whose clock stands still for this long has run dry
const MAX_WAIT_MS = 10_000; // then play without the camera that has no data or does not move
const SECOND_WAIT_MS = 3_000; // it gets less time the next times, until it has played again
const SHOW_BUFFERING_MS = 250;
const MAX_RELOAD_DELAY_MS = 16_000;

export class SyncEngine {
    #cameras; // in order of preference as the reference clock
    #now;
    #onChange;
    #length = 0;
    #target = 0; // where everyone should be while nothing is running
    #rate = 1;
    #wantPlaying = false;
    #running = false;
    #waitingSince = null; // set while cameras are being lined up
    #ranDry = false;
    #seekQueued = false;
    #lastDriftCheck = 0;
    #hidden = false;
    #disposed = false;

    /** @param {Record<string, HTMLVideoElement>} videos */
    constructor(videos, { now = () => performance.now(), onChange = () => {} } = {}) {
        this.#now = now;
        this.#onChange = onChange;
        this.#cameras = Object.entries(videos).map(([name, video]) => {
            const camera = { name, video, url: "", visible: true, late: false, lead: FIRST_LEAD, reloads: 0, reloadAt: null,
                attached: false, triedAt: null, canPlay: false, soughtTo: 0, startedFrom: 0, lastTime: 0, movedAt: 0, stuckSince: null, unreliable: false };
            camera.onError = () => this.#scheduleReload(camera);
            video.muted = true; // Tesla records no sound; muted video may always start without a click
            video.playsInline = true;
            video.addEventListener("error", camera.onError);
            return camera;
        });
    }

    get position() {
        const reference = this.#running ? this.#reference() : null;
        return reference ? reference.video.currentTime : this.#target;
    }

    get length() {
        return this.#length;
    }

    /** Nothing moves: tick() is not needed until the next call or onChange, or now and then while `reloading`. */
    get idle() {
        return !this.#running && this.#waitingSince === null;
    }

    /** A camera whose stream broke waits for its next try. */
    get reloading() {
        return this.#cameras.some(c => c.reloadAt !== null);
    }

    status() {
        return {
            playing: this.#wantPlaying,
            running: this.#running,
            buffering: this.#wantPlaying && this.#waitingSince !== null &&
                this.#now() - this.#waitingSince >= SHOW_BUFFERING_MS
        };
    }

    load(urls, length, startAt = 0) {
        this.#length = length;
        for (const camera of this.#cameras) {
            camera.url = urls[camera.name] ?? "";
            camera.late = false;
            camera.reloads = 0;
            camera.reloadAt = null;
            camera.stuckSince = null;
            camera.unreliable = false;
            camera.attached = false;
            camera.video.pause();
            if (camera.url && camera.visible) {
                this.#attach(camera);
            } else if (camera.video.src) {
                release(camera.video);
            }
        }
        this.#target = this.#clamp(startAt);
        this.#lineUp();
    }

    play() {
        if (this.#wantPlaying) {
            return;
        }
        this.#wantPlaying = true;
        for (const camera of this.#cameras.filter(c => c.reloadAt !== null)) {
            camera.reloads = 0;
            camera.reloadAt = this.#now();
        }
        if (this.#target >= this.#length - 0.05) {
            this.#target = 0;
        }
        this.#lineUp();
        this.tick();
    }

    pause() {
        if (!this.#wantPlaying) {
            return;
        }
        this.#wantPlaying = false;
        this.#lineUp(this.position);
    }

    seek(seconds) {
        this.#target = this.#clamp(seconds);
        this.#cameras.forEach(c => { c.stuckSince = null; });
        // Dragging the slider sends far more positions than a browser can show. Finish the running seek,
        // so that every camera gets to show a picture, then go straight to the newest position.
        if (!this.#running && this.#waitingSince !== null && this.#members().some(c => c.video.seeking)) {
            this.#seekQueued = true;
            return;
        }
        this.#lineUp();
    }

    setRate(rate) {
        this.#rate = rate;
        for (const { video } of this.#cameras) {
            video.playbackRate = rate;
        }
    }

    /** Cameras that are not shown do not load, play or hold up the others. */
    setVisible(names) {
        for (const camera of this.#cameras) {
            const visible = names.includes(camera.name);
            if (visible === camera.visible) {
                continue;
            }
            const position = this.position; // before the reference camera can change
            camera.visible = visible;
            if (!visible) {
                camera.video.pause();
                if (!this.#running) {
                    this.#target = position;
                }
            } else if (camera.url) {
                if (!camera.attached) {
                    this.#attach(camera);
                }
                if (this.#running) {
                    camera.lead = FIRST_LEAD;
                    this.#aimAhead(camera, position);
                } else {
                    camera.late = false;
                    this.#seekTo(camera, position);
                }
            }
        }
        if (this.#running && !this.#reference()) {
            this.#lineUp();
        }
    }

    /** Browsers freeze silent video in background tabs, each element at a different moment. */
    setHidden(hidden) {
        if (hidden) {
            this.#lineUp(this.position);
        } else if (this.#waitingSince !== null) {
            this.#waitingSince = this.#now(); // nothing could happen meanwhile
        }
        this.#hidden = hidden;
        this.#onChange();
    }

    /** Call once per animation frame. */
    tick() {
        if (this.#disposed || this.#hidden) {
            return;
        }
        this.#reloadBroken();
        if (this.#waitingSince !== null) {
            this.#tryStart();
        } else if (this.#running) {
            this.#supervise();
        } else if (this.#wantPlaying && this.#reference()) {
            this.#lineUp(); // for a while there was no camera at all: none shown, or all of them failed
        }
    }

    dispose() {
        this.#disposed = true;
        for (const camera of this.#cameras) {
            camera.video.removeEventListener("error", camera.onError);
            camera.video.pause();
            release(camera.video);
        }
    }

    #members() {
        return this.#cameras.filter(c => c.url && c.visible && !c.late && c.reloadAt === null && !this.#isOver(c));
    }

    /**
     * This camera recorded nothing after this position. Chrome says "ended" when a seek lands there, although the
     * video is longer, and play() would start it from the beginning. After a second seek to the same place its
     * currentTime is the end of the video, so that alone does not tell.
     */
    #isOver({ video, soughtTo }) {
        return video.ended && Math.min(soughtTo, video.currentTime) < this.#length - 0.05;
    }

    #seekTo(camera, seconds) {
        camera.soughtTo = seconds;
        camera.video.currentTime = seconds;
    }

    #reference() {
        return this.#members()[0] ?? null;
    }

    #attach(camera) {
        camera.attached = true;
        camera.triedAt = null; // the new source has to be woken up again
        camera.canPlay = false;
        camera.video.preload = "auto";
        camera.video.src = camera.url;
    }

    #clamp(seconds) {
        return Math.min(Math.max(0, seconds), this.#length);
    }

    #atEnd(video) {
        return video.ended || video.currentTime >= this.#length - 0.05;
    }

    /** Stops everyone and moves them to the target; tick() continues once they are there. */
    #lineUp(target = this.#target) {
        this.#target = this.#clamp(target);
        this.#running = false;
        this.#ranDry = false;
        this.#seekQueued = false;
        this.#waitingSince = this.#now();
        for (const camera of this.#cameras) {
            if (!camera.url || !camera.visible) {
                continue;
            }
            camera.late = false;
            camera.triedAt = null;
            camera.canPlay = false;
            camera.video.pause();
            this.#moveToTarget(camera);
        }
        this.#onChange();
    }

    #moveToTarget(camera) {
        if (Math.abs(camera.video.currentTime - this.#target) > ALIGNED) {
            this.#seekTo(camera, this.#target);
            return true;
        }
        return false;
    }

    #canStart(camera) {
        const { video } = camera;
        if (video.seeking) {
            return false;
        }
        if (!this.#wantPlaying || this.#atEnd(video)) {
            return video.readyState >= HAVE_CURRENT_DATA && (this.#wantPlaying || video.paused);
        }
        if (video.readyState < HAVE_FUTURE_DATA) {
            // WebKit can stay at "current data" for good after a seek, even while it plays. After running dry
            // it can also be the truth, so then #wakeUp has to prove it.
            return camera.canPlay || !this.#ranDry && video.readyState === HAVE_CURRENT_DATA &&
                bufferedAhead(video) >= SOME_BUFFER && this.#now() - this.#waitingSince >= SETTLE_MS;
        }
        return !this.#ranDry || video.readyState >= HAVE_ENOUGH_DATA ||
            bufferedAhead(video) >= Math.min(RESUME_CUSHION * this.#rate, this.#length - video.currentTime - 0.1);
    }

    /**
     * Mobile browsers load nothing after the header until play() is called, and some never say that they
     * could play. Ask such a camera to play, and stop it again as soon as it moves.
     */
    #wakeUp(camera) {
        const { video } = camera;
        if (camera.triedAt !== null) {
            if (!video.paused && (video.readyState >= HAVE_FUTURE_DATA || video.currentTime > camera.triedAt + PROOF_SECONDS)) {
                camera.canPlay = video.readyState < HAVE_FUTURE_DATA;
                video.pause();
            }
        } else if (!video.seeking && !video.ended && video.readyState < (this.#wantPlaying ? HAVE_FUTURE_DATA : HAVE_CURRENT_DATA) &&
            (video.networkState === NETWORK_IDLE || this.#now() - this.#waitingSince >= WAKE_UP_MS)) {
            camera.triedAt = video.currentTime;
            video.play()?.catch(() => {});
        }
    }

    #tryStart() {
        const members = this.#members();
        members.forEach(c => this.#wakeUp(c));
        const waitedFor = members.filter(c => !this.#canStart(c));
        if (waitedFor.length > 0) {
            const waited = this.#now() - this.#waitingSince;
            // A paused page has nothing to wait for that long: play() lines everyone up again anyway.
            if (waitedFor.some(c => waited < (c.unreliable ? SECOND_WAIT_MS : MAX_WAIT_MS)) ||
                this.#wantPlaying && waitedFor.length === members.length) {
                return;
            }
            for (const camera of waitedFor) {
                camera.late = camera.unreliable = true;
                camera.lead = FIRST_LEAD;
                if (!this.#wantPlaying) {
                    camera.video.pause(); // #wakeUp has asked it to play, and nobody watches it from here on
                }
            }
        }
        if (this.#seekQueued) {
            this.#lineUp();
            return;
        }
        // Some browsers land next to the requested time; moving a paused video again costs nothing.
        const ready = this.#members();
        if (this.#now() - this.#waitingSince < MAX_WAIT_MS &&
            ready.filter(c => !c.canPlay && this.#moveToTarget(c)).length > 0) {
            return;
        }
        this.#waitingSince = null;
        this.#ranDry = false;
        const shown = this.#cameras.filter(c => c.url && c.visible);
        if (ready.length > 0 ? this.#atEnd(ready[0].video) : shown.length > 0 && shown.every(c => this.#isOver(c))) {
            this.#wantPlaying = false; // play() on a video that has ended would start it from the beginning
        }
        if (this.#wantPlaying && ready.length > 0) {
            this.#running = true;
            this.#lastDriftCheck = this.#now();
            ready.forEach(camera => this.#start(camera));
        }
        this.#onChange();
    }

    #start(camera) {
        const { video } = camera;
        camera.soughtTo = Infinity; // from here on its clock tells where it is
        camera.startedFrom = camera.lastTime = video.currentTime;
        camera.movedAt = this.#now() + WAKE_UP_MS - STALLED_MS; // the first frame may take longer
        video.playbackRate = this.#rate;
        Promise.resolve(video.play()).catch(error => {
            // AbortError only says that a pause or seek came first. Anything else means the browser
            // refuses to play: show that instead of trying forever.
            if (error?.name === "NotAllowedError" && this.#wantPlaying) {
                this.pause();
            }
        });
    }

    #supervise() {
        const reference = this.#reference();
        if (!reference) {
            this.#lineUp(this.#target);
            return;
        }
        this.#target = reference.video.currentTime;
        if (this.#atEnd(reference.video) && this.#target >= this.#length - 0.01 || reference.video.ended) {
            this.#wantPlaying = false;
            this.#lineUp(this.#length);
            return;
        }

        if (reference.video.playbackRate !== this.#rate) {
            reference.video.playbackRate = this.#rate; // it was being corrected before it became the reference
        }

        const members = this.#members();
        const stopped = members.filter(c => this.#hasStopped(c));
        stopped.forEach(c => { c.stuckSince ??= this.#now(); });
        const stuck = stopped.filter(c => this.#isStuck(c));
        if (stuck.length > 0 && stuck.length < members.length) {
            stuck.forEach(c => this.#leaveBehind(c));
            return;
        }
        if (stopped.length > 0) {
            // Go on from where the slowest camera stopped: the others still have that part buffered.
            const slowest = Math.min(...members.map(c => c.video.currentTime));
            this.#lineUp(this.#target - slowest < JUMP ? slowest : this.#target);
            this.#ranDry = true;
            return;
        }

        for (const camera of this.#cameras.filter(c => c.late && c.visible && c.url && c.reloadAt === null)) {
            this.#catchUp(camera, reference.video);
        }

        const now = this.#now();
        if (now - this.#lastDriftCheck < DRIFT_CHECK_MS) {
            return;
        }
        this.#lastDriftCheck = now;
        for (const camera of members) {
            if (camera === reference || this.#correctDrift(camera.video, reference.video)) {
                continue;
            }
            // The reference itself can be the one that does not move.
            const slow = camera.video.currentTime < this.#target ? camera : reference;
            slow.stuckSince ??= now;
            if (!this.#isStuck(slow)) {
                this.#lineUp(this.#target);
                this.#ranDry = true;
                return;
            }
            this.#leaveBehind(slow);
            if (slow === reference) {
                return;
            }
        }
    }

    /** It claims to have data, but has not moved for a long time. */
    #isStuck(camera) {
        return camera.stuckSince !== null && this.#now() - camera.stuckSince >= MAX_WAIT_MS;
    }

    /** The others go on; it tries again further on. */
    #leaveBehind(camera) {
        camera.lead = Math.max(MAX_LEAD, camera.lead * 2);
        this.#aimAhead(camera, this.#target);
    }

    #hasStopped(camera) {
        const { video } = camera;
        const now = this.#now();
        if (video.currentTime !== camera.lastTime) {
            camera.lastTime = video.currentTime;
            camera.movedAt = now;
            if (video.currentTime > camera.startedFrom + JUMP) {
                camera.stuckSince = null;
                camera.unreliable = false;
                camera.reloads = 0;
                camera.lead = FIRST_LEAD;
            }
        }
        if (this.#atEnd(video)) {
            return false;
        }
        return video.paused || now - camera.movedAt > STALLED_MS ||
            video.readyState < HAVE_FUTURE_DATA && !camera.canPlay && bufferedAhead(video) < SOME_BUFFER;
    }

    #correctDrift(video, reference) {
        const ahead = video.currentTime - reference.currentTime;
        const distance = Math.abs(ahead);
        if (distance > JUMP) {
            return false;
        }
        const correcting = video.playbackRate !== this.#rate;
        if (distance < IN_SYNC || (!correcting && distance < DRIFTING)) {
            if (correcting) {
                video.playbackRate = this.#rate;
            }
            return true;
        }
        // Close the gap within about half a second, at one speed: WebKit loses time with every change.
        if (!correcting || (video.playbackRate > this.#rate) === (ahead > 0)) {
            const correction = Math.min(MAX_CORRECTION, Math.max(0.01, distance * 2));
            video.playbackRate = this.#rate * (1 - Math.sign(ahead) * correction);
        }
        return true;
    }

    /**
     * Brings a camera back to the running ones without disturbing them: it waits a little ahead, with its
     * picture ready, and starts at the moment the others get there.
     */
    #catchUp(camera, reference) {
        const { video } = camera;
        if (video.ended) {
            return;
        }
        if (video.networkState === NETWORK_IDLE || camera.triedAt !== null) {
            this.#wakeUp(camera);
        }
        // The same as in #canStart: WebKit can stay at "current data".
        if (video.seeking || video.readyState < HAVE_CURRENT_DATA ||
            video.readyState === HAVE_CURRENT_DATA && bufferedAhead(video) < SOME_BUFFER) {
            return;
        }
        const ahead = video.currentTime - reference.currentTime;
        if (ahead < -LATE_START || ahead > camera.lead * this.#rate + JUMP) {
            // Too slow this time: aim further ahead.
            camera.lead = Math.max(camera.lead, Math.min(MAX_LEAD, camera.lead * 2));
            this.#aimAhead(camera, reference.currentTime);
            return;
        }
        if (ahead > ONE_TICK * this.#rate) {
            return;
        }
        camera.late = false;
        this.#start(camera);
    }

    #aimAhead(camera, position) {
        camera.late = true;
        camera.triedAt = null;
        camera.video.pause();
        this.#seekTo(camera, this.#clamp(position + camera.lead * this.#rate));
    }

    #scheduleReload(camera) {
        if (!camera.url || camera.reloadAt !== null || !camera.video.error) {
            return;
        }
        // Never given up: the server may be updating, or only one minute of the event cannot be read.
        camera.reloadAt = this.#now() + Math.min(500 * 2 ** camera.reloads, MAX_RELOAD_DELAY_MS);
        camera.reloads++;
        camera.unreliable = true;
        if (this.#running && !this.#reference()) {
            this.#lineUp(this.#target);
        }
        this.#onChange();
    }

    #reloadBroken() {
        for (const camera of this.#cameras) {
            if (camera.reloadAt === null || this.#now() < camera.reloadAt) {
                continue;
            }
            const position = this.position; // before this camera, whose clock starts at zero again, is the reference
            camera.reloadAt = null;
            camera.attached = false;
            if (!camera.visible) {
                continue;
            }
            this.#attach(camera);
            if (this.#running) {
                this.#aimAhead(camera, position);
            } else {
                this.#seekTo(camera, this.#target);
            }
        }
    }
}

function release(video) {
    video.removeAttribute("src");
    video.load(); // drops the decoder, the buffer and the connection
}

function bufferedAhead(video) {
    const { buffered, currentTime } = video;
    for (let i = 0; i < buffered.length; i++) {
        if (buffered.start(i) <= currentTime + 0.1 && buffered.end(i) > currentTime) {
            return buffered.end(i) - currentTime;
        }
    }
    return 0;
}

/** The recorded minute shown at a stream position. */
export function segmentAt(timeline, streamSeconds) {
    const { segments } = timeline;
    let found = segments[0] ?? null;
    for (const segment of segments) {
        if (segment.start <= streamSeconds) {
            found = segment;
        }
    }
    return found;
}

/** Stream position to seconds on the event's wall-clock timeline. */
export function toClipSeconds(timeline, streamSeconds) {
    const segment = segmentAt(timeline, streamSeconds);
    return segment ? segment.clipStart + streamSeconds - segment.start : 0;
}

/** Wall-clock seconds to a stream position; nothing was recorded between two files, so skip to the next. */
export function toStreamSeconds(timeline, clipSeconds) {
    let position = 0;
    for (const segment of timeline.segments) {
        if (clipSeconds < segment.clipStart) {
            break;
        }
        position = segment.start + Math.min(clipSeconds - segment.clipStart, segment.length);
    }
    return Math.min(position, timeline.length);
}
