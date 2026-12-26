// The keyboard of a phone lies over the page: a dialog has to end above it.
import test from "node:test";
import assert from "node:assert/strict";
import vm from "node:vm";
import { readFileSync } from "node:fs";

const site = readFileSync(new URL("../wwwroot/js/site.js", import.meta.url), "utf8");

function openPage() {
    const properties = {}, listeners = {}, shown = [];
    const visualViewport = { offsetTop: 0, height: 800, scale: 1, addEventListener: (type, listener) => listeners[type] = listener };
    const field = { closest: () => ({}), scrollIntoView: () => shown.push("field") };
    const style = { getPropertyValue: name => properties[name] ?? "", setProperty: (name, value) => properties[name] = value };
    const document = { documentElement: { clientHeight: 800, style }, activeElement: field, addEventListener() {} };
    vm.runInNewContext(site, { window: { visualViewport }, document });
    const change = (type, values) => { Object.assign(visualViewport, values); listeners[type]({ type }); };
    return { properties, shown, change };
}

test("a dialog fills what the keyboard leaves, wherever the browser moves the page, and the whole screen afterwards", () => {
    const page = openPage();

    page.change("resize", { height: 460 });
    assert.deepEqual(page.properties, { "--visible-top": "0px", "--visible-height": "460px" });
    assert.deepEqual(page.shown, ["field"], "the field is brought back into the smaller dialog");

    page.change("scroll", { offsetTop: 120 });
    assert.equal(page.properties["--visible-top"], "120px");
    assert.equal(page.shown.length, 1, "scrolling is left to the user");

    page.change("resize", { height: 800, offsetTop: 0 });
    assert.deepEqual(page.properties, { "--visible-top": "", "--visible-height": "" });
});

test("the bars of the browser and zooming in change nothing", () => {
    const page = openPage();
    page.change("resize", { height: 720 });
    page.change("resize", { height: 400, scale: 2 });
    assert.deepEqual(page.properties, {});
});
