import assert from "node:assert/strict";
import { readFileSync } from "node:fs";
import test from "node:test";
import { beforeStart } from "../wwwroot/TeslaCamPlayer.BlazorHosted.Client.lib.module.js";

const page = readFileSync(new URL("../wwwroot/index.html", import.meta.url), "utf8");
const pageOfV060 = page.replace(/app\.css\?v=[^"]+/, "app.css");

test("the page of v0.6.0 from the browser cache is loaded again, once per address", () => {
    const stored = new Map();
    Object.defineProperty(globalThis, "sessionStorage", { value: { getItem: key => stored.get(key), setItem: (key, value) => stored.set(key, value) } });
    const reloads = (href, html) => {
        let reloaded = false;
        globalThis.document = { querySelector: selector => html.includes(selector.replace("[", " ").replace("]", "")) };
        globalThis.location = { href, reload: () => { reloaded = true; } };
        beforeStart();
        return reloaded;
    };

    assert.equal(reloads("/", page), false);
    assert.equal(reloads("/", pageOfV060), true);
    assert.equal(reloads("/", pageOfV060), false, "a proxy that keeps the old page must not cause a loop");
    assert.equal(reloads("/exports", pageOfV060), true, "the browser has a copy of the old page for each address");
});
