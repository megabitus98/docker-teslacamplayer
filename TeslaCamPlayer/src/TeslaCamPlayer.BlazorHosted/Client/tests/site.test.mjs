import test from "node:test";
import assert from "node:assert/strict";
import { readFileSync } from "node:fs";

globalThis.window = globalThis;
globalThis.document = { addEventListener() {} };
(0, eval)(readFileSync(new URL("../wwwroot/js/site.js", import.meta.url), "utf8"));

test("the timeline follows a finger that touches it beside the knob, and the browser neither scrolls nor goes back", () => {
    const listeners = {};
    const timeline = {
        addEventListener: (name, listener, options) => listeners[name] = Object.assign(listener, options),
        getBoundingClientRect: () => ({ left: 24, width: 300 })
    };
    const slider = { type: "range", max: "600", value: 0, seeks: [], dispatchEvent(event) { this.seeks.push(`${event.type} ${this.value}`); } };
    let prevented = 0;
    const touch = (name, target, clientX) => listeners[name]({ target, targetTouches: [{ clientX }], preventDefault: () => prevented++ });

    window.clipViewer.followTouch(timeline);
    touch("touchstart", slider, 174);
    touch("touchmove", slider, 249);
    assert.deepEqual(slider.seeks, ["input 300", "input 450"]);

    const marker = { dispatchEvent: () => assert.fail("an export marker is moved by the viewer") };
    touch("touchstart", marker, 24);
    assert.equal(prevented, 3);
    assert.equal(listeners.touchstart.passive, false);
    assert.equal(listeners.touchmove.passive, false);
});
