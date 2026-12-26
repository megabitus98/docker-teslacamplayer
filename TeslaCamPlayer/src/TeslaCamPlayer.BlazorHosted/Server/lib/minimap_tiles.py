"""Job-scoped OpenFreeMap vector-tile loading for the export minimap."""

from __future__ import annotations

import json
import math
import os
import time
import urllib.request
from concurrent.futures import ThreadPoolExecutor, as_completed
from dataclasses import dataclass
from typing import Callable, Iterable, Sequence

import mapbox_vector_tile


TILEJSON_URL = "https://tiles.openfreemap.org/planet"
TILE_ZOOM = 14
REQUEST_TIMEOUT_SECONDS = 5
REQUEST_RETRIES = 1
USER_AGENT = "TeslaCamPlayer/0.5.1 minimap-export"
WEB_MERCATOR_LATITUDE_LIMIT = 85.05112878
ROAD_LAYERS = ("transportation", "transportation_name")
MAX_ROUTE_TILES = 128
MAX_TILE_BYTES = 5 * 1024 * 1024
MAX_TILEJSON_BYTES = 256 * 1024
MAX_ROAD_FEATURES = 100_000


@dataclass(frozen=True, order=True)
class TileKey:
    zoom: int
    x: int
    y: int

    @staticmethod
    def from_lonlat(longitude: float, latitude: float, zoom: int = TILE_ZOOM) -> "TileKey":
        world_x, world_y = lonlat_to_world(longitude, latitude)
        side = 1 << zoom
        return TileKey(
            zoom,
            min(side - 1, max(0, int(math.floor(world_x * side)))),
            min(side - 1, max(0, int(math.floor(world_y * side)))),
        )


@dataclass(frozen=True)
class RoadFeature:
    layer: str
    road_class: str
    name: str | None
    lines: tuple[tuple[tuple[float, float], ...], ...]
    bounds: tuple[float, float, float, float]


@dataclass(frozen=True)
class TilePreflightResult:
    available: bool
    features: list[RoadFeature]
    tile_count: int
    reason: str = ""


def lonlat_to_world(longitude: float, latitude: float) -> tuple[float, float]:
    """Convert longitude/latitude to normalized Web Mercator world coordinates."""
    limited_latitude = max(
        -WEB_MERCATOR_LATITUDE_LIMIT,
        min(WEB_MERCATOR_LATITUDE_LIMIT, latitude),
    )
    x = (longitude + 180.0) / 360.0
    sine = math.sin(math.radians(limited_latitude))
    y = 0.5 - math.log((1.0 + sine) / (1.0 - sine)) / (4.0 * math.pi)
    return x, y


def world_to_lonlat(world_x: float, world_y: float) -> tuple[float, float]:
    """Convert normalized Web Mercator world coordinates to longitude/latitude."""
    longitude = world_x * 360.0 - 180.0
    latitude = math.degrees(math.atan(math.sinh(math.pi * (1.0 - 2.0 * world_y))))
    return longitude, latitude


def route_to_tiles(
    route_points: Iterable[object],
    zoom: int = TILE_ZOOM,
    padding: int = 1,
) -> set[TileKey]:
    """Return every route tile plus a square padding ring."""
    side = 1 << zoom
    result: set[TileKey] = set()

    for point in route_points or []:
        latitude = _number(point, "latitude", "Latitude")
        longitude = _number(point, "longitude", "Longitude")
        if not _valid_coordinate(latitude, longitude):
            continue

        center = TileKey.from_lonlat(longitude, latitude, zoom)
        for delta_y in range(-padding, padding + 1):
            tile_y = center.y + delta_y
            if tile_y < 0 or tile_y >= side:
                continue
            for delta_x in range(-padding, padding + 1):
                # X wraps around the antimeridian.
                result.add(TileKey(zoom, (center.x + delta_x) % side, tile_y))

    return result


def decode_transportation_tile(tile_bytes: bytes, tile: TileKey) -> list[RoadFeature]:
    """Decode and retain only OpenMapTiles road geometry and road-name geometry."""
    decoded = mapbox_vector_tile.decode(
        tile_bytes,
        default_options={"y_coord_down": True},
    )
    result: list[RoadFeature] = []

    for layer_name in ROAD_LAYERS:
        layer = decoded.get(layer_name)
        if not layer:
            continue

        extent = float(layer.get("extent") or 4096)
        for feature in layer.get("features") or []:
            geometry = feature.get("geometry") or {}
            local_lines = _geometry_lines(geometry)
            if not local_lines:
                continue

            world_lines = tuple(
                tuple(
                    (
                        (tile.x + float(x) / extent) / (1 << tile.zoom),
                        (tile.y + float(y) / extent) / (1 << tile.zoom),
                    )
                    for x, y in line
                )
                for line in local_lines
                if len(line) >= 2
            )
            if not world_lines:
                continue

            flat_points = [point for line in world_lines for point in line]
            xs = [point[0] for point in flat_points]
            ys = [point[1] for point in flat_points]
            properties = feature.get("properties") or {}
            road_class = str(
                properties.get("class")
                or properties.get("subclass")
                or "minor"
            )
            raw_name = properties.get("name")
            name = str(raw_name).strip() if raw_name is not None else None

            result.append(
                RoadFeature(
                    layer=layer_name,
                    road_class=road_class,
                    name=name or None,
                    lines=world_lines,
                    bounds=(min(xs), min(ys), max(xs), max(ys)),
                )
            )

    return result


