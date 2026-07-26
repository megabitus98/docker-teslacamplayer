import {
    abbreviateStreet,
    interpolateRoutePoint,
    northBadgePosition,
    normalizeAngle,
    selectLabelAnchors,
    smoothHeading,
    splitRouteSegments,
    updateCurrentStreet
} from "./minimap-core.mjs";

const EMPTY_FEATURE_COLLECTION = Object.freeze({
    type: "FeatureCollection",
    features: []
});
const DRIVABLE_CLASSES = [
    "motorway",
    "trunk",
    "primary",
    "secondary",
    "tertiary",
    "minor",
    "service",
    "track",
    "residential",
    "living_street",
    "unclassified"
];
const MAJOR_CLASSES = [
    "motorway",
    "trunk",
    "primary",
    "secondary",
    "tertiary"
];

export function initializeMinimap(container, options) {
    if (!container) {
        throw new Error("A minimap container is required.");
    }

    const theme = options ?? {};
    const dom = createMinimapDom(container, theme);
    let map = null;
    let mapLoaded = false;
    let sourceReady = false;
    let failed = false;
    let disposed = false;
    let visible = true;
    let readinessTimer = 0;
    let gpsReadinessTimer = 0;
    let animationFrame = 0;
    let routePoints = [];
    let routeSegments = [];
    let fallbackLocation = "";
    let targetTelemetry = null;
    let displayCenter = null;
    let displayBearing = 0;
    let displayEventSeconds = 0;
    let targetEventSeconds = 0;
    let snapOnNextFrame = true;
    let lastFrameTime = performance.now();
    let lastRouteUpdate = 0;
    let lastStreetUpdate = 0;
    let streetState = {
        current: "",
        candidate: null,
        candidateSince: 0
    };

    function startMap() {
        clearTimeout(readinessTimer);
        removeMap();
        failed = false;
        mapLoaded = false;
        sourceReady = false;
        dom.root.classList.remove("is-fallback");

        if (!globalThis.maplibregl?.Map) {
            switchToFallback("Map engine unavailable");
            return;
        }

        try {
            map = new globalThis.maplibregl.Map({
                container: dom.mapTarget,
                style: buildStyle(theme),
                center: initialCenter(),
                zoom: numberOr(theme.virtualZoom, 15),
                bearing: initialBearing(),
                pitch: 0,
                interactive: false,
                attributionControl: false,
                renderWorldCopies: false,
                fadeDuration: 0,
                antialias: true
            });

            map.on("load", () => {
                if (disposed || !map) {
                    return;
                }

                mapLoaded = true;
                map.resize();
                map.jumpTo({
                    center: initialCenter(),
                    bearing: initialBearing(),
                    zoom: numberOr(theme.virtualZoom, 15)
                });
                updateRouteSources(true);
                updateStreetFeatures(performance.now());
            });
            map.on("sourcedata", event => {
                if (event.sourceId === "openmaptiles" && event.isSourceLoaded) {
                    sourceReady = true;
                    clearTimeout(readinessTimer);
                }
            });
            map.on("error", event => {
                const message = String(event?.error?.message ?? "");
                if (/glyph|font/i.test(message)) {
                    switchToFallback("Map labels unavailable");
                }
            });

            readinessTimer = window.setTimeout(() => {
                if (!sourceReady) {
                    switchToFallback("Map data unavailable");
                }
            }, 3_000);
        } catch (error) {
            console.warn("Minimap initialization failed:", error);
            switchToFallback("Map unavailable");
        }
    }

    function initialCenter() {
        const first = routePoints[0];
        return first
            ? [first.longitude, first.latitude]
            : [0, 0];
    }

    function initialBearing() {
        return routePoints[0]?.heading ?? 0;
    }

    function removeMap() {
        if (map) {
            try {
                map.remove();
            } catch {
                // A partially initialized WebGL map may already have torn itself down.
            }
        }

        map = null;
        mapLoaded = false;
        sourceReady = false;
        dom.mapTarget.replaceChildren();
    }

    function switchToFallback(reason) {
        if (disposed) {
            return;
        }

        clearTimeout(readinessTimer);
        failed = true;
        removeMap();
        dom.root.classList.add("is-fallback");
        updateFallbackText(reason);
    }

    function updateFallbackText(reason = "") {
        const coordinates = targetTelemetry
            ? `${targetTelemetry.latitude.toFixed(5)}, ${targetTelemetry.longitude.toFixed(5)}`
            : "";
        dom.fallbackPrimary.textContent = fallbackLocation || "Location";
        dom.fallbackSecondary.textContent = coordinates || reason;
    }

    function setRoute(routeResponse) {
        clearTimeout(gpsReadinessTimer);
        const rawPoints = routeResponse?.points ?? routeResponse?.Points ?? [];
        routePoints = rawPoints
            .map(normalizeRoutePoint)
            .filter(Boolean)
            .sort((first, second) => first.seconds - second.seconds);
        routeSegments = splitRouteSegments(routePoints);
        fallbackLocation = String(
            routeResponse?.fallbackLocation ??
            routeResponse?.FallbackLocation ??
            "").trim();
        streetState = {
            current: fallbackLocation,
            candidate: null,
            candidateSince: performance.now()
        };
        updateStreetPlate();
        updateFallbackText();

        const first = routePoints[0];
        if (first) {
            targetEventSeconds = first.seconds;
            displayEventSeconds = first.seconds;
            displayCenter = [first.longitude, first.latitude];
            displayBearing = first.heading;
            snapOnNextFrame = true;
        } else {
            gpsReadinessTimer = window.setTimeout(() => {
                if (!targetTelemetry) {
                    switchToFallback("GPS unavailable");
                }
            }, 3_000);
        }

        if (failed && visible) {
            startMap();
        } else if (mapLoaded) {
            map.jumpTo({
                center: initialCenter(),
                bearing: initialBearing(),
                zoom: numberOr(theme.virtualZoom, 15)
            });
            updateRouteSources(true);
        }
    }

    function updateTelemetry(rawTelemetry, eventSeconds, discontinuity = false) {
        const telemetry = normalizeTelemetry(rawTelemetry);
        if (!telemetry) {
            targetTelemetry = null;
            updateFallbackText();
            return;
        }

        targetTelemetry = telemetry;
        clearTimeout(gpsReadinessTimer);
        targetEventSeconds = numberOr(eventSeconds, targetEventSeconds);
        snapOnNextFrame ||= Boolean(discontinuity);
        updateFallbackText();
        if (failed && visible) {
            startMap();
        }
    }

    function setVisible(nextVisible) {
        visible = Boolean(nextVisible);
        container.hidden = !visible;
        if (visible && failed) {
            startMap();
        } else if (visible && map) {
            requestAnimationFrame(() => map?.resize());
        }
    }

    function clearTelemetry() {
        targetTelemetry = null;
        snapOnNextFrame = true;
        updateFallbackText();
    }

    function animate(now) {
        if (disposed) {
            return;
        }

        const elapsed = Math.max(0, Math.min(250, now - lastFrameTime));
        lastFrameTime = now;
        if (visible && targetTelemetry) {
            const routePosition = interpolateRoutePoint(routePoints, targetEventSeconds);
            const targetCenter = routePosition
                ? [routePosition.longitude, routePosition.latitude]
                : [targetTelemetry.longitude, targetTelemetry.latitude];
            const targetBearing = Number.isFinite(targetTelemetry.heading)
                ? targetTelemetry.heading
                : routePosition?.heading ?? displayBearing;

            if (snapOnNextFrame || !displayCenter) {
                displayCenter = targetCenter;
                displayBearing = normalizeAngle(targetBearing);
                displayEventSeconds = targetEventSeconds;
                snapOnNextFrame = false;
            } else {
                const centerDuration = numberOr(theme.smoothing?.centerMilliseconds, 180);
                const bearingDuration = numberOr(theme.smoothing?.bearingMilliseconds, 300);
                const centerFraction = 1 - Math.exp(-elapsed / Math.max(1, centerDuration));
                const bearingFraction = 1 - Math.exp(-elapsed / Math.max(1, bearingDuration));
                displayCenter = [
                    displayCenter[0] + (targetCenter[0] - displayCenter[0]) * centerFraction,
                    displayCenter[1] + (targetCenter[1] - displayCenter[1]) * centerFraction
                ];
                displayBearing = smoothHeading(
                    displayBearing,
                    targetBearing,
                    bearingFraction,
                    targetTelemetry.speedMps,
                    numberOr(theme.smoothing?.freezeBearingBelowMetresPerSecond, 1));
                displayEventSeconds +=
                    (targetEventSeconds - displayEventSeconds) * centerFraction;
            }

            if (mapLoaded && map) {
                map.jumpTo({
                    center: displayCenter,
                    bearing: displayBearing,
                    zoom: numberOr(theme.virtualZoom, 15)
                });

                if (now - lastRouteUpdate >= 30) {
                    updateRouteSources();
                    lastRouteUpdate = now;
                }
                if (now - lastStreetUpdate >= 350) {
                    updateStreetFeatures(now);
                    lastStreetUpdate = now;
                }
            }

            positionNorthBadge();
        }

        animationFrame = requestAnimationFrame(animate);
    }

    function positionNorthBadge() {
        const diameter = dom.disc.clientWidth;
        if (diameter <= 0) {
            return;
        }

        const center = diameter / 2;
        const badge = northBadgePosition(
            displayBearing,
            center,
            center,
            Math.max(0, center - 11));
        dom.north.style.left = `${badge.x}px`;
        dom.north.style.top = `${badge.y}px`;
    }

    function updateRouteSources(force = false) {
        if (!mapLoaded || !map || routePoints.length === 0) {
            return;
        }

        if (!force && !Number.isFinite(displayEventSeconds)) {
            return;
        }

        setGeoJsonSource("minimap-route-ahead", buildAheadGeoJson(
            routeSegments,
            displayEventSeconds));
        setGeoJsonSource("minimap-route-history", buildHistoryGeoJson(
            routeSegments,
            displayEventSeconds,
            numberOr(theme.route?.historySeconds, 8)));
    }

    function setGeoJsonSource(id, data) {
        const source = map?.getSource(id);
        if (source?.setData) {
            source.setData(data);
        }
    }

    function updateStreetFeatures(now) {
        if (!mapLoaded || !map || !targetTelemetry) {
            return;
        }

        const canvas = map.getCanvas();
        const width = canvas.clientWidth;
        const height = canvas.clientHeight;
        if (width <= 0 || height <= 0) {
            return;
        }

        let features;
        try {
            features = map.queryRenderedFeatures(
                [[0, 0], [width, height]],
                { layers: ["minimap-street-hit"] });
        } catch {
            return;
        }

        const center = { x: width / 2, y: height / 2 };
        const radius = Math.min(width, height) / 2;
        const candidates = [];
        for (const feature of features) {
            const name = getFeatureName(feature);
            if (!name) {
                continue;
            }

            const nearest = nearestFeaturePoint(map, feature, center);
            if (!nearest) {
                continue;
            }

            candidates.push({
                name,
                x: (nearest.point.x - center.x) / radius,
                y: (nearest.point.y - center.y) / radius,
                ahead: nearest.point.y < center.y,
                rotation: uprightRotation(nearest.angleDegrees),
                alignment: Math.abs(90 - Math.abs(uprightRotation(nearest.angleDegrees))),
                distancePixels: nearest.distance,
                longitude: nearest.lngLat.lng,
                latitude: nearest.lngLat.lat
            });
        }

        const bestCurrent = candidates
            .slice()
            .sort((first, second) =>
                (first.distancePixels + first.alignment * 0.35) -
                (second.distancePixels + second.alignment * 0.35))[0];
        streetState = updateCurrentStreet(
            streetState,
            bestCurrent?.name ?? fallbackLocation,
            now,
            numberOr(theme.smoothing?.streetHysteresisMilliseconds, 750));
        updateStreetPlate();

        const anchors = selectLabelAnchors(candidates, {
            currentStreet: streetState.current,
            maximum: numberOr(theme.labels?.maximumCrossStreets, 3),
            maximumRadius: numberOr(theme.labels?.anchorMaximumRadius, 0.82),
            minimumRadius: 0.2
        });
        setGeoJsonSource("minimap-cross-streets", {
            type: "FeatureCollection",
            features: anchors.map(anchor => ({
                type: "Feature",
                properties: {
                    name: abbreviateStreet(anchor.name),
                    rotation: anchor.rotation
                },
                geometry: {
                    type: "Point",
                    coordinates: [anchor.longitude, anchor.latitude]
                }
            }))
        });
    }

    function updateStreetPlate() {
        const street = streetState.current || fallbackLocation;
        dom.street.textContent = street;
        dom.plate.hidden = !street;
    }

    function dispose() {
        disposed = true;
        clearTimeout(readinessTimer);
        clearTimeout(gpsReadinessTimer);
        cancelAnimationFrame(animationFrame);
        removeMap();
        container.replaceChildren();
    }

    startMap();
    animationFrame = requestAnimationFrame(animate);

    return {
        setRoute,
        updateTelemetry,
        clearTelemetry,
        setVisible,
        dispose
    };
}

