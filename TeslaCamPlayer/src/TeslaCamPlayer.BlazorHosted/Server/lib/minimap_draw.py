"""Pillow renderer for the heading-up game-style export minimap."""

from __future__ import annotations

import bisect
import json
import math
import os
import re
from dataclasses import dataclass
from functools import lru_cache
from typing import Callable, Iterable, Sequence

from PIL import Image, ImageChops, ImageDraw, ImageFont

from hud_renderer import CJK_FONT, needs_cjk_font
from minimap_tiles import RoadFeature, lonlat_to_world


BASELINE_DIAMETER = 215
SUPERSAMPLE = 2
MAJOR_ROAD_CLASSES = {"motorway", "trunk", "primary", "secondary", "tertiary"}
DRIVABLE_ROAD_CLASSES = MAJOR_ROAD_CLASSES | {
    "minor",
    "service",
    "street",
    "residential",
    "living_street",
}
MAX_ROUTE_EDGES_PER_FRAME = 1024
ROUTE_GEOMETRY_QUANTIZATION_PIXELS = 1.5
MINIMUM_STREET_FONT_SIZE = 8


@dataclass(frozen=True)
class LabelCandidate:
    name: str
    distance: float
    ahead_score: float
    anchor: tuple[float, float]
    angle: float


@dataclass(frozen=True)
class RoutePoint:
    seconds: float
    latitude: float
    longitude: float
    heading: float
    break_before: bool
    world: tuple[float, float]


@dataclass(frozen=True)
class IndexedRouteEdge:
    segment_index: int
    source_edge_index: int
    latest_seconds: float
    before_world: tuple[float, float]
    after_world: tuple[float, float]
    bounds: tuple[float, float, float, float]


@dataclass
class RouteEdgeLevel:
    edges: list[IndexedRouteEdge]
    grid: dict[tuple[int, int], list[int]]
    oversized_edges: list[int]


def minimap_diameter(frame_height: int, theme: dict | None = None) -> int:
    disc = (theme or {}).get("disc") or {}
    ratio = float(disc.get("exportHeightRatio", 0.15))
    minimum = int(disc.get("exportMinimumPixels", 96))
    maximum = int(disc.get("exportMaximumPixels", 324))
    return max(minimum, min(maximum, int(round(frame_height * ratio))))


def north_badge_position(
    diameter: float,
    bearing_degrees: float,
    radius_ratio: float = 0.91,
    badge_radius: float = 0,
) -> tuple[float, float]:
    """Position north on the bezel at -bearing while map heading stays up."""
    radius = min(
        diameter * 0.5 * radius_ratio,
        max(0.0, diameter * 0.5 - badge_radius - 1),
    )
    angle = math.radians(-90.0 - bearing_degrees)
    center = diameter * 0.5
    return center + math.cos(angle) * radius, center + math.sin(angle) * radius


def radial_alpha(distance_ratio: float, opaque_radius: float = 0.88) -> float:
    if distance_ratio <= opaque_radius:
        return 1.0
    if distance_ratio >= 1.0:
        return 0.0
    return (1.0 - distance_ratio) / (1.0 - opaque_radius)


def route_history_opacity(
    age_seconds: float,
    history_seconds: float = 8.0,
    maximum_opacity: float = 0.72,
) -> float:
    if history_seconds <= 0 or age_seconds >= history_seconds:
        return 0.0
    return maximum_opacity * max(0.0, 1.0 - max(0.0, age_seconds) / history_seconds)


def maximum_cross_street_labels(diameter: int, configured_maximum: int) -> int:
    """Keep text readable by reducing density instead of shrinking below 8 px."""
    if diameter < 145:
        return min(1, max(0, configured_maximum))
    if diameter < 190:
        return min(2, max(0, configured_maximum))
    return max(0, configured_maximum)


def select_cross_street_labels(
    candidates: Iterable[LabelCandidate],
    current_street: str | None,
    maximum: int,
    radius: float,
    anchor_maximum_radius: float = 0.82,
) -> list[LabelCandidate]:
    center = (radius, radius)
    current_key = _street_key(current_street)
    deduplicated: dict[str, LabelCandidate] = {}

    for candidate in candidates:
        key = _street_key(candidate.name)
        if not key or key == current_key:
            continue
        anchor_distance = math.dist(candidate.anchor, center)
        if anchor_distance > radius * anchor_maximum_radius:
            continue

        existing = deduplicated.get(key)
        if existing is None or (
            -candidate.ahead_score,
            candidate.distance,
        ) < (
            -existing.ahead_score,
            existing.distance,
        ):
            deduplicated[key] = candidate

    ranked = sorted(
        deduplicated.values(),
        key=lambda candidate: (-candidate.ahead_score, candidate.distance, candidate.name),
    )
    return ranked[: max(0, maximum)]


@lru_cache(maxsize=None)
def abbreviate_street_name(name: str | None) -> str:
    value = (name or "").strip()
    replacements = (
        (r"^Bulevardul\s+", "Bd. "),
        (r"^Strada\s+", "Str. "),
        (r"^Șoseaua\s+", "Șos. "),
        (r"^Soseaua\s+", "Șos. "),
        (r"^Aleea\s+", "Al. "),
        (r"^Intrarea\s+", "Intr. "),
    )
    for pattern, replacement in replacements:
        updated = re.sub(pattern, replacement, value, flags=re.IGNORECASE)
        if updated != value:
            return updated
    return value