def preflight_route_tiles(
    route_points: Sequence[object],
    cache_directory: str,
    tilejson_url: str = TILEJSON_URL,
    loader: Callable[[str, float, int], bytes] | None = None,
) -> TilePreflightResult:
    """Resolve, download, and decode every required tile or return one safe fallback."""
    fetch = loader or _load_url
    tiles = sorted(route_to_tiles(route_points, TILE_ZOOM, padding=1))
    if not tiles:
        return TilePreflightResult(False, [], 0, "No usable GPS route for minimap")
    if len(tiles) > MAX_ROUTE_TILES:
        return TilePreflightResult(
            False,
            [],
            len(tiles),
            f"Route requires {len(tiles)} tiles, above the {MAX_ROUTE_TILES} tile limit",
        )

    try:
        tilejson_raw = fetch(
            tilejson_url,
            REQUEST_TIMEOUT_SECONDS,
            MAX_TILEJSON_BYTES,
        )
        if isinstance(tilejson_raw, str):
            tilejson_raw = tilejson_raw.encode("utf-8")
        tilejson = json.loads(tilejson_raw)
        templates = tilejson.get("tiles") or []
        if not templates:
            raise ValueError("missing tiles array")
        template = str(templates[0])
    except Exception as error:
        return TilePreflightResult(
            False,
            [],
            0,
            f"TileJSON preflight failed ({type(error).__name__})",
        )

    started = time.monotonic()
    def load_tile(tile: TileKey) -> list[RoadFeature]:
        path = os.path.join(
            cache_directory,
            f"{tile.zoom}_{tile.x}_{tile.y}.pbf",
        )
        try:
            if 0 < os.path.getsize(path) <= MAX_TILE_BYTES:
                with open(path, "rb") as tile_file:
                    return decode_transportation_tile(tile_file.read(), tile)
        except Exception:
            pass  # not cached yet, or cut off by a full disk or a killed export

        url = (
            template.replace("{z}", str(tile.zoom))
            .replace("{x}", str(tile.x))
            .replace("{y}", str(tile.y))
        )
        last_error: Exception | None = None
        for _attempt in range(REQUEST_RETRIES + 1):
            try:
                content = fetch(url, REQUEST_TIMEOUT_SECONDS, MAX_TILE_BYTES)
                if isinstance(content, str):
                    content = content.encode("latin1")
                if len(content) > MAX_TILE_BYTES:
                    raise ValueError("tile response exceeds size limit")
                tile_features = decode_transportation_tile(content, tile)
                _store_tile(path, content)
                return tile_features
            except Exception as error:
                last_error = error
        raise last_error or OSError("tile request failed")

    executor = ThreadPoolExecutor(max_workers=4)
    futures = [executor.submit(load_tile, tile) for tile in tiles]
    features: list[RoadFeature] = []
    loaded_count = 0
    try:
        for future in as_completed(futures):
            features.extend(future.result())
            loaded_count += 1
            if len(features) > MAX_ROAD_FEATURES:
                raise ValueError("decoded road feature limit exceeded")
    except Exception as error:
        for future in futures:
            future.cancel()
        executor.shutdown(wait=False, cancel_futures=True)
        return TilePreflightResult(
            False,
            [],
            loaded_count,
            f"Vector tile preflight failed ({type(error).__name__})",
        )
    else:
        executor.shutdown(wait=True)

    elapsed_ms = int(round((time.monotonic() - started) * 1000))
    return TilePreflightResult(
        True,
        features,
        len(tiles),
        f"Loaded {len(tiles)} vector tiles in {elapsed_ms} ms",
    )


def _store_tile(path: str, content: bytes) -> None:
    """Best effort: the export goes on without it, and no reader ever sees half a tile."""
    temporary = f"{path}.{os.getpid()}.tmp"
    try:
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(temporary, "wb") as tile_file:
            tile_file.write(content)
        os.replace(temporary, path)
    except OSError:
        try:
            os.remove(temporary)
        except OSError:
            pass


def _load_url(url: str, timeout: float, maximum_bytes: int) -> bytes:
    if maximum_bytes < 0:
        raise ValueError("response size limit must be non-negative")
    request = urllib.request.Request(
        url,
        headers={
            "User-Agent": USER_AGENT,
            "Accept": "application/json, application/x-protobuf, application/octet-stream",
        },
    )
    with urllib.request.urlopen(request, timeout=timeout) as response:
        raw_length = response.headers.get("Content-Length")
        if raw_length is not None:
            try:
                content_length = int(raw_length)
            except (TypeError, ValueError):
                content_length = None
            if content_length is not None and content_length > maximum_bytes:
                raise ValueError("response exceeds size limit")

        content = response.read(maximum_bytes + 1)
        if len(content) > maximum_bytes:
            raise ValueError("response exceeds size limit")
        return content


def _geometry_lines(geometry: dict) -> list[list[list[float]]]:
    geometry_type = geometry.get("type")
    coordinates = geometry.get("coordinates") or []
    if geometry_type == "LineString":
        return [coordinates]
    if geometry_type == "MultiLineString":
        return coordinates
    return []


def _number(value: object, *keys: str) -> float | None:
    for key in keys:
        if isinstance(value, dict):
            candidate = value.get(key)
        else:
            candidate = getattr(value, key, None)
        try:
            result = float(candidate)
            if math.isfinite(result):
                return result
        except (TypeError, ValueError):
            continue
    return None


def _valid_coordinate(latitude: float | None, longitude: float | None) -> bool:
    return (
        latitude is not None
        and longitude is not None
        and -WEB_MERCATOR_LATITUDE_LIMIT <= latitude <= WEB_MERCATOR_LATITUDE_LIMIT
        and -180 <= longitude <= 180
        and not (latitude == 0 and longitude == 0)
    )