function createMinimapDom(container, theme) {
    container.replaceChildren();
    container.style.setProperty(
        "--minimap-size",
        theme.disc?.diameterCss ?? "clamp(172px, 16vw, 215px)");
    container.style.setProperty(
        "--minimap-background",
        theme.disc?.background ?? "rgba(16,20,24,0.55)");
    container.style.setProperty(
        "--minimap-mask-stop",
        `${numberOr(theme.disc?.maskOpaqueRadius, 0.88) * 100}%`);

    const root = element("div", "sei-minimap");
    const disc = element("div", "sei-minimap__disc");
    const mapSurface = element("div", "sei-minimap__map-surface");
    const mapTarget = element("div", "sei-minimap__map");
    const bezel = element("div", "sei-minimap__bezel");
    const north = element("div", "sei-minimap__north", "N");
    const vehicle = element("div", "sei-minimap__vehicle");
    vehicle.innerHTML = `
        <svg viewBox="0 0 24 30" aria-hidden="true">
            <path d="M12 2 L22 27 L12 22 L2 27 Z"
                  fill="rgba(245,250,252,.96)"
                  stroke="rgba(8,12,16,.92)"
                  stroke-width="2"/>
            <path d="M12 7 L17 22 L12 19 L7 22 Z" fill="#37cfee"/>
        </svg>`;

    mapSurface.appendChild(mapTarget);
    disc.append(mapSurface, bezel);
    for (const direction of ["n", "e", "s", "w"]) {
        disc.appendChild(element("span", `sei-minimap__tick is-${direction}`));
    }
    disc.append(north, vehicle);

    const plate = element("div", "sei-minimap__plate");
    const street = element("span", "sei-minimap__street");
    plate.appendChild(street);

    const fallback = element("div", "sei-minimap__fallback");
    const fallbackPrimary = element("strong", "sei-minimap__fallback-primary", "Location");
    const fallbackSecondary = element("span", "sei-minimap__fallback-secondary");
    fallback.append(fallbackPrimary, fallbackSecondary);
    root.append(disc, plate, fallback);
    container.appendChild(root);

    return {
        root,
        disc,
        mapTarget,
        north,
        plate,
        street,
        fallbackPrimary,
        fallbackSecondary
    };
}

