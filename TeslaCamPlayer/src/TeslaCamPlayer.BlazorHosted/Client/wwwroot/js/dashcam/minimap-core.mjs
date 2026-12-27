const DEFAULT_FREEZE_SPEED_MPS = 1;
const MAX_ROUTE_EDGES_PER_UPDATE = 1024;
const MAX_ROUTE_HISTORY_POINTS = 128;

export function normalizeAngle(angle) {
    if (!Number.isFinite(angle)) {
        return 0;
    }

    return ((angle % 360) + 360) % 360;
}

export function shortestAngleDelta(from, to) {
    return ((normalizeAngle(to) - normalizeAngle(from) + 540) % 360) - 180;
}

export function splitRouteSegments(points = []) {
    const segments = [];
    let current = [];

    for (const point of points) {
        if (point?.breakBefore && current.length > 0) {
            segments.push(current);
            current = [];
        }

        if (point) {
            current.push(point);
        }
    }

    if (current.length > 0) {
        segments.push(current);
    }

    return segments;
}

export function buildRouteIndex(segments = [], cellSizeDegrees = 0.002) {
    const cellSize = Math.max(0.00001, Number(cellSizeDegrees) || 0.002);
    return {
        cellSize,
        segments: segments
            .filter(segment => Array.isArray(segment) && segment.length > 0)
            .map(points => {
                const levels = [];
                let quantum = Math.min(cellSize / 16, 0.000025);
                do {
                    levels.push(buildRouteGeometryLevel(points, cellSize, quantum));
                    quantum *= 2;
                } while (levels.at(-1).edges.length > MAX_ROUTE_EDGES_PER_UPDATE);
                return {
                    points,
                    startSeconds: points[0].seconds,
                    endSeconds: points.at(-1).seconds,
                    levels
                };
            })
    };
}

function buildRouteGeometryLevel(points, cellSize, quantum) {
                const uniqueEdges = new Map();
                for (let sourceEdgeIndex = 0;
                    sourceEdgeIndex + 1 < points.length;
                    sourceEdgeIndex++) {
                    const before = points[sourceEdgeIndex];
                    const after = points[sourceEdgeIndex + 1];
                    const beforeKey = quantizedPointKey(before, quantum);
                    const afterKey = quantizedPointKey(after, quantum);
                    if (beforeKey === afterKey) {
                        continue;
                    }
                    const key = beforeKey < afterKey
                        ? `${beforeKey}|${afterKey}`
                        : `${afterKey}|${beforeKey}`;
                    const beforeSnapped = quantizedPoint(before, quantum);
                    const afterSnapped = quantizedPoint(after, quantum);
                    uniqueEdges.set(key, {
                        before: beforeSnapped,
                        after: afterSnapped,
                        sourceEdgeIndex,
                        latestSeconds: after.seconds,
                        west: Math.min(beforeSnapped.longitude, afterSnapped.longitude),
                        east: Math.max(beforeSnapped.longitude, afterSnapped.longitude),
                        south: Math.min(beforeSnapped.latitude, afterSnapped.latitude),
                        north: Math.max(beforeSnapped.latitude, afterSnapped.latitude)
                    });
                }
                const edges = [...uniqueEdges.values()];
                const cells = new Map();
                const oversizedEdges = [];
                for (let edgeIndex = 0; edgeIndex < edges.length; edgeIndex++) {
                    const edge = edges[edgeIndex];
                    const minX = Math.floor(edge.west / cellSize);
                    const maxX = Math.floor(edge.east / cellSize);
                    const minY = Math.floor(edge.south / cellSize);
                    const maxY = Math.floor(edge.north / cellSize);
                    const cellCount = (maxX - minX + 1) * (maxY - minY + 1);
                    if (cellCount > 256) {
                        oversizedEdges.push(edgeIndex);
                        continue;
                    }
                    for (let x = minX; x <= maxX; x++) {
                        for (let y = minY; y <= maxY; y++) {
                            const key = `${x}:${y}`;
                            const bucket = cells.get(key);
                            if (bucket) {
                                bucket.push(edgeIndex);
                            } else {
                                cells.set(key, [edgeIndex]);
                            }
                        }
                    }
                }
    return { quantum, edges, cells, oversizedEdges };
}

export function buildAheadGeoJson(routeSource = [], seconds = 0, viewport = null) {
    const index = Array.isArray(routeSource)
        ? buildRouteIndex(routeSource)
        : routeSource;
    // All of the event: after a gap the route goes on, there is only no line across it.
    const edges = (index?.segments ?? [])
        .filter(segment => segment.endSeconds > seconds)
        .flatMap(segment => visibleRouteEdges(index, segment, seconds, viewport));
    const lines = stitchRouteEdges(edges);
    return {
        type: "FeatureCollection",
        features: lines.length === 0
            ? []
            : [lines.length === 1
                ? routeLineFeature(lines[0])
                : routeMultiLineFeature(lines)]
    };
}

