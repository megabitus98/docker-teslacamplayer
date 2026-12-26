// The map of all events: a heat layer, groups with their number of events, and a dot for each single event.
// The locations are fetched here, so that thousands of rows do not go through .NET. The page gets the numbers for its
// header, and the events of the place that was clicked.

const BASE_MAP_URL = "https://tiles.openfreemap.org/styles/dark";
const BASE_MAP_WAIT_MS = 4_000;
const PLAIN_MAP = {
    version: 8,
    sources: {},
    layers: [{ id: "background", type: "background", paint: { "background-color": "rgb(12,12,12)" } }]
};
const ASK_AGAIN_MS = 5_000;
const MAX_ROWS = 500;
const MAX_ZOOM = 18;
const EDGE = 60; // room for half a group between the outermost events and the edge of the map
const FIRST_SENTRY_KIND = 4; // EventKind.SentryObjectDetection

let lastView = null; // for as long as the page is open

/** @param query "&kinds=..." of the event filter, or null when nothing is ticked */
export function createEventMap(container, page, query) {
    const reach = matchMedia("(pointer: coarse)").matches ? 16 : 4; // a finger needs more room than a mouse
    const notices = { baseMap: "", server: "", reading: "" };
    let map = null;
    let events = [];
    let located = null; // not known yet
    let withoutLocation = 0;
    let request = null;
    let timer = 0;
    let isMoved = Boolean(lastView); // or else the view follows the events
    let isStarted = false; // until then the page shows that it is loading
    let isDisposed = false;

    void start();

    async function start() {
        const [baseMap] = await Promise.all([fetchBaseMap(), load(), mapLibreIsLoaded()]);
        if (isDisposed) {
            return;
        }
        isStarted = true;
        if (!baseMap) {
            reportMissingBaseMap();
        }

        try {
            map = new globalThis.maplibregl.Map({
                container,
                style: withEvents(baseMap ?? PLAIN_MAP, events, name => getComputedStyle(container).getPropertyValue(name).trim()),
                center: [10, 30],
                zoom: 1,
                ...lastView,
                maxZoom: MAX_ZOOM,
                maxPitch: 0,
                dragRotate: false
            });
        } catch (error) {
            console.warn("The map could not be created:", error);
            notices.baseMap = "This browser cannot draw the map (no WebGL).";
            report();
            return;
        }

        map.touchZoomRotate.disableRotation();
        map.keyboard.disableRotation();
        map.addControl(new globalThis.maplibregl.NavigationControl({ showCompass: false }));
        followEvents();
        report();

        map.on("error", event => {
            console.warn("Map:", event.error?.message);
            if (event.sourceId === "openmaptiles" && !event.tile) {
                reportMissingBaseMap(); // not even the list of tiles: there is no internet
            }
        });
        map.on("movestart", event => {
            isMoved ||= Boolean(event.originalEvent);
        });
        map.on("wheel", () => {
            isMoved = true; // the first turn of a mouse wheel starts a move without its event
        });
        map.on("resize", followEvents);
        map.on("mousemove", event => {
            map.getCanvas().style.cursor = nearest(event.point) ? "pointer" : "";
        });
        map.on("click", event => {
            if (event.originalEvent.detail < 2) { // the second click of a double click hits what has moved there meanwhile
                void select(nearest(event.point));
            }
        });
        const canvas = map.getCanvas();
        canvas.setAttribute("aria-label", "Map of the events. Arrow keys move it, plus and minus zoom, Enter lists the events nearest to the middle.");
        canvas.addEventListener("keydown", async event => {
            if (event.key === "Enter") {
                const middle = { x: canvas.clientWidth / 2, y: canvas.clientHeight / 2 };
                await select(nearest(middle, Math.max(middle.x, middle.y)));
                panel()?.focus();
            }
        });
    }

    async function load() {
        clearTimeout(timer);
        request?.abort();
        const { signal } = request = new AbortController();
        try {
            // A request without kinds means all of them
            const answer = query === null ? { items: [], withoutLocation: 0 } : await fetchLocations(query, signal);
            notices.server = "";
            show(answer);
        } catch (error) {
            if (signal.aborted) {
                return; // another filter, or the map was closed
            }
            console.warn("The locations could not be loaded:", error);
            notices.server = "The server cannot be reached. Trying again…";
            timer = setTimeout(load, ASK_AGAIN_MS);
        }
        report();
    }

    function show(answer) {
        notices.reading = "";
        if (answer.isReading) {
            notices.reading = "Reading where your events happened. After an update this can take a few minutes.";
            timer = setTimeout(load, ASK_AGAIN_MS);
        }

        events = answer.items;
        located = events.length;
        withoutLocation = answer.withoutLocation;
        if (map) {
            const features = toFeatures(events);
            map.getSource("heat").setData(features);
            map.getSource("events").setData(features);
            followEvents();
        }
    }

    function report() {
        if (isStarted && !isDisposed) {
            void page.invokeMethodAsync("ShowStatus", located, withoutLocation, Object.values(notices).filter(Boolean));
        }
    }

    function reportMissingBaseMap() {
        notices.baseMap = "No background map: tiles.openfreemap.org cannot be reached.";
        report();
    }

    function followEvents() {
        if (map && !isMoved && events.length) {
            map.fitBounds(boundsOf(events.map(coordinatesOf)), { padding: roomBesidePanel(), maxZoom: 14, animate: false });
        }
    }

    function nearest({ x, y }, within = reach) {
        const distance = feature => {
            const point = map.project(feature.geometry.coordinates);
            return Math.hypot(point.x - x, point.y - y);
        };
        return map
            .queryRenderedFeatures([[x - within, y - within], [x + within, y + within]], { layers: ["groups", "dots"] })
            .sort((first, second) => distance(first) - distance(second))[0];
    }

    /** Lists the events of a group or a dot, and goes there. */
    async function select(feature) {
        mark(null);
        if (!feature) {
            await page.invokeMethodAsync("ShowEvents", null, 0);
            return;
        }

        const { cluster_id: group, point_count: count } = feature.properties;
        const source = map.getSource("events");
        const members = group === undefined ? [feature] : await source.getClusterLeaves(group, count, 0);
        const separatesAt = group === undefined ? Infinity : await source.getClusterExpansionZoom(group);
        await page.invokeMethodAsync("ShowEvents", newestEvents(events, members), members.length);
        if (isDisposed) {
            return;
        }

        const padding = roomBesidePanel();
        const { x, y } = map.project(feature.geometry.coordinates);
        if (separatesAt <= MAX_ZOOM) {
            isMoved = true;
            map.fitBounds(boundsOf(members.map(f => f.geometry.coordinates), 0.05), { padding, maxZoom: Math.max(16, separatesAt) });
            return;
        }

        mark(feature);
        if (x < padding.left || y > container.clientHeight - padding.bottom) {
            isMoved = true;
            map.easeTo({ center: feature.geometry.coordinates, offset: [(padding.left - padding.right) / 2, (padding.top - padding.bottom) / 2] });
        }
    }

    function mark(feature) {
        map?.getSource("marked")?.setData(collectionOf(feature ? [{ type: "Feature", properties: feature.properties, geometry: feature.geometry }] : []));
    }

    function panel() {
        return container.parentElement.querySelector(".event-map__panel");
    }

    /** The panel is at the left, or on a phone at the bottom. */
    function roomBesidePanel() {
        const { offsetLeft, offsetTop, offsetWidth } = panel() ?? { offsetLeft: 0, offsetTop: 0, offsetWidth: 0 };
        const isSheet = offsetTop > 0;
        return {
            top: EDGE,
            right: EDGE,
            bottom: EDGE + (isSheet ? container.clientHeight - offsetTop : 0),
            left: EDGE + (isSheet ? 0 : offsetLeft + offsetWidth)
        };
    }

    return {
        setQuery(value) {
            query = value;
            mark(null);
            void load();
        },
        showAll() {
            isMoved = false;
            followEvents();
        },
        clearMark: () => mark(null),
        dispose() {
            isDisposed = true;
            clearTimeout(timer);
            request?.abort();
            if (map) {
                lastView = isMoved ? { center: map.getCenter(), zoom: map.getZoom() } : null;
                map.remove();
            }
        }
    };
}