function element(tagName, className, text = "") {
    const node = document.createElement(tagName);
    node.className = className;
    node.textContent = text;
    return node;
}

function buildStyle(theme) {
    const majorOpacity = numberOr(theme.roads?.majorOpacity, 0.3);
    const minorOpacity = numberOr(theme.roads?.minorOpacity, 0.1);
    const routeColor = theme.route?.accentColor ?? "#37cfee";
    const routeWidth = numberOr(theme.route?.widthAt215Pixels, 5);
    const historyOpacity = numberOr(theme.route?.historyMaximumOpacity, 0.72);
    const labelColor = theme.labels?.color ?? "rgba(255,255,255,0.9)";
    const haloColor = theme.labels?.haloColor ?? "#14181c";

    return {
        version: 8,
        glyphs: theme.glyphsUrl ??
            "https://tiles.openfreemap.org/fonts/{fontstack}/{range}.pbf",
        sources: {
            openmaptiles: {
                type: "vector",
                url: theme.tileJsonUrl ?? "https://tiles.openfreemap.org/planet"
            },
            "minimap-route-ahead": {
                type: "geojson",
                data: EMPTY_FEATURE_COLLECTION
            },
            "minimap-route-history": {
                type: "geojson",
                data: EMPTY_FEATURE_COLLECTION,
                lineMetrics: true
            },
            "minimap-cross-streets": {
                type: "geojson",
                data: EMPTY_FEATURE_COLLECTION
            }
        },
        layers: [
            {
                id: "minimap-roads-minor",
                type: "line",
                source: "openmaptiles",
                "source-layer": "transportation",
                filter: [
                    "match",
                    ["get", "class"],
                    ["minor", "service", "track", "residential", "living_street", "unclassified"],
                    true,
                    false
                ],
                layout: {
                    "line-cap": "round",
                    "line-join": "round"
                },
                paint: {
                    "line-color": theme.roads?.minorColor ?? "#ffffff",
                    "line-opacity": minorOpacity,
                    "line-width": [
                        "interpolate", ["linear"], ["zoom"],
                        13, 0.5,
                        16, 1.4
                    ]
                }
            },
            {
                id: "minimap-roads-major",
                type: "line",
                source: "openmaptiles",
                "source-layer": "transportation",
                filter: ["match", ["get", "class"], MAJOR_CLASSES, true, false],
                layout: {
                    "line-cap": "round",
                    "line-join": "round"
                },
                paint: {
                    "line-color": theme.roads?.majorColor ?? "#ffffff",
                    "line-opacity": majorOpacity,
                    "line-width": [
                        "interpolate", ["linear"], ["zoom"],
                        13, 0.9,
                        16, 2.4
                    ]
                }
            },
            {
                id: "minimap-street-hit",
                type: "line",
                source: "openmaptiles",
                "source-layer": "transportation_name",
                filter: [
                    "all",
                    ["has", "name"],
                    ["match", ["get", "class"], DRIVABLE_CLASSES, true, false]
                ],
                paint: {
                    "line-color": "rgba(0,0,0,0)",
                    "line-opacity": 0.001,
                    "line-width": 28
                }
            },
            {
                id: "minimap-route-ahead-line",
                type: "line",
                source: "minimap-route-ahead",
                layout: {
                    "line-cap": "round",
                    "line-join": "round"
                },
                paint: {
                    "line-color": routeColor,
                    "line-width": routeWidth,
                    "line-opacity": 0.96
                }
            },
            {
                id: "minimap-route-history-line",
                type: "line",
                source: "minimap-route-history",
                layout: {
                    "line-cap": "round",
                    "line-join": "round"
                },
                paint: {
                    "line-width": Math.max(2, routeWidth - 1),
                    "line-gradient": [
                        "interpolate",
                        ["linear"],
                        ["line-progress"],
                        0,
                        "rgba(255,255,255,0)",
                        1,
                        `rgba(255,255,255,${historyOpacity})`
                    ]
                }
            },
            {
                id: "minimap-cross-street-labels",
                type: "symbol",
                source: "minimap-cross-streets",
                layout: {
                    "text-field": ["get", "name"],
                    "text-size": numberOr(theme.labels?.fontSizePixels, 9.5),
                    "text-font": ["Noto Sans Regular"],
                    "text-rotate": ["get", "rotation"],
                    "text-rotation-alignment": "viewport",
                    "text-keep-upright": true,
                    "text-allow-overlap": false,
                    "text-ignore-placement": false
                },
                paint: {
                    "text-color": labelColor,
                    "text-halo-color": haloColor,
                    "text-halo-width": numberOr(theme.labels?.haloWidthPixels, 1.8),
                    "text-opacity": 0.9
                }
            }
        ]
    };
}

