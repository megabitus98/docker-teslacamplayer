const DEFAULT_FREEZE_SPEED_MPS = 1;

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