async function fetchBaseMap() {
    try {
        const response = await fetch(BASE_MAP_URL, { signal: AbortSignal.timeout(BASE_MAP_WAIT_MS) });
        return response.ok ? await response.json() : null;
    } catch {
        return null;
    }
}

async function fetchLocations(query, signal) {
    const response = await fetch(`Api/EventLocations?${query.replace(/^&/, "")}`, { signal });
    if (!response.ok) {
        throw new Error(`HTTP ${response.status}`);
    }
    return await response.json();
}

/** Its script is deferred, so on a slow connection the button can be faster. */
async function mapLibreIsLoaded() {
    if (!globalThis.maplibregl && document.readyState !== "complete") {
        await new Promise(resolve => window.addEventListener("load", resolve, { once: true }));
    }
}

/** The newest events first, as the server sends them: the features of a group come in the order of the map. */
export function newestEvents(events, features) {
    return features
        .map(feature => feature.properties.row)
        .sort((first, second) => first - second)
        .slice(0, MAX_ROWS)
        .map(row => events[row]);
}

/** [[west, south], [east, north]], if wanted without the outermost points at each side: 0.05 leaves out 5% */
export function boundsOf(coordinates, outermost = 0) {
    const skipped = Math.floor(coordinates.length * outermost);
    const [longitudes, latitudes] = [0, 1].map(axis => coordinates.map(point => point[axis]).sort((first, second) => first - second));
    return [[longitudes[skipped], latitudes[skipped]], [longitudes.at(-1 - skipped), latitudes.at(-1 - skipped)]];
}