function normalizeRoutePoint(point) {
    const seconds = Number(point?.seconds ?? point?.Seconds);
    const latitude = Number(point?.latitude ?? point?.Latitude);
    const longitude = Number(point?.longitude ?? point?.Longitude);
    const heading = Number(point?.heading ?? point?.Heading ?? 0);
    if (![seconds, latitude, longitude, heading].every(Number.isFinite)) {
        return null;
    }

    return {
        seconds,
        latitude,
        longitude,
        heading: normalizeAngle(heading),
        breakBefore: Boolean(point?.breakBefore ?? point?.BreakBefore)
    };
}

function normalizeTelemetry(raw) {
    const latitude = pickNumber(raw, ["latitudeDeg", "latitude_deg"]);
    const longitude = pickNumber(raw, ["longitudeDeg", "longitude_deg"]);
    if (!Number.isFinite(latitude) ||
        !Number.isFinite(longitude) ||
        (latitude === 0 && longitude === 0)) {
        return null;
    }

    return {
        latitude,
        longitude,
        heading: normalizeAngle(pickNumber(raw, ["headingDeg", "heading_deg"], 0)),
        speedMps: Math.max(0, pickNumber(raw, ["vehicleSpeedMps", "vehicle_speed_mps"], 0))
    };
}

function pickNumber(source, names, fallback = Number.NaN) {
    for (const name of names) {
        const value = Number(source?.[name]);
        if (Number.isFinite(value)) {
            return value;
        }
    }

    return fallback;
}