class MinimapRenderer:
    """Stateful renderer; smoothing and street hysteresis persist across frames."""

    def __init__(
        self,
        frame_width: int,
        frame_height: int,
        frame_rate: float,
        route_document: dict,
        road_features: Sequence[RoadFeature],
        theme: dict | None = None,
        show_coordinates: bool = False,
    ):
        self.frame_width = frame_width
        self.frame_height = frame_height
        self.frame_rate = frame_rate if frame_rate > 0 else 30.0
        self.theme = theme or load_theme()
        self.show_coordinates = bool(show_coordinates)
        self.diameter = minimap_diameter(frame_height, self.theme)
        self.road_features = list(road_features or [])
        self.route = _parse_route(route_document)
        self.route_seconds = [point.seconds for point in self.route]
        self.route_segment_starts = [0] if self.route else []
        self.route_segment_starts.extend(
            index
            for index, point in enumerate(self.route[1:], start=1)
            if point.break_before
        )
        self.route_segment_start_seconds = [
            self.route[index].seconds for index in self.route_segment_starts
        ]
        self.route_break_seconds = [
            point.seconds for point in self.route if point.break_before
        ]
        self.route_edge_levels: list[RouteEdgeLevel] = []
        draw_size = self.diameter * SUPERSAMPLE
        world_pixels = (
            256.0
            * (2 ** int(self.theme.get("virtualZoom", 15)))
            * SUPERSAMPLE
        )
        self.route_grid_cell_size = max(1e-9, (draw_size * 0.75) / world_pixels)
        self.road_feature_grid: dict[tuple[int, int], list[int]] = {}
        self.oversized_road_features: list[int] = []
        self._build_road_spatial_index()
        self._build_route_spatial_index()
        self.fallback_location = str(
            (route_document or {}).get("fallbackLocation")
            or (route_document or {}).get("FallbackLocation")
            or ""
        )
        self.fallback_street = self.fallback_location.split(",", 1)[0].strip()
        self.center_world: tuple[float, float] | None = None
        self.bearing: float | None = None
        self.current_street = self.fallback_street
        self.pending_street: str | None = None
        self.pending_street_since = 0.0
        self.last_route_seconds: float | None = None
        self.history_floor_seconds = float("-inf")

    def region(self) -> tuple[int, int, int, int]:
        """The part of the frame render_into can draw on, as (x, y, width, height)."""
        x, y, plate_y, plate_height = self._layout(self.show_coordinates)
        plate_x, plate_width = self._plate_span(x, self.show_coordinates)
        # A name too long for the plate at the smallest font size runs over both edges.
        names = {feature.name for feature in self.road_features if feature.name}
        names.add(self.fallback_street)
        text_width = max(
            _load_font(MINIMUM_STREET_FONT_SIZE, bold=True, cjk=needs_cjk_font(name)).getlength(name)
            for name in names
        )
        overrun = max(0, math.ceil((text_width - plate_width) / 2) + 2)
        left = max(0, min(x, plate_x - overrun))
        right = min(
            self.frame_width,
            max(x + self.diameter, plate_x + plate_width + 1 + overrun),
        )
        bottom = min(self.frame_height, plate_y + plate_height + 1)
        return left, y, right - left, bottom - y

    def _layout(self, with_coordinates: bool) -> tuple[int, int, int, int]:
        """Disc x and y, plate y, plate height."""
        single_line_height = max(24, int(round(self.diameter * 0.135)))
        plate_height = (
            max(single_line_height + 14, int(round(self.diameter * 0.22)))
            if with_coordinates
            else single_line_height
        )
        margin = max(10, int(round(self.frame_height * 0.018)))
        y = max(
            margin,
            self.frame_height - self.diameter - plate_height - margin * 2,
        )
        return margin, y, y + self.diameter + max(4, margin // 3), plate_height

    def _plate_span(self, x: int, with_coordinates: bool) -> tuple[int, int]:
        """Plate x and width."""
        width_ratio = 1.18 if with_coordinates else 0.94
        plate_width = min(
            max(1, self.frame_width - 2),
            int(round(self.diameter * width_ratio)),
        )
        plate_x = x + (self.diameter - plate_width) // 2
        return max(1, min(plate_x, self.frame_width - plate_width - 1)), plate_width

    def render(self, frame_index: int, telemetry: dict | None) -> Image.Image:
        frame = Image.new(
            "RGBA",
            (self.frame_width, self.frame_height),
            (0, 0, 0, 0),
        )
        return self.render_into(frame, frame_index, telemetry)

    def render_into(
        self,
        frame: Image.Image,
        frame_index: int,
        telemetry: dict | None,
    ) -> Image.Image:
        """Composite the minimap into an existing full-frame RGBA image."""
        if frame.mode != "RGBA" or frame.size != (self.frame_width, self.frame_height):
            raise ValueError("destination must be an RGBA image matching the render size")

        if telemetry is None:
            return frame

        output_seconds = frame_index / self.frame_rate
        route_seconds = _pick_number(
            telemetry,
            "routeSeconds",
            "RouteSeconds",
            default=output_seconds,
        )
        if route_seconds is None or not math.isfinite(route_seconds):
            route_seconds = output_seconds

        current = self._route_at(route_seconds)
        if current is None:
            return frame

        explicit_discontinuity = (
            telemetry.get("routeDiscontinuity") is True
            or telemetry.get("RouteDiscontinuity") is True
        )
        clock_discontinuity = (
            self.last_route_seconds is not None
            and (
                route_seconds < self.last_route_seconds
                or route_seconds - self.last_route_seconds
                > max(0.25, 3.0 / self.frame_rate)
            )
        )
        discontinuity = (
            explicit_discontinuity
            or clock_discontinuity
            or self._crossed_route_break(route_seconds)
        )
        if discontinuity:
            self.history_floor_seconds = route_seconds

        speed = _pick_number(telemetry, "vehicleSpeedMps", "speedMps", default=0.0)
        raw_heading = _pick_number(telemetry, "heading", "headingDeg", default=current.heading)
        self._update_camera(current.world, raw_heading, speed, snap=discontinuity)

        local_disc, current_street = self._draw_disc(route_seconds, current)
        self._update_current_street(current_street, route_seconds, force=discontinuity)
        self.last_route_seconds = route_seconds

        coordinate_text = self._coordinate_text(telemetry)
        x, y, plate_y, plate_height = self._layout(bool(coordinate_text))
        frame.alpha_composite(local_disc, (x, y))
        self._draw_plate(frame, x, plate_y, plate_height, coordinate_text)
        return frame

    def _update_camera(
        self,
        target_world: tuple[float, float],
        target_bearing: float,
        speed: float,
        snap: bool = False,
    ) -> None:
        smoothing = self.theme.get("smoothing") or {}
        frame_ms = 1000.0 / self.frame_rate
        center_ms = max(1.0, float(smoothing.get("centerMilliseconds", 180)))
        bearing_ms = max(1.0, float(smoothing.get("bearingMilliseconds", 300)))

        if snap or self.center_world is None:
            self.center_world = target_world
        else:
            alpha = 1.0 - math.exp(-frame_ms / center_ms)
            self.center_world = (
                self.center_world[0] + _wrapped_world_delta(target_world[0], self.center_world[0]) * alpha,
                self.center_world[1] + (target_world[1] - self.center_world[1]) * alpha,
            )

        freeze_below = float(
            smoothing.get("freezeBearingBelowMetresPerSecond", 1)
        )
        if snap or self.bearing is None:
            self.bearing = target_bearing % 360.0
        elif speed >= freeze_below:
            alpha = 1.0 - math.exp(-frame_ms / bearing_ms)
            delta = ((target_bearing - self.bearing + 540.0) % 360.0) - 180.0
            self.bearing = (self.bearing + delta * alpha) % 360.0

    def _draw_disc(
        self,
        elapsed_seconds: float,
        current: RoutePoint,
    ) -> tuple[Image.Image, str | None]:
        draw_size = self.diameter * SUPERSAMPLE
        radius = draw_size / 2
        scale = draw_size / BASELINE_DIAMETER
        disc = Image.new("RGBA", (draw_size, draw_size), (0, 0, 0, 0))
        disc_draw = ImageDraw.Draw(disc)
        disc_draw.ellipse(
            (0, 0, draw_size - 1, draw_size - 1),
            fill=_parse_color(
                (self.theme.get("disc") or {}).get(
                    "background",
                    "rgba(16,20,24,0.55)",
                )
            ),
        )

        map_layer = Image.new("RGBA", (draw_size, draw_size), (0, 0, 0, 0))
        map_draw = ImageDraw.Draw(map_layer)
        visible_features = self._visible_features(draw_size)

        self._draw_roads(map_draw, visible_features, draw_size, scale)
        self._draw_route(map_draw, elapsed_seconds, draw_size, scale)

        current_street, label_candidates = self._street_candidates(
            visible_features,
            draw_size,
        )
        self._draw_cross_street_labels(
            map_layer,
            label_candidates,
            current_street or self.current_street,
            draw_size,
            scale,
        )

        map_layer.putalpha(
            ImageChops.multiply(
                map_layer.getchannel("A"),
                _radial_mask(
                    draw_size,
                    float(
                        (self.theme.get("disc") or {}).get(
                            "maskOpaqueRadius",
                            0.88,
                        )
                    ),
                ),
            )
        )
        disc.alpha_composite(map_layer)

        self._draw_bezel(disc, draw_size, scale)
        self._draw_vehicle(disc, draw_size, scale)
        return (
            disc.resize(
                (self.diameter, self.diameter),
                Image.Resampling.LANCZOS,
            ),
            current_street,
        )

    def _visible_features(self, draw_size: int) -> list[RoadFeature]:
        center = self.center_world
        if center is None:
            return []
        world_pixels = 256.0 * (2 ** int(self.theme.get("virtualZoom", 15))) * SUPERSAMPLE
        world_radius = (draw_size * 0.75) / world_pixels
        min_y = center[1] - world_radius
        max_y = center[1] + world_radius
        cell_size = self.route_grid_cell_size
        min_cell_y = math.floor(min_y / cell_size)
        max_cell_y = math.floor(max_y / cell_size)
        candidates = set(self.oversized_road_features)
        query_bounds = []
        for shifted_center_x in (center[0] - 1.0, center[0], center[0] + 1.0):
            min_x = shifted_center_x - world_radius
            max_x = shifted_center_x + world_radius
            query_bounds.append((min_x, min_y, max_x, max_y))
            min_cell_x = math.floor(min_x / cell_size)
            max_cell_x = math.floor(max_x / cell_size)
            for cell_x in range(min_cell_x, max_cell_x + 1):
                for cell_y in range(min_cell_y, max_cell_y + 1):
                    candidates.update(
                        self.road_feature_grid.get((cell_x, cell_y), ())
                    )
        return [
            self.road_features[index]
            for index in candidates
            if any(
                self.road_features[index].bounds[2] >= query[0]
                and self.road_features[index].bounds[0] <= query[2]
                and self.road_features[index].bounds[3] >= query[1]
                and self.road_features[index].bounds[1] <= query[3]
                for query in query_bounds
            )
        ]

    def _build_road_spatial_index(self) -> None:
        cell_size = self.route_grid_cell_size
        for feature_index, feature in enumerate(self.road_features):
            bounds = feature.bounds
            min_cell_x = math.floor(bounds[0] / cell_size)
            max_cell_x = math.floor(bounds[2] / cell_size)
            min_cell_y = math.floor(bounds[1] / cell_size)
            max_cell_y = math.floor(bounds[3] / cell_size)
            cell_count = (
                (max_cell_x - min_cell_x + 1)
                * (max_cell_y - min_cell_y + 1)
            )
            if cell_count > 256:
                self.oversized_road_features.append(feature_index)
                continue
            for cell_x in range(min_cell_x, max_cell_x + 1):
                for cell_y in range(min_cell_y, max_cell_y + 1):
                    self.road_feature_grid.setdefault((cell_x, cell_y), []).append(
                        feature_index
                    )

    def _draw_roads(
        self,
        draw: ImageDraw.ImageDraw,
        features: Sequence[RoadFeature],
        draw_size: int,
        scale: float,
    ) -> None:
        road_theme = self.theme.get("roads") or {}
        major_color = _with_opacity(
            _parse_color(road_theme.get("majorColor", "#ffffff")),
            float(road_theme.get("majorOpacity", 0.3)),
        )
        minor_color = _with_opacity(
            _parse_color(road_theme.get("minorColor", "#ffffff")),
            float(road_theme.get("minorOpacity", 0.1)),
        )

        project = self._projection(draw_size)
        for feature in features:
            if feature.layer != "transportation" or feature.road_class not in DRIVABLE_ROAD_CLASSES:
                continue
            major = feature.road_class in MAJOR_ROAD_CLASSES
            width = max(1, int(round((1.7 if major else 1.0) * scale)))
            color = major_color if major else minor_color
            for line in feature.lines:
                points = project(line)
                if len(points) >= 2:
                    draw.line(points, fill=color, width=width, joint="curve")

    def _draw_route(
        self,
        draw: ImageDraw.ImageDraw,
        elapsed_seconds: float,
        draw_size: int,
        scale: float,
    ) -> None:
        route_theme = self.theme.get("route") or {}
        route_color = _parse_color(route_theme.get("accentColor", "#37cfee"))
        route_width = max(
            2,
            int(round(float(route_theme.get("widthAt215Pixels", 5)) * scale)),
        )
        history_seconds = float(route_theme.get("historySeconds", 8))
        history_maximum = float(route_theme.get("historyMaximumOpacity", 0.72))
        edge_indices = self._visible_route_edge_indices(
            elapsed_seconds,
            draw_size,
            history_seconds,
        )

        project = self._projection(draw_size)
        for edge in edge_indices:
            draw.line(
                project((edge.before_world, edge.after_world)),
                fill=route_color,
                width=route_width,
            )

        segment_start, segment_end = self._active_segment_indices(elapsed_seconds)
        history_start_seconds = max(
            elapsed_seconds - history_seconds,
            self.history_floor_seconds,
        )
        history_point = bisect.bisect_left(
            self.route_seconds,
            history_start_seconds,
            lo=segment_start,
            hi=segment_end,
        )
        first_history_edge = max(segment_start, history_point - 1)
        current_point = bisect.bisect_right(
            self.route_seconds,
            elapsed_seconds,
            lo=segment_start,
            hi=segment_end,
        )
        for edge_index in range(first_history_edge, min(segment_end - 1, current_point)):
            before = self.route[edge_index]
            after = self.route[edge_index + 1]
            midpoint_seconds = (before.seconds + after.seconds) / 2
            if midpoint_seconds >= elapsed_seconds:
                continue
            opacity = route_history_opacity(
                elapsed_seconds - midpoint_seconds,
                history_seconds,
                history_maximum,
            )
            if opacity > 0:
                draw.line(
                    project((before.world, after.world)),
                    fill=(255, 255, 255, int(round(255 * opacity))),
                    width=max(2, route_width - max(1, int(round(scale)))),
                )

    def _street_candidates(
        self,
        features: Sequence[RoadFeature],
        draw_size: int,
    ) -> tuple[str | None, list[LabelCandidate]]:
        center = (draw_size / 2, draw_size / 2)
        nearest_name: str | None = None
        nearest_distance = float("inf")
        candidates: list[LabelCandidate] = []
        marker_radius = draw_size * 0.13
        project = self._projection(draw_size)

        for feature in features:
            if (
                feature.layer != "transportation_name"
                or feature.road_class not in DRIVABLE_ROAD_CLASSES
                or not feature.name
            ):
                continue
            for line in feature.lines:
                screen_line = project(line)
                if len(screen_line) < 2:
                    continue
                distance, anchor, angle = _line_distance_anchor(screen_line, center)
                if distance < nearest_distance:
                    nearest_name = feature.name
                    nearest_distance = distance
                if math.dist(anchor, center) <= marker_radius:
                    continue
                candidates.append(
                    LabelCandidate(
                        abbreviate_street_name(feature.name),
                        distance=distance,
                        ahead_score=center[1] - anchor[1],
                        anchor=anchor,
                        angle=angle,
                    )
                )

        threshold = max(16.0, draw_size * 0.07)
        return (nearest_name if nearest_distance <= threshold else None), candidates

    def _draw_cross_street_labels(
        self,
        image: Image.Image,
        candidates: Sequence[LabelCandidate],
        current_street: str | None,
        draw_size: int,
        scale: float,
    ) -> None:
        label_theme = self.theme.get("labels") or {}
        selected = select_cross_street_labels(
            candidates,
            abbreviate_street_name(current_street),
            maximum_cross_street_labels(
                self.diameter,
                int(label_theme.get("maximumCrossStreets", 3)),
            ),
            draw_size / 2,
            float(label_theme.get("anchorMaximumRadius", 0.82)),
        )
        font_size = max(
            8 * SUPERSAMPLE,
            int(round(float(label_theme.get("fontSizePixels", 9.5)) * scale)),
        )
        text_color = _parse_color(
            label_theme.get("color", "rgba(255,255,255,0.9)")
        )
        halo_color = _parse_color(label_theme.get("haloColor", "#14181c"))
        halo_width = max(
            1,
            int(round(float(label_theme.get("haloWidthPixels", 1.8)) * scale)),
        )

        accepted_bounds: list[tuple[int, int, int, int]] = []
        center = draw_size / 2
        vehicle_clearance = draw_size * 0.16
        north_radius = max(11, int(round(13 * scale)))
        north_x, north_y = north_badge_position(
            draw_size,
            self.bearing or 0,
            badge_radius=north_radius,
        )
        north_bounds = (
            int(north_x - north_radius - 3),
            int(north_y - north_radius - 3),
            int(north_x + north_radius + 3),
            int(north_y + north_radius + 3),
        )

        for candidate in selected:
            label_layer = Image.new("RGBA", image.size, (0, 0, 0, 0))
            _draw_rotated_text(
                label_layer,
                candidate.name,
                candidate.anchor,
                candidate.angle,
                _load_font(font_size, bold=False, cjk=needs_cjk_font(candidate.name)),
                text_color,
                halo_color,
                halo_width,
            )
            bounds = label_layer.getbbox()
            if bounds is None:
                continue
            if _bounds_intersect(bounds, north_bounds):
                continue
            if _bounds_intersect_circle(bounds, (center, center), vehicle_clearance):
                continue
            if any(_bounds_intersect(bounds, previous) for previous in accepted_bounds):
                continue
            if not _bounds_fit_radial_safe_area(bounds, center, draw_size * 0.43):
                continue
            image.alpha_composite(label_layer)
            accepted_bounds.append(bounds)

    def _draw_bezel(self, image: Image.Image, draw_size: int, scale: float) -> None:
        draw = ImageDraw.Draw(image)
        ring_color = _parse_color(
            (self.theme.get("disc") or {}).get(
                "ringColor",
                "rgba(255,255,255,0.35)",
            )
        )
        ring_width = max(1, int(round(scale * 0.8)))
        inset = ring_width
        draw.ellipse(
            (inset, inset, draw_size - inset - 1, draw_size - inset - 1),
            outline=ring_color,
            width=ring_width,
        )

        center = draw_size / 2
        tick_outer = draw_size * 0.485
        tick_inner = draw_size * 0.455
        tick_color = (255, 255, 255, 105)
        for angle_degrees in (0, 90, 180, 270):
            angle = math.radians(angle_degrees - 90)
            draw.line(
                (
                    center + math.cos(angle) * tick_inner,
                    center + math.sin(angle) * tick_inner,
                    center + math.cos(angle) * tick_outer,
                    center + math.sin(angle) * tick_outer,
                ),
                fill=tick_color,
                width=max(1, int(round(scale))),
            )

        badge_radius = max(11, int(round(13 * scale)))
        north_x, north_y = north_badge_position(
            draw_size,
            self.bearing or 0,
            badge_radius=badge_radius,
        )
        draw.ellipse(
            (
                north_x - badge_radius,
                north_y - badge_radius,
                north_x + badge_radius,
                north_y + badge_radius,
            ),
            fill=(20, 24, 28, 235),
            outline=(255, 255, 255, 100),
            width=max(1, int(round(scale))),
        )
        font = _load_font(max(10, int(round(12 * scale))), bold=True)
        _center_text(draw, (north_x, north_y), "N", font, (255, 255, 255, 240))

    def _draw_vehicle(self, image: Image.Image, draw_size: int, scale: float) -> None:
        draw = ImageDraw.Draw(image)
        center_x = draw_size / 2
        center_y = draw_size / 2
        vehicle_theme = self.theme.get("vehicle") or {}
        width = float(vehicle_theme.get("widthPixels", 24)) * scale
        height = float(vehicle_theme.get("heightPixels", 30)) * scale
        outline = max(2, int(round(2 * scale)))

        outer = [
            (center_x, center_y - height / 2),
            (center_x - width / 2, center_y + height / 2),
            (center_x, center_y + height * 0.28),
            (center_x + width / 2, center_y + height / 2),
        ]
        inner = [
            (center_x, center_y - height * 0.35),
            (center_x - width * 0.30, center_y + height * 0.32),
            (center_x, center_y + height * 0.13),
            (center_x + width * 0.30, center_y + height * 0.32),
        ]
        draw.line(
            outer + [outer[0]],
            fill=(10, 15, 19, 255),
            width=outline * 2,
            joint="curve",
        )
        draw.polygon(outer, fill=(235, 245, 248, 255))
        draw.line(
            outer + [outer[0]],
            fill=(8, 12, 16, 255),
            width=outline,
            joint="curve",
        )
        draw.polygon(inner, fill=(55, 207, 238, 230))

    def _draw_plate(
        self,
        frame: Image.Image,
        x: int,
        y: int,
        height: int,
        coordinate_text: str | None = None,
    ) -> None:
        street = self.current_street or self.fallback_street
        if not street:
            return
        draw = ImageDraw.Draw(frame)
        plate_x, plate_width = self._plate_span(x, bool(coordinate_text))
        draw.rounded_rectangle(
            (plate_x, y, plate_x + plate_width, y + height),
            radius=max(6, height // 3),
            fill=(16, 20, 24, 205),
            outline=(255, 255, 255, 65),
            width=1,
        )
        if coordinate_text:
            street_font = _fitting_font(
                street,
                max(9, int(round(height * 0.31))),
                plate_width - 16,
            )
            coordinate_font = _fitting_font(
                coordinate_text,
                max(7, int(round(height * 0.22))),
                plate_width - 12,
                bold=False,
                minimum_size=7,
            )
            _center_text(
                draw,
                (plate_x + plate_width / 2, y + height * 0.34),
                street,
                street_font,
                (255, 255, 255, 235),
            )
            _center_text(
                draw,
                (plate_x + plate_width / 2, y + height * 0.72),
                coordinate_text,
                coordinate_font,
                (255, 255, 255, 185),
            )
        else:
            font = _fitting_font(
                street,
                max(10, int(round(height * 0.46))),
                plate_width - 18,
            )
            _center_text(
                draw,
                (plate_x + plate_width / 2, y + height / 2),
                street,
                font,
                (255, 255, 255, 235),
            )

    def _coordinate_text(self, telemetry: dict | None) -> str | None:
        if not self.show_coordinates or telemetry is None:
            return None
        latitude = _pick_number(telemetry, "latitude", "Latitude")
        longitude = _pick_number(telemetry, "longitude", "Longitude")
        if (
            latitude is None
            or longitude is None
            or not math.isfinite(latitude)
            or not math.isfinite(longitude)
            or not (-85.05113 <= latitude <= 85.05113)
            or not (-180 <= longitude <= 180)
            or (latitude == 0 and longitude == 0)
        ):
            return None
        return f"{latitude:.5f}, {longitude:.5f}"

    def _update_current_street(
        self,
        candidate: str | None,
        elapsed_seconds: float,
        force: bool = False,
    ) -> None:
        if force:
            self.current_street = candidate or self.fallback_street
            self.pending_street = None
            return
        if not candidate or _street_key(candidate) == _street_key(self.current_street):
            self.pending_street = None
            return
        if _street_key(candidate) != _street_key(self.pending_street):
            self.pending_street = candidate
            self.pending_street_since = elapsed_seconds
            return

        hysteresis_seconds = float(
            (self.theme.get("smoothing") or {}).get(
                "streetHysteresisMilliseconds",
                750,
            )
        ) / 1000.0
        if elapsed_seconds - self.pending_street_since >= hysteresis_seconds:
            self.current_street = candidate
            self.pending_street = None

    def _crossed_route_break(self, elapsed_seconds: float) -> bool:
        if self.last_route_seconds is None or elapsed_seconds < self.last_route_seconds:
            return True
        next_break = bisect.bisect_right(
            self.route_break_seconds,
            self.last_route_seconds + 1e-9,
        )
        return (
            next_break < len(self.route_break_seconds)
            and self.route_break_seconds[next_break] <= elapsed_seconds + 1e-9
        )

    def _active_segment_bounds(self, elapsed_seconds: float) -> tuple[float, float]:
        start_index, end_index = self._active_segment_indices(elapsed_seconds)
        if start_index >= end_index:
            return float("-inf"), float("inf")
        start = self.route[start_index].seconds
        end = (
            self.route[end_index].seconds
            if end_index < len(self.route)
            else float("inf")
        )
        return start, end

    def _active_segment_indices(self, elapsed_seconds: float) -> tuple[int, int]:
        if not self.route_segment_starts:
            return 0, 0
        segment_index = max(
            0,
            bisect.bisect_right(
                self.route_segment_start_seconds,
                elapsed_seconds + 1e-9,
            ) - 1,
        )
        start = self.route_segment_starts[segment_index]
        end = (
            self.route_segment_starts[segment_index + 1]
            if segment_index + 1 < len(self.route_segment_starts)
            else len(self.route)
        )
        return start, end

    def _build_route_spatial_index(self) -> None:
        world_pixels = (
            256.0
            * (2 ** int(self.theme.get("virtualZoom", 15)))
            * SUPERSAMPLE
        )
        quantum = ROUTE_GEOMETRY_QUANTIZATION_PIXELS / world_pixels
        while True:
            level = self._build_route_edge_level(quantum)
            self.route_edge_levels.append(level)
            if len(level.edges) <= MAX_ROUTE_EDGES_PER_FRAME:
                break
            quantum *= 2

    def _build_route_edge_level(self, quantum: float) -> RouteEdgeLevel:
        cell_size = self.route_grid_cell_size
        unique_edges: dict[tuple[int, ...], IndexedRouteEdge] = {}
        segment_index = 0
        for edge_index, (before, after) in enumerate(zip(self.route, self.route[1:])):
            if after.break_before:
                segment_index += 1
                continue
            before_x, before_y = before.world
            after_x = before_x + _wrapped_world_delta(after.world[0], before_x)
            after_y = after.world[1]
            before_key = (
                round(before_x / quantum),
                round(before_y / quantum),
            )
            after_key = (
                round(after_x / quantum),
                round(after_y / quantum),
            )
            if before_key == after_key:
                continue
            first_key, second_key = sorted((before_key, after_key))
            before_world = (before_key[0] * quantum, before_key[1] * quantum)
            after_world = (after_key[0] * quantum, after_key[1] * quantum)
            bounds = (
                min(before_world[0], after_world[0]),
                min(before_world[1], after_world[1]),
                max(before_world[0], after_world[0]),
                max(before_world[1], after_world[1]),
            )
            unique_edges[(segment_index, *first_key, *second_key)] = IndexedRouteEdge(
                segment_index=segment_index,
                source_edge_index=edge_index,
                latest_seconds=after.seconds,
                before_world=before_world,
                after_world=after_world,
                bounds=bounds,
            )

        edges = list(unique_edges.values())
        grid: dict[tuple[int, int], list[int]] = {}
        oversized_edges: list[int] = []
        for indexed_edge, edge in enumerate(edges):
            bounds = edge.bounds
            min_cell_x = math.floor(bounds[0] / cell_size)
            max_cell_x = math.floor(bounds[2] / cell_size)
            min_cell_y = math.floor(bounds[1] / cell_size)
            max_cell_y = math.floor(bounds[3] / cell_size)
            cell_count = (
                (max_cell_x - min_cell_x + 1)
                * (max_cell_y - min_cell_y + 1)
            )
            if cell_count > 256:
                oversized_edges.append(indexed_edge)
                continue
            for cell_x in range(min_cell_x, max_cell_x + 1):
                for cell_y in range(min_cell_y, max_cell_y + 1):
                    grid.setdefault((cell_x, cell_y), []).append(
                        indexed_edge
                    )
        return RouteEdgeLevel(edges, grid, oversized_edges)

    def _visible_route_edge_indices(
        self,
        elapsed_seconds: float,
        draw_size: int,
        history_seconds: float,
    ) -> list[IndexedRouteEdge]:
        if self.center_world is None or len(self.route) < 2:
            return []
        segment_start, segment_end = self._active_segment_indices(elapsed_seconds)
        if segment_end - segment_start < 2:
            return []
        active_segment = max(
            0,
            bisect.bisect_right(self.route_segment_starts, segment_start) - 1,
        )
        world_pixels = (
            256.0
            * (2 ** int(self.theme.get("virtualZoom", 15)))
            * SUPERSAMPLE
        )
        world_radius = (draw_size * 0.75) / world_pixels
        center_x, center_y = self.center_world
        cell_size = self.route_grid_cell_size
        query_bounds: list[tuple[float, float, float, float]] = []
        for shifted_center_x in (center_x - 1.0, center_x, center_x + 1.0):
            min_x = shifted_center_x - world_radius
            max_x = shifted_center_x + world_radius
            query_bounds.append((min_x, center_y - world_radius, max_x, center_y + world_radius))

        for level_index, level in enumerate(self.route_edge_levels):
            candidates = set(level.oversized_edges)
            for query in query_bounds:
                min_cell_x = math.floor(query[0] / cell_size)
                max_cell_x = math.floor(query[2] / cell_size)
                min_cell_y = math.floor(query[1] / cell_size)
                max_cell_y = math.floor(query[3] / cell_size)
                for cell_x in range(min_cell_x, max_cell_x + 1):
                    for cell_y in range(min_cell_y, max_cell_y + 1):
                        candidates.update(level.grid.get((cell_x, cell_y), ()))

            visible = [
                level.edges[edge_index]
                for edge_index in candidates
                if self._route_edge_is_visible(
                    level.edges[edge_index],
                    active_segment,
                    elapsed_seconds,
                    query_bounds,
                )
            ]
            if (
                len(visible) <= MAX_ROUTE_EDGES_PER_FRAME
                or level_index == len(self.route_edge_levels) - 1
            ):
                return visible
        return []

    @staticmethod
    def _route_edge_is_visible(
        edge: IndexedRouteEdge,
        active_segment: int,
        elapsed_seconds: float,
        query_bounds: Sequence[tuple[float, float, float, float]],
    ) -> bool:
        if edge.segment_index != active_segment or edge.latest_seconds <= elapsed_seconds:
            return False
        bounds = edge.bounds
        return any(
            bounds[2] >= query[0]
            and bounds[0] <= query[2]
            and bounds[3] >= query[1]
            and bounds[1] <= query[3]
            for query in query_bounds
        )

    def _route_at(self, seconds: float) -> RoutePoint | None:
        if not self.route:
            return None
        index = bisect.bisect_right(self.route_seconds, seconds)
        if index <= 0:
            return self.route[0]
        if index >= len(self.route):
            return self.route[-1]

        before = self.route[index - 1]
        after = self.route[index]
        if after.break_before:
            return before if seconds < after.seconds else after
        span = after.seconds - before.seconds
        if span <= 0:
            return after
        ratio = max(0.0, min(1.0, (seconds - before.seconds) / span))
        world_x = before.world[0] + _wrapped_world_delta(after.world[0], before.world[0]) * ratio
        world_y = before.world[1] + (after.world[1] - before.world[1]) * ratio
        heading_delta = ((after.heading - before.heading + 540.0) % 360.0) - 180.0
        return RoutePoint(
            seconds=seconds,
            latitude=before.latitude + (after.latitude - before.latitude) * ratio,
            longitude=before.longitude + (after.longitude - before.longitude) * ratio,
            heading=(before.heading + heading_delta * ratio) % 360.0,
            break_before=False,
            world=(world_x, world_y),
        )

    def _projection(
        self,
        draw_size: int,
    ) -> Callable[[Sequence[tuple[float, float]]], list[tuple[float, float]]]:
        """World to disc pixels for the current camera, for a whole line at a time."""
        center_x, center_y = self.center_world or (0.0, 0.0)
        world_pixels = (
            256.0
            * (2 ** int(self.theme.get("virtualZoom", 15)))
            * SUPERSAMPLE
        )
        angle = math.radians(-(self.bearing or 0))
        cosine = math.cos(angle)
        sine = math.sin(angle)
        center_pixel = draw_size / 2

        def project(line: Sequence[tuple[float, float]]) -> list[tuple[float, float]]:
            points = []
            for world_x, world_y in line:
                delta_x = world_x - center_x
                if delta_x > 0.5:
                    delta_x -= 1.0
                elif delta_x < -0.5:
                    delta_x += 1.0
                delta_x *= world_pixels
                delta_y = (world_y - center_y) * world_pixels
                points.append(
                    (
                        center_pixel + (delta_x * cosine - delta_y * sine),
                        center_pixel + (delta_x * sine + delta_y * cosine),
                    )
                )
            return points

        return project


def load_theme(path: str | None = None) -> dict:
    theme_path = path or os.path.join(
        os.path.dirname(os.path.abspath(__file__)),
        "minimap-theme.json",
    )
    with open(theme_path, "r", encoding="utf-8") as theme_file:
        return json.load(theme_file)


def _parse_route(document: dict | None) -> list[RoutePoint]:
    raw_points = (
        (document or {}).get("points")
        or (document or {}).get("Points")
        or []
    )
    result: list[RoutePoint] = []
    for raw in raw_points:
        latitude = _pick_number(raw, "latitude", "Latitude")
        longitude = _pick_number(raw, "longitude", "Longitude")
        seconds = _pick_number(raw, "seconds", "Seconds")
        heading = _pick_number(raw, "heading", "Heading", default=0.0)
        if (
            latitude is None
            or longitude is None
            or seconds is None
            or not (-85.05113 <= latitude <= 85.05113)
            or not (-180 <= longitude <= 180)
            or (latitude == 0 and longitude == 0)
        ):
            continue
        result.append(
            RoutePoint(
                seconds,
                latitude,
                longitude,
                heading % 360.0,
                bool(raw.get("breakBefore") or raw.get("BreakBefore")),
                lonlat_to_world(longitude, latitude),
            )
        )
    result.sort(key=lambda point: point.seconds)
    return result


def _line_distance_anchor(
    line: Sequence[tuple[float, float]],
    target: tuple[float, float],
) -> tuple[float, tuple[float, float], float]:
    best_distance = float("inf")
    best_anchor = line[0]
    best_angle = 0.0
    for start, end in zip(line, line[1:]):
        anchor = _closest_point_on_segment(target, start, end)
        distance = math.dist(anchor, target)
        if distance < best_distance:
            best_distance = distance
            best_anchor = anchor
            best_angle = math.degrees(
                math.atan2(end[1] - start[1], end[0] - start[0])
            )
    if best_angle > 90:
        best_angle -= 180
    elif best_angle < -90:
        best_angle += 180
    return best_distance, best_anchor, best_angle


def _closest_point_on_segment(
    point: tuple[float, float],
    start: tuple[float, float],
    end: tuple[float, float],
) -> tuple[float, float]:
    delta_x = end[0] - start[0]
    delta_y = end[1] - start[1]
    length_squared = delta_x * delta_x + delta_y * delta_y
    if length_squared <= 0:
        return start
    ratio = (
        (point[0] - start[0]) * delta_x
        + (point[1] - start[1]) * delta_y
    ) / length_squared
    ratio = max(0.0, min(1.0, ratio))
    return start[0] + delta_x * ratio, start[1] + delta_y * ratio


@lru_cache(maxsize=8)
def _radial_mask(size: int, opaque_radius: float) -> Image.Image:
    mask = Image.new("L", (size, size), 0)
    pixels = mask.load()
    center = (size - 1) / 2
    radius = size / 2
    for y in range(size):
        delta_y = y - center
        for x in range(size):
            distance_ratio = math.hypot(x - center, delta_y) / radius
            pixels[x, y] = int(
                round(255 * radial_alpha(distance_ratio, opaque_radius))
            )
    return mask


@lru_cache(maxsize=64)
def _text_label(
    text: str,
    font: ImageFont.ImageFont,
    fill: tuple[int, int, int, int],
    stroke_fill: tuple[int, int, int, int],
    stroke_width: int,
) -> Image.Image:
    probe = ImageDraw.Draw(Image.new("RGBA", (1, 1)))
    box = probe.textbbox(
        (0, 0),
        text,
        font=font,
        stroke_width=stroke_width,
    )
    width = max(1, box[2] - box[0] + stroke_width * 4)
    height = max(1, box[3] - box[1] + stroke_width * 4)
    label = Image.new("RGBA", (width, height), (0, 0, 0, 0))
    label_draw = ImageDraw.Draw(label)
    label_draw.text(
        (width / 2, height / 2),
        text,
        font=font,
        fill=fill,
        anchor="mm",
        stroke_width=stroke_width,
        stroke_fill=stroke_fill,
    )
    return label


def _draw_rotated_text(
    destination: Image.Image,
    text: str,
    anchor: tuple[float, float],
    angle: float,
    font: ImageFont.ImageFont,
    fill: tuple[int, int, int, int],
    stroke_fill: tuple[int, int, int, int],
    stroke_width: int,
) -> None:
    label = _text_label(text, font, fill, stroke_fill, stroke_width)
    rotated = label.rotate(-angle, resample=Image.Resampling.BICUBIC, expand=True)
    destination.alpha_composite(
        rotated,
        (
            int(round(anchor[0] - rotated.width / 2)),
            int(round(anchor[1] - rotated.height / 2)),
        ),
    )


def _bounds_intersect(
    first: tuple[int, int, int, int],
    second: tuple[int, int, int, int],
) -> bool:
    return not (
        first[2] <= second[0]
        or first[0] >= second[2]
        or first[3] <= second[1]
        or first[1] >= second[3]
    )


def _bounds_intersect_circle(
    bounds: tuple[int, int, int, int],
    center: tuple[float, float],
    radius: float,
) -> bool:
    closest_x = min(max(center[0], bounds[0]), bounds[2])
    closest_y = min(max(center[1], bounds[1]), bounds[3])
    return math.hypot(closest_x - center[0], closest_y - center[1]) < radius


def _bounds_fit_radial_safe_area(
    bounds: tuple[int, int, int, int],
    center: float,
    radius: float,
) -> bool:
    return all(
        math.hypot(x - center, y - center) <= radius
        for x, y in (
            (bounds[0], bounds[1]),
            (bounds[2], bounds[1]),
            (bounds[0], bounds[3]),
            (bounds[2], bounds[3]),
        )
    )


def _parse_color(value: str | Sequence[int]) -> tuple[int, int, int, int]:
    if isinstance(value, (tuple, list)):
        components = list(value)
        if len(components) == 3:
            components.append(255)
        return tuple(int(component) for component in components[:4])

    text = str(value or "").strip()
    if text.startswith("#"):
        digits = text[1:]
        if len(digits) == 6:
            return (
                int(digits[0:2], 16),
                int(digits[2:4], 16),
                int(digits[4:6], 16),
                255,
            )
        if len(digits) == 8:
            return tuple(int(digits[index:index + 2], 16) for index in range(0, 8, 2))

    match = re.match(
        r"rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)(?:\s*,\s*([\d.]+))?\s*\)",
        text,
        flags=re.IGNORECASE,
    )
    if match:
        alpha = float(match.group(4)) if match.group(4) is not None else 1.0
        if alpha <= 1:
            alpha *= 255
        return (
            int(match.group(1)),
            int(match.group(2)),
            int(match.group(3)),
            int(round(alpha)),
        )
    return 255, 255, 255, 255


def _with_opacity(
    color: tuple[int, int, int, int],
    opacity: float,
) -> tuple[int, int, int, int]:
    return color[0], color[1], color[2], int(round(color[3] * opacity))


@lru_cache(maxsize=32)
def _load_font(size: int, bold: bool = False, cjk: bool = False) -> ImageFont.ImageFont:
    candidates = [
        "/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf"
        if bold
        else "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
        "/System/Library/Fonts/Helvetica.ttc",
        "/usr/share/fonts/TTF/DejaVuSans-Bold.ttf"
        if bold
        else "/usr/share/fonts/TTF/DejaVuSans.ttf",
    ]
    if cjk:
        candidates.insert(0, CJK_FONT)
    for path in candidates:
        try:
            return ImageFont.truetype(path, size)
        except (OSError, ValueError):
            continue
    return ImageFont.load_default()


@lru_cache(maxsize=256)
def _fitting_font(
    text: str,
    start_size: int,
    maximum_width: int,
    bold: bool = True,
    minimum_size: int = MINIMUM_STREET_FONT_SIZE,
) -> ImageFont.ImageFont:
    minimum_size = max(1, minimum_size)
    cjk = needs_cjk_font(text)
    for size in range(start_size, minimum_size - 1, -1):
        font = _load_font(size, bold=bold, cjk=cjk)
        box = font.getbbox(text)
        if box[2] - box[0] <= maximum_width:
            return font
    return _load_font(minimum_size, bold=bold, cjk=cjk)


def _center_text(
    draw: ImageDraw.ImageDraw,
    center: tuple[float, float],
    text: str,
    font: ImageFont.ImageFont,
    fill: tuple[int, int, int, int],
) -> None:
    draw.text(center, text, font=font, fill=fill, anchor="mm")


def _pick_number(
    value: object,
    *keys: str,
    default: float | None = None,
) -> float | None:
    if value is None:
        return default
    for key in keys:
        candidate = value.get(key) if isinstance(value, dict) else getattr(value, key, None)
        try:
            result = float(candidate)
            if math.isfinite(result):
                return result
        except (TypeError, ValueError):
            continue
    return default


@lru_cache(maxsize=None)
def _street_key(name: str | None) -> str:
    return re.sub(r"\s+", " ", (name or "").strip()).casefold()


def _wrapped_world_delta(value: float, origin: float) -> float:
    delta = value - origin
    if delta > 0.5:
        delta -= 1.0
    elif delta < -0.5:
        delta += 1.0
    return delta