export function buildHistoryGeoJson(routeSource = [], seconds = 0, historySeconds = 8) {
    const index = Array.isArray(routeSource)
        ? buildRouteIndex(routeSource)
        : routeSource;
    const segment = activeRouteSegment(index, seconds);
    if (!segment) {
        return { type: "FeatureCollection", features: [] };
    }

    const points = segment.points;
    const firstSeconds = Math.max(segment.startSeconds, seconds - historySeconds);
    const firstIndex = lowerBoundSeconds(points, firstSeconds);
    const endIndex = lowerBoundSeconds(points, seconds);
    const coordinates = [];
    const start = interpolateRoutePoint(points, firstSeconds);
    const end = interpolateRoutePoint(points, seconds);
    if (start) {
        coordinates.push([start.longitude, start.latitude]);
    }
    const interiorCount = Math.max(0, endIndex - firstIndex);
    const stride = Math.max(1, Math.ceil(interiorCount / MAX_ROUTE_HISTORY_POINTS));
    for (let pointIndex = firstIndex; pointIndex < endIndex; pointIndex += stride) {
        const point = points[pointIndex];
        if (point.seconds > firstSeconds && point.seconds < seconds) {
            coordinates.push([point.longitude, point.latitude]);
        }
    }
    if (end) {
        coordinates.push([end.longitude, end.latitude]);
    }

    return coordinates.length >= 2
        ? { type: "FeatureCollection", features: [routeLineFeature(coordinates)] }
        : { type: "FeatureCollection", features: [] };
}

function activeRouteSegment(index, seconds) {
    const segments = index?.segments ?? [];
    let low = 0;
    let high = segments.length;
    while (low < high) {
        const middle = (low + high) >>> 1;
        if (segments[middle].startSeconds <= seconds) {
            low = middle + 1;
        } else {
            high = middle;
        }
    }
    const candidate = segments[Math.max(0, low - 1)];
    return candidate && candidate.startSeconds <= seconds && candidate.endSeconds >= seconds
        ? candidate
        : null;
}

function visibleRouteEdges(index, segment, seconds, viewport) {
    const bounds = normalizedViewport(viewport);
    if (!bounds) {
        const level = segment.levels.find(
            candidate => candidate.edges.length <= MAX_ROUTE_EDGES_PER_UPDATE)
            ?? segment.levels.at(-1);
        return level.edges.filter(edge => edge.latestSeconds > seconds);
    }
    const cellSize = index.cellSize;
    const minX = Math.floor(bounds.west / cellSize);
    const maxX = Math.floor(bounds.east / cellSize);
    const minY = Math.floor(bounds.south / cellSize);
    const maxY = Math.floor(bounds.north / cellSize);
    for (const level of segment.levels) {
        const candidates = new Set(level.oversizedEdges);
        for (let x = minX; x <= maxX; x++) {
            for (let y = minY; y <= maxY; y++) {
                for (const edgeIndex of level.cells.get(`${x}:${y}`) ?? []) {
                    candidates.add(edgeIndex);
                }
            }
        }
        const edges = [...candidates]
            .filter(edgeIndex => {
                const edge = level.edges[edgeIndex];
                return edge.latestSeconds > seconds &&
                    edge.east >= bounds.west &&
                    edge.west <= bounds.east &&
                    edge.north >= bounds.south &&
                    edge.south <= bounds.north;
            })
            .map(edgeIndex => level.edges[edgeIndex]);
        if (edges.length <= MAX_ROUTE_EDGES_PER_UPDATE || level === segment.levels.at(-1)) {
            return edges;
        }
    }
    return [];
}

function quantizedPointKey(point, quantum) {
    return `${Math.round(point.longitude / quantum)}:${Math.round(point.latitude / quantum)}`;
}

function quantizedPoint(point, quantum) {
    return {
        longitude: Math.round(point.longitude / quantum) * quantum,
        latitude: Math.round(point.latitude / quantum) * quantum
    };
}

