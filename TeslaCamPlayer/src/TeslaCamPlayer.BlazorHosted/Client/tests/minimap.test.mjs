import test from "node:test";
import assert from "node:assert/strict";
import {
    abbreviateStreet,
    buildAheadGeoJson,
    buildHistoryGeoJson,
    buildRouteIndex,
    interpolateRoutePoint,
    northBadgePosition,
    maximumLabelCount,
    selectLabelAnchors,
    shouldStartMinimap,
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

test("labelDensity_smallDiscs_hideLabelsInsteadOfShrinkingThem", () => {
    assert.equal(maximumLabelCount(112, 3), 1);
    assert.equal(maximumLabelCount(158, 3), 2);
    assert.equal(maximumLabelCount(215, 3), 3);
});

test("mapStartup_waitsForRouteAndRetriesOnlyWhenExplicitlyRequested", () => {
    assert.equal(shouldStartMinimap({ visible: true, routePointCount: 0 }), false);
    assert.equal(shouldStartMinimap({ visible: true, routePointCount: 1 }), true);
    assert.equal(shouldStartMinimap({
        visible: true,
        routePointCount: 1,
        failed: true,
        routeChanged: false
    }), false);
    assert.equal(shouldStartMinimap({
        visible: true,
        routePointCount: 1,
        failed: true,
        routeChanged: true
    }), true);
    assert.equal(shouldStartMinimap({
        visible: true,
        routePointCount: 1,
        failed: true,
        retryRequested: true
    }), true);
});

test("routeAhead_includesTheRestOfTheEventWithoutCrossingBreak", () => {
    const first = [
        { seconds: 0, latitude: 44, longitude: 26 },
        { seconds: 20, latitude: 44.1, longitude: 26.1 },
        { seconds: 40, latitude: 44.2, longitude: 26.2 }
    ];
    const disjoint = [
        { seconds: 50, latitude: 45, longitude: 27, breakBefore: true },
        { seconds: 60, latitude: 45.1, longitude: 27.1 }
    ];

    const lines = seconds => buildAheadGeoJson([first, disjoint], seconds).features
        .flatMap(({ geometry }) => geometry.type === "LineString" ? [geometry.coordinates] : geometry.coordinates);

    assert.deepEqual(lines(5).map(line => [line[0], line.at(-1)]), [
        [[26, 44], [26.2, 44.2]],
        [[27, 45], [27.1, 45.1]]
    ]);
    assert.deepEqual(lines(45).map(line => line[0]), [[27, 45]], "in the gap the route goes on after it");
    assert.deepEqual(lines(60), []);
});

test("routeAhead_longRouteOnlySubmitsGeometryIntersectingViewport", () => {
    const points = Array.from({ length: 14_400 }, (_, index) => ({
        seconds: index / 4,
        latitude: 44,
        longitude: 26 + index * 0.00005,
        breakBefore: index === 0
    }));
    const index = buildRouteIndex(splitRouteSegments(points));

    const result = buildAheadGeoJson(index, 0, {
        west: 25.999,
        east: 26.003,
        south: 43.999,
        north: 44.001
    });
    const submittedCoordinates = result.features.reduce(
        (count, feature) => count + feature.geometry.coordinates.length,
        0);

    assert.ok(result.features.length > 0);
    assert.ok(submittedCoordinates < 200,
        `expected viewport-sized payload, received ${submittedCoordinates} coordinates`);
    assert.ok(result.features.flatMap(feature => feature.geometry.coordinates)
        .every(([longitude]) => longitude <= 26.0031));
});

test("routeHistory_longRouteUsesBinaryTimeWindow", () => {
    const points = Array.from({ length: 14_400 }, (_, index) => ({
        seconds: index / 4,
        latitude: 44,
        longitude: 26 + index * 0.00005,
        breakBefore: index === 0
    }));
    const index = buildRouteIndex(splitRouteSegments(points));

    const result = buildHistoryGeoJson(index, 3_000, 8);
    const coordinates = result.features[0].geometry.coordinates;

    assert.ok(coordinates.length >= 2);
    assert.ok(coordinates.length <= 35,
        `expected only the eight-second history window, received ${coordinates.length}`);
});

test("routeAhead_hourOfLocalLoopsHasBoundedDisplayGeometry", () => {
    const points = Array.from({ length: 14_400 }, (_, index) => {
        const angle = (index % 120) * Math.PI * 2 / 120;
        return {
            seconds: index / 4,
            latitude: 44 + Math.sin(angle) * 0.001,
            longitude: 26 + Math.cos(angle) * 0.001,
            breakBefore: index === 0
        };
    });
    const index = buildRouteIndex(splitRouteSegments(points));

    const result = buildAheadGeoJson(index, 0, {
        west: 25.998,
        east: 26.002,
        south: 43.998,
        north: 44.002
    });
    const submittedCoordinates = result.features.reduce(
        (count, feature) => count + feature.geometry.coordinates.length,
        0);

    assert.ok(result.features.length > 0);
    assert.ok(submittedCoordinates <= 2_048,
        `expected display-bounded loop geometry, received ${submittedCoordinates}`);
});

test("routeAhead_jitteredLocalLoopsStayConnectedAndBounded", () => {
    const points = Array.from({ length: 14_400 }, (_, index) => {
        const angle = (index % 120) * Math.PI * 2 / 120;
        const jitter = Math.sin(index * 12.9898) * 0.00007;
        return {
            seconds: index / 4,
            latitude: 44 + Math.sin(angle) * 0.001 + jitter,
            longitude: 26 + Math.cos(angle) * 0.001 + jitter,
            breakBefore: index === 0
        };
    });
    const index = buildRouteIndex(splitRouteSegments(points));

    const result = buildAheadGeoJson(index, 0, {
        west: 25.998,
        east: 26.002,
        south: 43.998,
        north: 44.002
    });
    const geometry = result.features[0]?.geometry;
    const lines = geometry?.type === "MultiLineString"
        ? geometry.coordinates
        : [geometry?.coordinates ?? []];
    const coordinateCount = lines.reduce((count, line) => count + line.length, 0);
    const endpointCounts = new Map();
    for (const line of lines) {
        for (const endpoint of [line[0], line.at(-1)]) {
            const key = endpoint?.join(",");
            endpointCounts.set(key, (endpointCounts.get(key) ?? 0) + 1);
        }
    }

    assert.equal(result.features.length, 1);
    assert.ok(coordinateCount <= 2_049,
        `expected bounded connected graph, received ${coordinateCount} coordinates`);
    assert.equal(lines.length, 1,
        "expected one continuous local-route graph rather than sampled dashlets");
});
