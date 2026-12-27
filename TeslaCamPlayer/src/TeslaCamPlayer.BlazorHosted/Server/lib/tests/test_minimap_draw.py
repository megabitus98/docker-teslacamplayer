import math
import unittest

from PIL import Image

from minimap_draw import (
    LabelCandidate,
    MinimapRenderer,
    maximum_cross_street_labels,
    minimap_diameter,
    north_badge_position,
    radial_alpha,
    route_history_opacity,
    select_cross_street_labels,
    _draw_rotated_text,
)
from minimap_tiles import RoadFeature, lonlat_to_world


class MinimapDrawTests(unittest.TestCase):
    def test_sizing_480p_720p_1080p_4k_bounds(self):
        self.assertEqual(96, minimap_diameter(480))
        self.assertEqual(108, minimap_diameter(720))
        self.assertEqual(162, minimap_diameter(1080))
        self.assertEqual(324, minimap_diameter(2160))
        self.assertEqual(324, minimap_diameter(4320))

    def test_small_minimaps_reduce_cross_street_density(self):
        self.assertEqual(1, maximum_cross_street_labels(96, 3))
        self.assertEqual(1, maximum_cross_street_labels(108, 3))
        self.assertEqual(2, maximum_cross_street_labels(162, 3))
        self.assertEqual(3, maximum_cross_street_labels(216, 3))

    def test_heading_rotation_north_badge(self):
        badge_radius = 13
        x, y = north_badge_position(
            215,
            bearing_degrees=111.65,
            badge_radius=badge_radius,
        )

        self.assertLess(x, 215 / 2)
        self.assertGreater(y, 215 / 2)
        self.assertGreaterEqual(x - badge_radius, 0)
        self.assertGreaterEqual(y - badge_radius, 0)
        self.assertLessEqual(x + badge_radius, 215)
        self.assertLessEqual(y + badge_radius, 215)

    def test_label_cap_three(self):
        candidates = [
            LabelCandidate("A", distance=10, ahead_score=5, anchor=(100, 50), angle=0),
            LabelCandidate("B", distance=20, ahead_score=4, anchor=(110, 60), angle=0),
            LabelCandidate("C", distance=30, ahead_score=3, anchor=(120, 70), angle=0),
            LabelCandidate("D", distance=40, ahead_score=2, anchor=(130, 80), angle=0),
            LabelCandidate("E", distance=50, ahead_score=1, anchor=(140, 90), angle=0),
        ]

        selected = select_cross_street_labels(
            candidates,
            current_street="Current",
            maximum=3,
            radius=107.5,
            anchor_maximum_radius=0.82,
        )

        self.assertEqual(["A", "B", "C"], [candidate.name for candidate in selected])

    def test_radial_alpha_88_to_100(self):
        self.assertEqual(1.0, radial_alpha(0.5))
        self.assertEqual(1.0, radial_alpha(0.88))
        self.assertAlmostEqual(0.5, radial_alpha(0.94), places=6)
        self.assertEqual(0.0, radial_alpha(1.0))
        self.assertEqual(0.0, radial_alpha(1.2))

    def test_route_tail_fade_8s(self):
        maximum = 0.72

        self.assertEqual(maximum, route_history_opacity(0, 8, maximum))
        self.assertAlmostEqual(maximum / 2, route_history_opacity(4, 8, maximum))
        self.assertEqual(0.0, route_history_opacity(8, 8, maximum))
        self.assertEqual(0.0, route_history_opacity(12, 8, maximum))

    def test_route_ahead_draws_beyond_thirty_seconds(self):
        start = point(0, 44.4100, 26.1600, 0, True)
        renderer_without_ahead = MinimapRenderer(
            1280,
            720,
            30,
            {"points": [start]},
            [],
        )
        renderer_with_ahead = MinimapRenderer(
            1280,
            720,
            30,
            {
                "points": [
                    start,
                    point(60, 44.4110, 26.1600, 0),
                ]
            },
            [],
        )

        baseline = renderer_without_ahead.render(
            0,
            telemetry(44.4100, 26.1600, 0),
        )
        with_ahead = renderer_with_ahead.render(
            0,
            telemetry(44.4100, 26.1600, 0),
        )

        def is_antialiased_accent(pixel):
            red, green, blue, alpha = pixel
            return red < 120 and green > 140 and blue > 160 and alpha > 0

        baseline_pixels = sum(
            1 for pixel in baseline.get_flattened_data()
            if is_antialiased_accent(pixel)
        )
        ahead_pixels = sum(
            1 for pixel in with_ahead.get_flattened_data()
            if is_antialiased_accent(pixel)
        )
        self.assertGreater(ahead_pixels, baseline_pixels)

    def test_route_ahead_shows_the_rest_of_the_event_after_a_break(self):
        route = {
            "points": [
                point(0, 44.4100, 26.1600, 0, True),
                point(20, 44.4102, 26.1600, 0),
                point(60, 44.4106, 26.1600, 0, True),
                point(80, 44.4108, 26.1600, 0),
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        renderer.center_world = renderer.route[0].world

        def ahead(elapsed_seconds):
            return sorted(
                edge.latest_seconds
                for edge in renderer._visible_route_edge_indices(
                    elapsed_seconds=elapsed_seconds,
                    draw_size=renderer.diameter * 2,
                    history_seconds=8,
                )
            )

        self.assertEqual([20, 80], ahead(5))
        self.assertEqual([80], ahead(30))
        self.assertEqual([], ahead(80))

    def test_long_route_queries_only_edges_intersecting_visible_map(self):
        route = {
            "points": [
                point(index / 4, 44.0, 26.0 + index * 0.00005, 90, index == 0)
                for index in range(14_400)
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        renderer.center_world = renderer.route[0].world

        edge_indices = renderer._visible_route_edge_indices(
            elapsed_seconds=0,
            draw_size=renderer.diameter * 2,
            history_seconds=8,
        )

        self.assertGreater(len(edge_indices), 0)
        self.assertLess(len(edge_indices), 500)

    def test_hour_of_local_loops_has_bounded_display_geometry(self):
        route = {
            "points": [
                point(
                    index / 4,
                    44.0 + math.sin((index % 120) * math.tau / 120) * 0.001,
                    26.0 + math.cos((index % 120) * math.tau / 120) * 0.001,
                    90,
                    index == 0,
                )
                for index in range(14_400)
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        renderer.center_world = renderer.route[0].world

        edge_indices = renderer._visible_route_edge_indices(
            elapsed_seconds=0,
            draw_size=renderer.diameter * 2,
            history_seconds=8,
        )

        self.assertGreater(len(edge_indices), 0)
        self.assertLessEqual(len(edge_indices), 1_024)

    def test_jittered_local_loops_form_one_bounded_route_graph(self):
        route = {
            "points": [
                point(
                    index / 4,
                    44.0
                    + math.sin((index % 120) * math.tau / 120) * 0.001
                    + math.sin(index * 12.9898) * 0.00007,
                    26.0
                    + math.cos((index % 120) * math.tau / 120) * 0.001
                    + math.sin(index * 12.9898) * 0.00007,
                    90,
                    index == 0,
                )
                for index in range(14_400)
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        renderer.center_world = renderer.route[0].world

        edges = renderer._visible_route_edge_indices(
            elapsed_seconds=0,
            draw_size=renderer.diameter * 2,
            history_seconds=8,
        )
        adjacency = {}
        for edge in edges:
            adjacency.setdefault(edge.before_world, set()).add(edge.after_world)
            adjacency.setdefault(edge.after_world, set()).add(edge.before_world)
        pending = [next(iter(adjacency))]
        visited = set()
        while pending:
            node = pending.pop()
            if node in visited:
                continue
            visited.add(node)
            pending.extend(adjacency[node] - visited)

        self.assertGreater(len(edges), 0)
        self.assertLessEqual(len(edges), 1_024)
        self.assertEqual(set(adjacency), visited)

    def test_break_before_snaps_camera_instead_of_gliding_between_cuts(self):
        route = {
            "points": [
                point(0, 44.4100, 26.1600, 0, True),
                point(1, 44.5100, 26.2600, 180, True),
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])

        renderer.render(0, telemetry(44.4100, 26.1600, 0))
        renderer.render(30, telemetry(44.5100, 26.2600, 180))

        self.assertEqual(renderer.route[1].world, renderer.center_world)
        self.assertEqual(180, renderer.bearing)

    def test_route_seconds_selects_full_event_position_beyond_export_duration(self):
        route = {
            "points": [
                point(0, 44.4100, 26.1600, 0, True),
                point(120, 44.4200, 26.1700, 90),
                point(240, 44.4300, 26.1800, 180),
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        data = telemetry(44.4200, 26.1700, 90)
        data["routeSeconds"] = 120

        renderer.render(0, data)

        self.assertEqual(renderer.route[1].world, renderer.center_world)

    def test_explicit_export_cut_snaps_camera_and_resets_history_floor(self):
        route = {
            "points": [
                point(0, 44.4100, 26.1600, 0, True),
                point(60, 44.4200, 26.1700, 90),
                point(120, 44.4300, 26.1800, 180),
            ]
        }
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        first = telemetry(44.4100, 26.1600, 0)
        first["routeSeconds"] = 0
        renderer.render(0, first)
        cut = telemetry(44.4200, 26.1700, 90)
        cut.update(routeSeconds=60, routeDiscontinuity=True)

        renderer.render(1, cut)

        self.assertEqual(renderer.route[1].world, renderer.center_world)
        self.assertEqual(60, renderer.history_floor_seconds)

    def test_coordinate_text_is_default_off_and_formats_five_decimals(self):
        route = {"points": [point(0, 44.41, 26.16, 0, True)]}
        renderer = MinimapRenderer(1280, 720, 30, route, [])

        self.assertIsNone(
            renderer._coordinate_text(telemetry(44.412345, 26.167891, 0))
        )

        enabled = MinimapRenderer(
            1280,
            720,
            30,
            route,
            [],
            show_coordinates=True,
        )
        self.assertEqual(
            "44.41235, 26.16789",
            enabled._coordinate_text(telemetry(44.412345, 26.167891, 0)),
        )

    def test_invalid_current_coordinate_omits_coordinate_line(self):
        renderer = MinimapRenderer(
            1280,
            720,
            30,
            {"points": [point(0, 44.41, 26.16, 0, True)]},
            [],
            show_coordinates=True,
        )

        self.assertIsNone(renderer._coordinate_text(telemetry(0, 0, 0)))

    def test_coordinate_plate_changes_render_and_stays_inside_small_frames(self):
        route = {
            "points": [point(0, 44.41, 26.16, 0, True)],
            "fallbackLocation": "Test Street, Test City",
        }
        data = telemetry(44.412345, 26.167891, 0)
        for width, height in ((854, 480), (1280, 720), (1920, 1080)):
            disabled = MinimapRenderer(width, height, 30, route, [])
            enabled = MinimapRenderer(
                width,
                height,
                30,
                route,
                [],
                show_coordinates=True,
            )

            disabled_frame = disabled.render(0, data)
            enabled_frame = enabled.render(0, data)
            bounds = enabled_frame.getbbox()
            margin = max(10, int(round(height * 0.018)))

            self.assertIsNotNone(bounds)
            self.assertLessEqual(bounds[3], height - margin)
            self.assertNotEqual(disabled_frame.tobytes(), enabled_frame.tobytes())

    def test_missing_telemetry_hides_minimap_instead_of_holding_stale_position(self):
        route = {"points": [point(0, 44.4100, 26.1600, 0, True)]}
        renderer = MinimapRenderer(1280, 720, 30, route, [])

        frame = renderer.render(0, None)

        self.assertIsNone(frame.getbbox())

    def test_render_into_composites_without_allocating_another_full_frame(self):
        route = {"points": [point(0, 44.4100, 26.1600, 0, True)]}
        renderer = MinimapRenderer(1280, 720, 30, route, [])
        destination = Image.new("RGBA", (1280, 720), (0, 0, 0, 0))

        result = renderer.render_into(
            destination,
            0,
            telemetry(44.4100, 26.1600, 0),
        )

        self.assertIs(destination, result)
        self.assertIsNotNone(destination.getbbox())

    def test_region_holds_everything_drawn_even_a_name_wider_than_its_plate(self):
        for name in (
            "Test Street",
            "Boulevard of the Very Long and Rarely Shortened Street Name",
            "東京都新宿区西新宿二丁目甲州街道高速四号新宿線 1",
        ):
            route = {
                "points": [point(0, 44.41, 26.16, 0, True)],
                "fallbackLocation": name,
            }
            for width, height in ((640, 360), (1920, 1080), (480, 960)):
                for with_coordinates in (False, True):
                    renderer = MinimapRenderer(
                        width, height, 30, route, [], show_coordinates=with_coordinates,
                    )
                    x, y, region_width, region_height = renderer.region()
                    frame = renderer.render(0, telemetry(44.41, 26.16, 0))
                    left, top, right, bottom = frame.getbbox()

                    self.assertGreaterEqual(left, x)
                    self.assertGreaterEqual(top, y)
                    self.assertLessEqual(right, x + region_width)
                    self.assertLessEqual(bottom, y + region_height)
                    self.assertLessEqual(x + region_width, width)
                    self.assertLessEqual(y + region_height, height)

    def test_visible_roads_use_spatial_index_instead_of_full_feature_scan(self):
        center = lonlat_to_world(26.16, 44.41)
        local = road_feature(center[0], center[1], "Local")
        distant = [
            road_feature(0.1 + index * 0.00001, 0.1, f"Far {index}")
            for index in range(2_000)
        ]
        renderer = MinimapRenderer(
            1280,
            720,
            30,
            {"points": [point(0, 44.41, 26.16, 0, True)]},
            [local, *distant],
        )
        renderer.center_world = center

        class NoFullIteration(list):
            def __iter__(self):
                raise AssertionError("visible-road lookup scanned every feature")

        renderer.road_features = NoFullIteration(renderer.road_features)
        visible = renderer._visible_features(renderer.diameter * 2)

        self.assertEqual(["Local"], [feature.name for feature in visible])

    def test_rotated_cross_street_text_produces_visible_pixels(self):
        destination = Image.new("RGBA", (240, 240), (0, 0, 0, 0))

        _draw_rotated_text(
            destination,
            "Str. Test",
            (120, 70),
            25,
            __import__("minimap_draw")._load_font(16),
            (255, 255, 255, 230),
            (20, 24, 28, 255),
            2,
        )

        self.assertIsNotNone(destination.getbbox())


def point(seconds, latitude, longitude, heading, break_before=False):
    return {
        "seconds": seconds,
        "latitude": latitude,
        "longitude": longitude,
        "heading": heading,
        "breakBefore": break_before,
    }


def telemetry(latitude, longitude, heading):
    return {
        "latitude": latitude,
        "longitude": longitude,
        "heading": heading,
        "vehicleSpeedMps": 10,
    }


def road_feature(world_x, world_y, name):
    line = ((world_x - 0.000001, world_y), (world_x + 0.000001, world_y))
    return RoadFeature(
        layer="transportation",
        road_class="residential",
        name=name,
        lines=(line,),
        bounds=(line[0][0], world_y, line[1][0], world_y),
    )


if __name__ == "__main__":
    unittest.main()