function stitchRouteEdges(edges) {
    if (edges.length === 0) {
        return [];
    }
    const nodes = new Map();
    const edgeNodes = edges.map((edge, edgeIndex) => {
        const beforeKey = coordinateKey(edge.before);
        const afterKey = coordinateKey(edge.after);
        addGraphEdge(nodes, beforeKey, edgeIndex);
        addGraphEdge(nodes, afterKey, edgeIndex);
        return { beforeKey, afterKey };
    });
    const unused = new Set(edges.map((_, index) => index));
    const lines = [];
    const simpleGraph = [...nodes.values()].every(connected => connected.length <= 2);
    while (unused.size > 0) {
        const edgeIndex = unused.values().next().value;
        const componentStart = [edgeNodes[edgeIndex].beforeKey, edgeNodes[edgeIndex].afterKey]
            .find(key => (nodes.get(key) ?? []).length === 1)
            ?? edgeNodes[edgeIndex].beforeKey;
        lines.push(simpleGraph
            ? walkSimpleRouteGraph(componentStart, nodes, edgeNodes, unused)
            : walkRouteGraph(componentStart, nodes, edgeNodes, unused));
    }
    return lines.filter(line => line.length >= 2);
}

function walkSimpleRouteGraph(startKey, nodes, edgeNodes, unused) {
    const coordinates = [coordinateFromKey(startKey)];
    let currentKey = startKey;
    while (true) {
        const edgeIndex = (nodes.get(currentKey) ?? []).find(index => unused.has(index));
        if (edgeIndex === undefined) {
            break;
        }
        unused.delete(edgeIndex);
        const edge = edgeNodes[edgeIndex];
        currentKey = edge.beforeKey === currentKey ? edge.afterKey : edge.beforeKey;
        coordinates.push(coordinateFromKey(currentKey));
    }
    return coordinates;
}

function walkRouteGraph(startKey, nodes, edgeNodes, unused) {
    const coordinates = [coordinateFromKey(startKey)];
    function visit(currentKey) {
        for (const edgeIndex of nodes.get(currentKey) ?? []) {
            if (!unused.has(edgeIndex)) {
                continue;
            }
            unused.delete(edgeIndex);
            const edge = edgeNodes[edgeIndex];
            const nextKey = edge.beforeKey === currentKey ? edge.afterKey : edge.beforeKey;
            coordinates.push(coordinateFromKey(nextKey));
            visit(nextKey);
            coordinates.push(coordinateFromKey(currentKey));
        }
    }
    visit(startKey);
    return coordinates;
}

function addGraphEdge(nodes, key, edgeIndex) {
    const connected = nodes.get(key);
    if (connected) {
        connected.push(edgeIndex);
    } else {
        nodes.set(key, [edgeIndex]);
    }
}

function coordinateKey(point) {
    return `${point.longitude.toFixed(12)},${point.latitude.toFixed(12)}`;
}

function coordinateFromKey(key) {
    return key.split(",").map(Number);
}

function normalizedViewport(viewport) {
    const west = Number(viewport?.west);
    const east = Number(viewport?.east);
    const south = Number(viewport?.south);
    const north = Number(viewport?.north);
    return Number.isFinite(west) && Number.isFinite(east) &&
        Number.isFinite(south) && Number.isFinite(north) &&
        west <= east && south <= north
        ? { west, east, south, north }
        : null;
}

function lowerBoundSeconds(points, seconds) {
    let low = 0;
    let high = points.length;
    while (low < high) {
        const middle = (low + high) >>> 1;
        if (points[middle].seconds < seconds) {
            low = middle + 1;
        } else {
            high = middle;
        }
    }
    return low;
}

function routeLineFeature(coordinates) {
    return {
        type: "Feature",
        properties: {},
        geometry: { type: "LineString", coordinates }
    };
}

function routeMultiLineFeature(coordinates) {
    return {
        type: "Feature",
        properties: {},
        geometry: { type: "MultiLineString", coordinates }
    };
}

export function interpolateRoutePoint(points = [], seconds = 0) {
    if (points.length === 0) {
        return null;
    }

    if (seconds <= points[0].seconds) {
        return { ...points[0] };
    }

    if (seconds >= points.at(-1).seconds) {
        return { ...points.at(-1) };
    }

    let low = 0;
    let high = points.length - 1;
    while (low + 1 < high) {
        const middle = (low + high) >>> 1;
        if (points[middle].seconds <= seconds) {
            low = middle;
        } else {
            high = middle;
        }
    }

    const before = points[low];
    const after = points[high];
    if (after.breakBefore) {
        return { ...(seconds < after.seconds ? before : after) };
    }

    const duration = after.seconds - before.seconds;
    const fraction = duration <= 0
        ? 0
        : Math.max(0, Math.min(1, (seconds - before.seconds) / duration));
    return {
        seconds,
        latitude: before.latitude + (after.latitude - before.latitude) * fraction,
        longitude: before.longitude + (after.longitude - before.longitude) * fraction,
        heading: normalizeAngle(
            before.heading + shortestAngleDelta(before.heading, after.heading) * fraction),
        breakBefore: false
    };
}

