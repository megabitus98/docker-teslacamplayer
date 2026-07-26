import test from "node:test";
import assert from "node:assert/strict";
import {
    abbreviateStreet,
    interpolateRoutePoint,
    northBadgePosition,
    selectLabelAnchors,
    smoothHeading,
    splitRouteSegments,
    updateCurrentStreet
} from "../wwwroot/js/dashcam/minimap-core.mjs";

test("routeSplit_breakBefore_startsNewSegment", () => {
    const points = [
        { seconds: 0, latitude: 44, longitude: 26, breakBefore: true },
        { seconds: 1, latitude: 44.1, longitude: 26.1, breakBefore: false },
        { seconds: 2, latitude: 45, longitude: 27, breakBefore: true }
    ];

    assert.deepEqual(splitRouteSegments(points), [
        [points[0], points[1]],
        [points[2]]
    ]);
});

test("interpolate_betweenSamples_isLinear", () => {
    const point = interpolateRoutePoint([
        { seconds: 10, latitude: 44, longitude: 26, heading: 350 },
        { seconds: 12, latitude: 46, longitude: 30, heading: 10 }
    ], 11);

    assert.equal(point.latitude, 45);
    assert.equal(point.longitude, 28);
    assert.equal(point.heading, 0);
});

test("headingSmooth_wrapsShortestAngle", () => {
    assert.equal(smoothHeading(350, 10, 0.5, 12), 0);
});

test("headingSmooth_below1ms_freezes", () => {
    assert.equal(smoothHeading(42, 180, 0.8, 0.6), 42);
});

test("northBadge_heading111_65_isLowerLeft", () => {
    const point = northBadgePosition(111.65, 100, 100, 86);

    assert.ok(point.x < 100, `expected x=${point.x} left of center`);
    assert.ok(point.y > 100, `expected y=${point.y} below center`);
});

test("abbreviate_allFiveRomanianPrefixes", () => {
    assert.equal(abbreviateStreet("Bulevardul Theodor Pallady"), "Bd. Theodor Pallady");
    assert.equal(abbreviateStreet("Strada Pătulului"), "Str. Pătulului");
    assert.equal(abbreviateStreet("Șoseaua Mihai Bravu"), "Șos. Mihai Bravu");
    assert.equal(abbreviateStreet("Aleea Vlăhița"), "Al. Vlăhița");
    assert.equal(abbreviateStreet("Intrarea Foișorului"), "Intr. Foișorului");
});

test("currentStreet_hysteresis_750ms", () => {
    let state = { current: "Bd. Pallady", candidate: null, candidateSince: 0 };

    state = updateCurrentStreet(state, "Al. Pătulului", 1_000, 750);
    assert.equal(state.current, "Bd. Pallady");

    state = updateCurrentStreet(state, "Al. Pătulului", 1_749, 750);
    assert.equal(state.current, "Bd. Pallady");

    state = updateCurrentStreet(state, "Al. Pătulului", 1_750, 750);
    assert.equal(state.current, "Al. Pătulului");
});

test("labelAnchors_capsAtThree", () => {
    const anchors = selectLabelAnchors([
        { name: "One", x: 0.1, y: -0.2, ahead: true },
        { name: "Two", x: -0.2, y: -0.1, ahead: true },
        { name: "Three", x: 0.3, y: 0.1, ahead: false },
        { name: "Four", x: -0.4, y: 0.2, ahead: false }
    ], { currentStreet: "Current", maximum: 3 });

    assert.equal(anchors.length, 3);
});

test("labelAnchors_outer18pct_excluded", () => {
    const anchors = selectLabelAnchors([
        { name: "Inside", x: 0.4, y: 0.4, ahead: true },
        { name: "Clipped", x: 0.83, y: 0, ahead: true }
    ], { currentStreet: "Current", maximumRadius: 0.82 });

    assert.deepEqual(anchors.map(anchor => anchor.name), ["Inside"]);
});
