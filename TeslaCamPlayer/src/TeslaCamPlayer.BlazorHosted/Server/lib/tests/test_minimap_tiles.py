import tempfile
import unittest

import mapbox_vector_tile

from minimap_tiles import (
    TileKey,
    decode_transportation_tile,
    lonlat_to_world,
    preflight_route_tiles,
    route_to_tiles,
    world_to_lonlat,
)


class MinimapTileTests(unittest.TestCase):
    def test_tile_math_route_to_z14_tiles(self):
        route = [{"latitude": 44.4119213, "longitude": 26.1679863}]

        tiles = route_to_tiles(route, zoom=14, padding=1)
        center = TileKey.from_lonlat(26.1679863, 44.4119213, 14)

        self.assertEqual(9, len(tiles))
        self.assertIn(center, tiles)
        self.assertIn(TileKey(14, center.x - 1, center.y - 1), tiles)
        self.assertIn(TileKey(14, center.x + 1, center.y + 1), tiles)

    def test_pbf_decode_transportation_only(self):
        tile = mapbox_vector_tile.encode(
            [
                {
                    "name": "transportation",
                    "features": [
                        {
                            "geometry": "LINESTRING(100 100, 3900 3900)",
                            "properties": {"class": "primary"},
                        }
                    ],
                },
                {
                    "name": "transportation_name",
                    "features": [
                        {
                            "geometry": "LINESTRING(100 2000, 3900 2000)",
                            "properties": {
                                "class": "secondary",
                                "name": "Bulevardul Test",
                            },
                        }
                    ],
                },
                {
                    "name": "building",
                    "features": [
                        {
                            "geometry": "POLYGON((0 0,0 100,100 100,100 0,0 0))",
                            "properties": {"render_min_height": 0},
                        }
                    ],
                },
            ]
        )

        features = decode_transportation_tile(tile, TileKey(14, 9382, 5954))

        self.assertEqual(
            {"transportation", "transportation_name"},
            {feature.layer for feature in features},
        )
        self.assertEqual(
            {"primary", "secondary"},
            {feature.road_class for feature in features},
        )
        self.assertEqual(
            ["Bulevardul Test"],
            [feature.name for feature in features if feature.name],
        )

    def test_mercator_roundtrip(self):
        longitude = 26.1679863
        latitude = 44.4119213

        world_x, world_y = lonlat_to_world(longitude, latitude)
        result_longitude, result_latitude = world_to_lonlat(world_x, world_y)

        self.assertAlmostEqual(longitude, result_longitude, places=7)
        self.assertAlmostEqual(latitude, result_latitude, places=7)

    def test_tile_failure_falls_back(self):
        def failing_loader(_url, _timeout):
            raise OSError("network unavailable")

        with tempfile.TemporaryDirectory() as cache_dir:
            result = preflight_route_tiles(
                [{"latitude": 44.4119213, "longitude": 26.1679863}],
                cache_dir,
                loader=failing_loader,
            )

        self.assertFalse(result.available)
        self.assertEqual([], result.features)
        self.assertIn("TileJSON", result.reason)
        self.assertNotIn("44.411", result.reason)


if __name__ == "__main__":
    unittest.main()