export function smoothHeading(
    current,
    target,
    fraction,
    speedMps,
    freezeBelowMps = DEFAULT_FREEZE_SPEED_MPS) {
    const normalizedCurrent = normalizeAngle(current);
    if (!Number.isFinite(target) || speedMps < freezeBelowMps) {
        return normalizedCurrent;
    }

    const amount = Math.max(0, Math.min(1, fraction));
    return normalizeAngle(
        normalizedCurrent + shortestAngleDelta(normalizedCurrent, target) * amount);
}

export function northBadgePosition(
    bearing,
    centerX,
    centerY,
    radius) {
    const radians = -normalizeAngle(bearing) * Math.PI / 180;
    return {
        x: centerX + Math.sin(radians) * radius,
        y: centerY - Math.cos(radians) * radius
    };
}

export function maximumLabelCount(diameter, configuredMaximum = 3) {
    const maximum = Math.max(0, Number(configuredMaximum) || 0);
    if (diameter < 145) {
        return Math.min(1, maximum);
    }
    if (diameter < 190) {
        return Math.min(2, maximum);
    }
    return maximum;
}

export function shouldStartMinimap({
    visible = true,
    routePointCount = 0,
    mapExists = false,
    failed = false,
    routeChanged = false,
    retryRequested = false
} = {}) {
    return Boolean(visible) &&
        Number(routePointCount) > 0 &&
        !mapExists &&
        (!failed || Boolean(routeChanged) || Boolean(retryRequested));
}

const STREET_PREFIXES = [
    [/^Bulevardul\s+/iu, "Bd. "],
    [/^Strada\s+/iu, "Str. "],
    [/^Șoseaua\s+/iu, "Șos. "],
    [/^Aleea\s+/iu, "Al. "],
    [/^Intrarea\s+/iu, "Intr. "]
];

export function abbreviateStreet(name) {
    const source = typeof name === "string" ? name.trim() : "";
    for (const [pattern, replacement] of STREET_PREFIXES) {
        if (pattern.test(source)) {
            return source.replace(pattern, replacement);
        }
    }

    return source;
}

export function updateCurrentStreet(
    previousState,
    candidate,
    nowMilliseconds,
    hysteresisMilliseconds = 750) {
    const state = previousState ?? {
        current: "",
        candidate: null,
        candidateSince: nowMilliseconds
    };
    const normalizedCandidate = typeof candidate === "string" && candidate.trim()
        ? candidate.trim()
        : null;

    if (!normalizedCandidate || normalizedCandidate === state.current) {
        return {
            current: state.current,
            candidate: null,
            candidateSince: nowMilliseconds
        };
    }

    if (normalizedCandidate !== state.candidate) {
        return {
            current: state.current,
            candidate: normalizedCandidate,
            candidateSince: nowMilliseconds
        };
    }

    if (nowMilliseconds - state.candidateSince < hysteresisMilliseconds) {
        return { ...state };
    }

    return {
        current: normalizedCandidate,
        candidate: null,
        candidateSince: nowMilliseconds
    };
}

export function selectLabelAnchors(candidates = [], options = {}) {
    const {
        currentStreet = "",
        maximum = 3,
        maximumRadius = 0.82,
        minimumRadius = 0.18
    } = options;
    const deduplicated = new Map();

    for (const candidate of candidates) {
        const name = typeof candidate?.name === "string"
            ? candidate.name.trim()
            : "";
        const x = Number(candidate?.x);
        const y = Number(candidate?.y);
        if (!name ||
            name === currentStreet ||
            !Number.isFinite(x) ||
            !Number.isFinite(y)) {
            continue;
        }

        const radius = Math.hypot(x, y);
        if (radius > maximumRadius || radius < minimumRadius) {
            continue;
        }

        const ranked = {
            ...candidate,
            name,
            x,
            y,
            radius,
            ahead: candidate.ahead ?? y < 0
        };
        const existing = deduplicated.get(name);
        if (!existing || compareAnchors(ranked, existing) < 0) {
            deduplicated.set(name, ranked);
        }
    }

    return [...deduplicated.values()]
        .sort(compareAnchors)
        .slice(0, Math.max(0, maximum));
}

function compareAnchors(first, second) {
    if (Boolean(first.ahead) !== Boolean(second.ahead)) {
        return first.ahead ? -1 : 1;
    }

    return first.radius - second.radius;
}
