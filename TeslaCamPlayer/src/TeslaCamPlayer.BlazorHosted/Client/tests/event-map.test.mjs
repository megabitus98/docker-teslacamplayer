import assert from "node:assert/strict";
import test from "node:test";
import { boundsOf, createEventMap, newestEvents, toFeatures } from "../wwwroot/js/event-map.mjs";

const event = (path, longitude, latitude, kind = 5) => ({ path, longitude, latitude, kind, date: "2026-12-24T10:00:00" });

test("each event becomes a point that knows its row and its kind group", () => {
    const { features } = toFeatures([event("/a", 5.1, 50.2, 4), event("/b", 5.3, 50.4, 1)]);

    assert.deepEqual(features.map(f => f.geometry.coordinates), [[5.1, 50.2], [5.3, 50.4]]);
    assert.deepEqual(features.map(f => f.properties), [{ row: 0, sentry: true }, { row: 1, sentry: false }]);
});

test("the bounds hold every point", () => {
    assert.deepEqual(boundsOf([[5, 50]]), [[5, 50], [5, 50]]);
    assert.deepEqual(boundsOf([[5, 50], [-2.3, 51], [4, 42.7]]), [[-2.3, 42.7], [5, 51]]);
});

// Or a click on the group at home would show half the country, because of two events on the way there
test("the bounds of most points leave out the few that are far away", () => {
    const home = Array.from({ length: 98 }, (_, i) => [2 + i / 1_000, 48]);

    assert.deepEqual(boundsOf([[-1, 44], ...home, [5, 51]], 0.05), [[2.004, 48], [2.093, 48]]);
    assert.deepEqual(boundsOf([[-1, 44], [5, 51]], 0.05), [[-1, 44], [5, 51]]);
});

// A group hands out its events in the order of the map, and the biggest one holds thousands of them.
test("the panel gets the newest events of a group", () => {
    const events = Array.from({ length: 9_000 }, (_, row) => event(`/${row}`, 0, 0));
    const group = toFeatures(events).features.filter(f => f.properties.row % 2).reverse();

    const rows = newestEvents(events, group);

    assert.equal(rows.length, 500);
    assert.deepEqual(rows.slice(0, 3).map(e => e.path), ["/1", "/3", "/5"]);
});

// The background map gets 4 seconds to answer, and the buttons of the dialog are there from the start
test("the buttons can be pressed before the map is there", async () => {
    globalThis.matchMedia = () => ({ matches: false });
    globalThis.maplibregl = {};
    globalThis.fetch = url => url.startsWith("Api/") ? Promise.resolve(Response.json({ items: [event("/a", 5, 50)], withoutLocation: 0 })) : new Promise(() => {});
    const map = createEventMap({}, {}, "");
    await new Promise(resolve => setTimeout(resolve, 20)); // the locations are there now

    for (const press of [map.showAll, map.clearMark, () => map.setQuery("&kinds=DashcamHonk")]) {
        assert.doesNotThrow(press);
    }
    map.dispose();
});
