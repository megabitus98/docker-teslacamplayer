// SEI telemetry of one recorded minute, parsed server-side (/Api/SeiData/...) so the browser does not
// have to download the MP4 a second time, and looked up by time.

/** @returns the telemetry of a front camera file, or null when it has none (parked, older software) */
export async function fetchTelemetry(videoUrl, signal) {
    const response = await fetch(videoUrl.replace("/Api/Video/", "/Api/SeiData/"), { signal });
    if (!response.ok) {
        throw new Error(`Failed to fetch SEI telemetry (${response.status})`);
    }

    const data = await response.json();
    return Array.isArray(data?.frames) && data.frames.length > 0 ? data : null;
}

/** The entry of the frame that is on screen: the last one that starts at or before that time. */
export function telemetryAt({ frames, frameStartsMs }, timeSeconds) {
    let low = 0;
    let high = frames.length - 1;
    while (low < high) {
        const middle = (low + high + 1) >>> 1;
        if (frameStartsMs[middle] <= timeSeconds * 1000) {
            low = middle;
        } else {
            high = middle - 1;
        }
    }
    return frames[low];
}