function numberOr(value, fallback) {
    const number = Number(value);
    return Number.isFinite(number) ? number : fallback;
}

function buildAheadGeoJson(segments, seconds) {
    const features = [];
    let foundCurrent = false;
    for (const segment of segments) {
        if (segment.length === 0 || segment.at(-1).seconds < seconds) {
            continue;
        }

        const coordinates = [];
        if (!foundCurrent && segment[0].seconds <= seconds) {
            const current = interpolateRoutePoint(segment, seconds);
            if (current) {
                coordinates.push([current.longitude, current.latitude]);
            }
            foundCurrent = true;
        }

        for (const point of segment) {
            if (point.seconds > seconds || foundCurrent && segment[0].seconds > seconds) {
                coordinates.push([point.longitude, point.latitude]);
            }
        }

        if (coordinates.length >= 2) {
            features.push(lineFeature(coordinates));
        }
    }

    return { type: "FeatureCollection", features };
}

function buildHistoryGeoJson(segments, seconds, historySeconds) {
    const segment = segments.find(candidate =>
        candidate.length > 0 &&
        candidate[0].seconds <= seconds &&
        candidate.at(-1).seconds >= seconds);
    if (!segment) {
        return EMPTY_FEATURE_COLLECTION;
    }

    const firstSeconds = Math.max(segment[0].seconds, seconds - historySeconds);
    const coordinates = [];
    const start = interpolateRoutePoint(segment, firstSeconds);
    const end = interpolateRoutePoint(segment, seconds);
    if (start) {
        coordinates.push([start.longitude, start.latitude]);
    }
    for (const point of segment) {
        if (point.seconds > firstSeconds && point.seconds < seconds) {
            coordinates.push([point.longitude, point.latitude]);
        }
    }
    if (end) {
        coordinates.push([end.longitude, end.latitude]);
    }

    return coordinates.length >= 2
        ? { type: "FeatureCollection", features: [lineFeature(coordinates)] }
        : EMPTY_FEATURE_COLLECTION;
}

