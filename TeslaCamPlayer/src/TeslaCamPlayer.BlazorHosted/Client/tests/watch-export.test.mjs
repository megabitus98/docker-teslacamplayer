// Safari on the iPhone loads the page again after a video in a new tab was closed: "Watch" plays it in the page.
import test from "node:test";
import assert from "node:assert/strict";
import vm from "node:vm";
import { readFileSync } from "node:fs";

const site = readFileSync(new URL("../wwwroot/js/site.js", import.meta.url), "utf8");

function openPage({ isSafari, isTouch }) {
    const clicks = [], videos = [];
    const createElement = () => {
        const listeners = {};
        const video = { plays: 0, isFullscreen: false, addEventListener: (type, listener) => listeners[type] = listener,
            play: () => video.plays++, remove: () => videos.splice(videos.indexOf(video), 1), webkitEnterFullscreen: () => video.isFullscreen = true,
            fire: type => listeners[type]() };
        return video;
    };
    const document = { createElement, body: { append: video => videos.push(video) },
        addEventListener: (type, listener) => type === "click" && clicks.push(listener) };
    const HTMLVideoElement = { prototype: { webkitEnterFullscreen() {}, ...(isSafari && { webkitSetPresentationMode() {} }) } };
    vm.runInNewContext(site, { window: { matchMedia: () => ({ matches: isTouch }) }, document, HTMLVideoElement });
    const click = link => {
        const event = { prevented: false, preventDefault: () => event.prevented = true, target: { closest: () => link } };
        clicks.forEach(listener => listener(event));
        return event.prevented;
    };
    return { click, videos };
}

test("on an iPhone an export plays in the page, and nothing is left when its player is closed", () => {
    for (const end of ["webkitendfullscreen", "error"]) {
        const page = openPage({ isSafari: true, isTouch: true });
        assert.equal(page.click({ href: "/export?watch=true" }), true);
        const [video] = page.videos;
        assert.deepEqual([video.src, video.plays], ["/export?watch=true", 1]);
        video.fire("loadedmetadata");
        assert.equal(video.isFullscreen, true);
        video.fire(end);
        assert.equal(page.videos.length, 0);
    }
});

test("everywhere else, and on everything else, a click does what it always does", () => {
    for (const page of [openPage({ isSafari: false, isTouch: true }), openPage({ isSafari: true, isTouch: false })]) {
        assert.equal(page.click({ href: "/export?watch=true" }), false);
    }
    const phone = openPage({ isSafari: true, isTouch: true });
    assert.equal(phone.click(null), false);
    assert.equal(phone.videos.length, 0);
});