export function toFeatures(events) {
    return collectionOf(events.map((event, row) => ({
        type: "Feature",
        properties: { row, sentry: event.kind >= FIRST_SENTRY_KIND },
        geometry: { type: "Point", coordinates: coordinatesOf(event) }
    })));
}

function collectionOf(features) {
    return { type: "FeatureCollection", features };
}

function coordinatesOf(event) {
    return [event.longitude, event.latitude];
}

function withEvents(baseMap, events, color) {
    const data = toFeatures(events);
    const count = ["coalesce", ["get", "point_count"], 1];
    // By the logarithm: thousands of events at home must not outshine every other place
    const byCount = (one, tenThousand) => ["interpolate", ["linear"], ["log10", count], 0, one, 4, tenThousand];
    const baseLayers = baseMap.layers.map(withContrast);
    const isLabel = layer => layer.type === "symbol";
    return {
        ...baseMap,
        sources: {
            ...baseMap.sources,
            // In much smaller groups, so that it keeps the shape of the places
            heat: { type: "geojson", data, cluster: true, clusterRadius: 12, clusterMaxZoom: MAX_ZOOM, maxzoom: MAX_ZOOM + 1 },
            events: { type: "geojson", data, cluster: true, clusterRadius: 56, clusterMaxZoom: MAX_ZOOM, maxzoom: MAX_ZOOM + 1 },
            marked: { type: "geojson", data: collectionOf([]) }
        },
        layers: [
            ...baseLayers.filter(layer => !isLabel(layer)),
            {
                id: "heat",
                type: "heatmap",
                source: "heat",
                paint: {
                    "heatmap-weight": byCount(0.2, 1.3),
                    "heatmap-radius": 46,
                    "heatmap-opacity": ["interpolate", ["linear"], ["zoom"], 11, 1, 15, 0.5],
                    "heatmap-color": [
                        "interpolate", ["linear"], ["heatmap-density"],
                        0, "rgba(90,75,210,0)",
                        0.06, "rgba(90,75,210,0.28)",
                        0.25, "rgba(112,98,232,0.55)",
                        0.6, "rgba(146,133,250,0.75)",
                        1, "rgba(200,192,255,0.85)"
                    ]
                }
            },
            ...baseLayers.filter(isLabel),
            {
                id: "groups",
                type: "circle",
                source: "events",
                filter: ["has", "point_count"],
                paint: {
                    "circle-radius": byCount(13, 32),
                    "circle-color": byCount("#2a2840", "#6257d2"),
                    "circle-stroke-width": 1.5,
                    "circle-stroke-color": "#aaa0ff"
                }
            },
            {
                id: "counts",
                type: "symbol",
                source: "events",
                filter: ["has", "point_count"],
                layout: {
                    "text-field": ["number-format", ["get", "point_count"], { locale: "en-US" }],
                    "text-font": ["Noto Sans Bold"],
                    "text-size": 13,
                    "text-allow-overlap": true
                },
                paint: { "text-color": "#ffffff" }
            },
            {
                id: "dots",
                type: "circle",
                source: "events",
                filter: ["!", ["has", "point_count"]],
                paint: {
                    "circle-radius": 7,
                    "circle-color": ["case", ["get", "sentry"], color("--event-map-sentry"), color("--event-map-dashcam")],
                    "circle-stroke-width": 2,
                    "circle-stroke-color": "rgb(12,12,12)"
                }
            },
            {
                id: "marked",
                type: "circle",
                source: "marked",
                paint: {
                    "circle-radius": ["case", ["has", "point_count"], ["+", byCount(13, 32), 5], 12],
                    "circle-color": "rgba(0,0,0,0)",
                    "circle-stroke-width": 2,
                    "circle-stroke-color": "#ffffff"
                }
            }
        ]
    };
}

/** The base map is made to be a quiet background: as it is, its street names and roads can hardly be seen. */
function withContrast(layer) {
    if (layer.type === "symbol") {
        return { ...layer, paint: { ...layer.paint, "text-color": "#8a8a96" } };
    }
    if (layer.type === "line" && layer["source-layer"] === "transportation") {
        return { ...layer, paint: { ...layer.paint, "line-color": /motorway|major/.test(layer.id) ? "#2d2d37" : "#1e1e25" } };
    }
    return layer;
}
