import {
    abbreviateStreet,
    buildAheadGeoJson,
    buildHistoryGeoJson,
    buildRouteIndex,
    interpolateRoutePoint,
    northBadgePosition,
    maximumLabelCount,
    normalizeAngle,
    selectLabelAnchors,
    shortestAngleDelta,
    smoothHeading,
    splitRouteSegments,
    shouldStartMinimap,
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
const ROUTE_UPDATE_MS = 200; // each update is cut into tiles again; the end of the line is under the arrow
const STREET_UPDATE_MS = 350;
const SETTLE_MS = 1_500; // street names need a few looks at the map after the car has stopped
const TILES_WAIT_MS = 10_000;
const VISIBLE_DEGREES = 1e-6; // about a tenth of a pixel, for the position ...
const VISIBLE_TURN = 0.05; // ... and at the edge of the disc, for the heading

/** The theme and the routes are fetched here: without a JIT compiler, passing a route through .NET stops the page for a second or more. */
export async function createMinimap(container) {
    let theme = null;
    try {
        theme = await fetchJson("Api/MinimapTheme");
    } catch (error) {
        console.warn(`Minimap theme load failed; using renderer defaults: ${error.message}`);
    }
    return initializeMinimap(container, theme);
}

async function fetchJson(url, options) {
    const response = await fetch(url, options);
    if (!response.ok) {
        throw new Error(`the server answered ${response.status}`);
    }
    return await response.json();
}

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
    let routeOwner = null; // the event that the route belongs to
    let routeRequest = null;
    let routePoints = [];
    let routeSegments = [];
    let routeIndex = buildRouteIndex([]);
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
    let awakeUntil = 0;
    let drawn = null; // the camera and route position that the map shows
    let discDiameter = 0;
    let streetState = {
        current: "",
        candidate: null,
        candidateSince: 0
    };
    const motionPreference = globalThis.matchMedia?.("(prefers-reduced-motion: reduce)");
    let reduceMotion = Boolean(motionPreference?.matches);
    const onMotionPreferenceChanged = event => {
        reduceMotion = Boolean(event.matches);
        snapOnNextFrame = true;
        wake();
    };
    motionPreference?.addEventListener?.("change", onMotionPreferenceChanged);
    const discObserver = new ResizeObserver(entries => {
        discDiameter = entries[0].contentRect.width;
        positionNorthBadge();
        if (discDiameter > 0) {
            map?.resize();
            drawn = null; // the route was cut to the old size
            wake();
        }
    });
    discObserver.observe(dom.disc);

    function startMap() {
        clearTimeout(readinessTimer);
        removeMap();
        failed = false;
        mapLoaded = false;
        sourceReady = false;
        dom.root.classList.remove("is-fallback");

        if (!globalThis.maplibregl?.Map) {
            if (document.readyState !== "complete") {
                // Its script is deferred, so on a slow connection the route can be here first.
                window.addEventListener("load", startMapLate, { once: true });
                return;
            }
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
                drawn = null;
                wake();
            });
            map.on("sourcedata", event => {
                if (event.sourceId !== "openmaptiles") {
                    return;
                }
                if (event.isSourceLoaded) {
                    sourceReady = true;
                    clearTimeout(readinessTimer);
                }
                wake(SETTLE_MS); // new streets may have arrived
            });
            map.on("error", event => {
                const message = String(event?.error?.message ?? "");
                if (/glyph|font/i.test(message)) {
                    switchToFallback("Map labels unavailable");
                } else if (event?.sourceId === "openmaptiles" && !event.tile) {
                    switchToFallback("Map data unavailable"); // not even the list of tiles: there is no internet
                }
            });

            readinessTimer = window.setTimeout(giveUpOnTiles, TILES_WAIT_MS);
        } catch (error) {
            console.warn("Minimap initialization failed:", error);
            switchToFallback("Map unavailable");
        }
    }

    function startMapLate() {
        if (!disposed && !map) {
            startMap();
        }
    }

    function giveUpOnTiles() {
        if (document.hidden) {
            // The browser draws nothing in a background tab, so the map has not asked for its tiles yet.
            document.addEventListener("visibilitychange", () => {
                clearTimeout(readinessTimer);
                readinessTimer = window.setTimeout(giveUpOnTiles, TILES_WAIT_MS);
            }, { once: true });
        } else if (map && !sourceReady) {
            switchToFallback("Map data unavailable");
        }
    }

    function initialCenter() {
        const first = targetTelemetry ?? routePoints[0];
        return first
            ? [first.longitude, first.latitude]
            : [0, 0];
    }

    function initialBearing() {
        return (targetTelemetry ?? routePoints[0])?.heading ?? 0;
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
        dom.root.classList.toggle("is-unknown", !fallbackLocation && !coordinates); // not worth its place on a phone
    }

    /** The player opens an event. Its route can take seconds: until then nothing may show the last place. */
    function openEvent(path) {
        clearTelemetry();
        if (path !== routeOwner) { // it is not the same event again, and the route was not faster than the player
            setRoute({}, path);
            clearTimeout(gpsReadinessTimer); // nobody knows yet whether it has GPS
        }
    }

    /**
     * Reading a route can take seconds. It must not hold a connection, or the server's disk, for an event that is
     * not shown any more.
     */
    async function loadRoute(path, fallbackLocation) {
        routeRequest?.abort();
        const { signal } = routeRequest = new AbortController();
        let route = {};
        if (path) {
            try {
                route = await fetchJson(`Api/MinimapRoute?clipDirectoryPath=${encodeURIComponent(path)}`, { signal });
            } catch (error) {
                if (!signal.aborted) {
                    console.warn(`Minimap route load failed: ${error.message}`);
                }
                route = { fallbackLocation };
            }
        }
        if (!signal.aborted) {
            setRoute(route, path);
        }
    }

    function setRoute(routeResponse, path) {
        if (routeOwner !== null && path !== routeOwner) {
            streetState = { current: "", candidate: null, candidateSince: 0 };
        }
        routeOwner = path;
        clearTimeout(gpsReadinessTimer);
        const rawPoints = routeResponse?.points ?? routeResponse?.Points ?? [];
        routePoints = rawPoints
            .map(normalizeRoutePoint)
            .filter(Boolean)
            .sort((first, second) => first.seconds - second.seconds);
        routeSegments = splitRouteSegments(routePoints);
        routeIndex = buildRouteIndex(routeSegments);
        fallbackLocation = String(
            routeResponse?.fallbackLocation ??
            routeResponse?.FallbackLocation ??
            "").trim();
        updateStreetPlate();
        updateFallbackText();

        const first = routePoints[0];
        if (first) {
            if (!targetTelemetry) {
                targetEventSeconds = first.seconds;
            }
            displayEventSeconds = first.seconds;
            displayCenter = [first.longitude, first.latitude];
            displayBearing = first.heading;
            snapOnNextFrame = true;
            positionNorthBadge();
        } else {
            gpsReadinessTimer = window.setTimeout(() => {
                if (!targetTelemetry) {
                    switchToFallback("GPS unavailable");
                    failed = false; // the map itself works, if telemetry still comes
                }
            }, 3_000);
        }

        if (shouldStartMinimap({
            visible,
            routePointCount: routePoints.length,
            mapExists: Boolean(map),
            failed,
            routeChanged: true
        })) {
            startMap();
        } else if (mapLoaded) {
            map.jumpTo({
                center: initialCenter(),
                bearing: initialBearing(),
                zoom: numberOr(theme.virtualZoom, 15)
            });
            updateRouteSources(true);
        }
        drawn = null;
        wake();
    }

    function updateTelemetry(rawTelemetry, eventSeconds, discontinuity = false) {
        const telemetry = normalizeTelemetry(rawTelemetry);
        if (!telemetry) {
            clearTelemetry();
            return;
        }

        targetTelemetry = telemetry;
        clearTimeout(gpsReadinessTimer);
        targetEventSeconds = numberOr(eventSeconds, targetEventSeconds);
        snapOnNextFrame ||= Boolean(discontinuity);
        if (failed) {
            updateFallbackText();
        } else if (visible && !map) {
            startMap(); // the route is late or could not be loaded, but the car says where it is
        }
        wake();
    }

    function setVisible(nextVisible) {
        if (Boolean(nextVisible) === visible) {
            return; // called on every render of the page
        }
        const wasVisible = visible;
        visible = Boolean(nextVisible);
        container.hidden = !visible;
        if (shouldStartMinimap({
            visible,
            routePointCount: routePoints.length,
            mapExists: Boolean(map),
            failed,
            retryRequested: visible && !wasVisible
        })) {
            startMap();
        } else if (visible && map) {
            requestAnimationFrame(() => map?.resize());
        }
        wake();
    }

    function clearTelemetry() {
        snapOnNextFrame = true;
        if (targetTelemetry) {
            targetTelemetry = null;
            updateFallbackText();
        }
    }

    /** Frames are only asked for while something moves: a paused video leaves the page completely idle. */
    function wake(milliseconds = 0) {
        awakeUntil = Math.max(awakeUntil, performance.now() + milliseconds);
        if (!animationFrame && !disposed) {
            animationFrame = requestAnimationFrame(animate);
        }
    }

    function animate(now) {
        animationFrame = 0;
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

            const jumped = snapOnNextFrame || !displayCenter;
            if (jumped || reduceMotion) {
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

            const moved = !drawn ||
                Math.abs(displayCenter[0] - drawn.center[0]) > VISIBLE_DEGREES ||
                Math.abs(displayCenter[1] - drawn.center[1]) > VISIBLE_DEGREES ||
                Math.abs(shortestAngleDelta(drawn.bearing, displayBearing)) > VISIBLE_TURN;
            if (moved) {
                drawn = { center: displayCenter, bearing: displayBearing, seconds: drawn?.seconds };
                positionNorthBadge();
                awakeUntil = now + SETTLE_MS;
            }

            if (mapLoaded && map) {
                if (moved) {
                    map.jumpTo({
                        center: displayCenter,
                        bearing: displayBearing,
                        zoom: numberOr(theme.virtualZoom, 15)
                    });
                }

                if (displayEventSeconds !== drawn.seconds &&
                    (jumped || now - lastRouteUpdate >= ROUTE_UPDATE_MS)) {
                    updateRouteSources();
                    drawn.seconds = displayEventSeconds;
                    lastRouteUpdate = now;
                }
                if (now < awakeUntil && now - lastStreetUpdate >= STREET_UPDATE_MS) {
                    updateStreetFeatures(now);
                    lastStreetUpdate = now;
                }
            }

            if (now < awakeUntil) {
                animationFrame = requestAnimationFrame(animate);
            }
        }
    }

    function positionNorthBadge() {
        if (discDiameter <= 0) {
            return;
        }

        const center = discDiameter / 2;
        const badge = northBadgePosition(
            displayBearing,
            center,
            center,
            Math.max(0, center - 14));
        // Relative to its place in the stylesheet (centred, 14 px from the top), without a new layout.
        dom.north.style.transform =
            `translate(-50%, -50%) translate(${(badge.x - center).toFixed(1)}px, ${(badge.y - 14).toFixed(1)}px)`;
    }

    function updateRouteSources(force = false) {
        if (!mapLoaded || !map) {
            return;
        }

        if (!force && (routePoints.length === 0 || !Number.isFinite(displayEventSeconds))) {
            return;
        }

        setGeoJsonSource("minimap-route-ahead", buildAheadGeoJson(
            routeIndex,
            displayEventSeconds,
            currentMapBounds()));
        setGeoJsonSource("minimap-route-history", buildHistoryGeoJson(
            routeIndex,
            displayEventSeconds,
            numberOr(theme.route?.historySeconds, 8)));
    }

    function currentMapBounds() {
        const bounds = map?.getBounds?.();
        if (!bounds) {
            return null;
        }
        const west = Number(bounds.getWest?.() ?? bounds._sw?.lng);
        const east = Number(bounds.getEast?.() ?? bounds._ne?.lng);
        const south = Number(bounds.getSouth?.() ?? bounds._sw?.lat);
        const north = Number(bounds.getNorth?.() ?? bounds._ne?.lat);
        return Number.isFinite(west) && Number.isFinite(east) &&
            Number.isFinite(south) && Number.isFinite(north)
            ? { west, east, south, north }
            : null;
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
            maximum: maximumLabelCount(
                dom.disc.clientWidth,
                numberOr(theme.labels?.maximumCrossStreets, 3)),
            maximumRadius: Math.min(
                0.70,
                numberOr(theme.labels?.anchorMaximumRadius, 0.82)),
            minimumRadius: 0.28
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
        routeRequest?.abort();
        clearTimeout(readinessTimer);
        clearTimeout(gpsReadinessTimer);
        cancelAnimationFrame(animationFrame);
        discObserver.disconnect();
        motionPreference?.removeEventListener?.("change", onMotionPreferenceChanged);
        removeMap();
        container.replaceChildren();
    }

    return {
        openEvent,
        loadRoute,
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
        "--minimap-fullscreen-size",
        theme.disc?.diameterCss ?? "clamp(112px, min(16vw, 28vh), 215px)");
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
        speedMps: Math.abs(pickNumber(raw, ["vehicleSpeedMps", "vehicle_speed_mps"], 0)) // negative in reverse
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
