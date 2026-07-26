import unittest

from minimap_draw import (
    LabelCandidate,
    minimap_diameter,
    north_badge_position,
    radial_alpha,
    route_history_opacity,
    select_cross_street_labels,
)


class MinimapDrawTests(unittest.TestCase):
    def test_sizing_720p_1080p_4k_bounds(self):
        self.assertEqual(144, minimap_diameter(720))
        self.assertEqual(216, minimap_diameter(1080))
        self.assertEqual(432, minimap_diameter(2160))
        self.assertEqual(120, minimap_diameter(480))
        self.assertEqual(432, minimap_diameter(4320))

    def test_heading_rotation_north_badge(self):
        x, y = north_badge_position(215, bearing_degrees=111.65)

        self.assertLess(x, 215 / 2)
        self.assertGreater(y, 215 / 2)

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


if __name__ == "__main__":
    unittest.main()