function lineFeature(coordinates) {
    return {
        type: "Feature",
        properties: {},
        geometry: {
            type: "LineString",
            coordinates
        }
    };
}

function getFeatureName(feature) {
    return String(
        feature?.properties?.name ??
        feature?.properties?.["name:latin"] ??
        "").trim();
}

function nearestFeaturePoint(map, feature, center) {
    const lines = featureLines(feature);
    let nearest = null;
    for (const line of lines) {
        for (let index = 1; index < line.length; index++) {
            const first = map.project(line[index - 1]);
            const second = map.project(line[index]);
            const candidate = nearestPointOnSegment(center, first, second);
            if (!nearest || candidate.distance < nearest.distance) {
                nearest = {
                    ...candidate,
                    lngLat: map.unproject(candidate.point),
                    angleDegrees: Math.atan2(
                        second.y - first.y,
                        second.x - first.x) * 180 / Math.PI
                };
            }
        }
    }

    return nearest;
}

function featureLines(feature) {
    const geometry = feature?.geometry;
    if (geometry?.type === "LineString") {
        return [geometry.coordinates];
    }
    if (geometry?.type === "MultiLineString") {
        return geometry.coordinates;
    }
    return [];
}

function nearestPointOnSegment(point, first, second) {
    const deltaX = second.x - first.x;
    const deltaY = second.y - first.y;
    const lengthSquared = deltaX * deltaX + deltaY * deltaY;
    const fraction = lengthSquared <= 0
        ? 0
        : Math.max(0, Math.min(1,
            ((point.x - first.x) * deltaX + (point.y - first.y) * deltaY) /
            lengthSquared));
    const nearest = {
        x: first.x + deltaX * fraction,
        y: first.y + deltaY * fraction
    };
    return {
        point: nearest,
        distance: Math.hypot(point.x - nearest.x, point.y - nearest.y)
    };
}

function uprightRotation(angle) {
    let rotation = angle;
    while (rotation > 90) {
        rotation -= 180;
    }
    while (rotation < -90) {
        rotation += 180;
    }
    return rotation;
}
