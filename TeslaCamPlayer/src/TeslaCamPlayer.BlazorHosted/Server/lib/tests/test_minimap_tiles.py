import json
import os
import tempfile
import unittest
from unittest import mock

import mapbox_vector_tile

from minimap_tiles import (
    MAX_ROUTE_TILES,
    MAX_TILE_BYTES,
    MAX_TILEJSON_BYTES,
    TileKey,
    _load_url,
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
        def failing_loader(_url, _timeout, _maximum_bytes):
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

    def test_damaged_cached_tiles_are_loaded_again(self):
        # What a full disk or a killed export left behind.
        with tempfile.TemporaryDirectory() as cache_dir:
            first = preflight_route_tiles(ROUTE, cache_dir, loader=_load_test_tile)
            self.assertTrue(first.available)
            tiles = {name: _read(cache_dir, name) for name in os.listdir(cache_dir)}
            self.assertEqual(9, len(tiles))
            cut, empty = sorted(tiles)[:2]
            for name, content in ((cut, tiles[cut][:40]), (empty, b"")):
                with open(os.path.join(cache_dir, name), "wb") as tile_file:
                    tile_file.write(content)

            second = preflight_route_tiles(ROUTE, cache_dir, loader=_load_test_tile)

            self.assertTrue(second.available, second.reason)
            self.assertEqual(len(first.features), len(second.features))
            self.assertEqual(tiles, {name: _read(cache_dir, name) for name in os.listdir(cache_dir)})

    def test_cache_that_cannot_be_written_costs_neither_the_map_nor_a_half_tile(self):
        with tempfile.TemporaryDirectory() as cache_dir:
            with mock.patch("minimap_tiles.os.replace", side_effect=OSError(28, "No space left on device")):
                result = preflight_route_tiles(ROUTE, cache_dir, loader=_load_test_tile)

            self.assertTrue(result.available, result.reason)
            self.assertEqual([], os.listdir(cache_dir))

            not_a_directory = os.path.join(cache_dir, "file")
            open(not_a_directory, "wb").close()
            result = preflight_route_tiles(ROUTE, not_a_directory, loader=_load_test_tile)
            self.assertTrue(result.available, result.reason)

    def test_oversized_route_falls_back_before_network_work(self):
        network_calls = 0

        def unexpected_loader(_url, _timeout, _maximum_bytes):
            nonlocal network_calls
            network_calls += 1
            raise AssertionError("network should not be used for an oversized route")

        # Widely spaced points guarantee more than the bounded z14 tile budget.
        route = [
            {"latitude": 0.5, "longitude": -170 + index * 5}
            for index in range(69)
        ]

        with tempfile.TemporaryDirectory() as cache_dir:
            result = preflight_route_tiles(route, cache_dir, loader=unexpected_loader)

        self.assertFalse(result.available)
        self.assertGreater(result.tile_count, MAX_ROUTE_TILES)
        self.assertIn("tile limit", result.reason)
        self.assertEqual(0, network_calls)

    def test_network_loader_rejects_declared_oversize_without_reading_body(self):
        response = _FakeResponse(b"ignored", content_length=MAX_TILE_BYTES + 1)

        with mock.patch("urllib.request.urlopen", return_value=response):
            with self.assertRaisesRegex(ValueError, "size limit"):
                _load_url("https://example.invalid/tile.pbf", 1, MAX_TILE_BYTES)

        self.assertEqual([], response.read_sizes)

    def test_network_loader_reads_at_most_limit_plus_one(self):
        response = _FakeResponse(b"x" * (MAX_TILEJSON_BYTES + 1))

        with mock.patch("urllib.request.urlopen", return_value=response):
            with self.assertRaisesRegex(ValueError, "size limit"):
                _load_url(
                    "https://example.invalid/tiles.json",
                    1,
                    MAX_TILEJSON_BYTES,
                )

        self.assertEqual([MAX_TILEJSON_BYTES + 1], response.read_sizes)


ROUTE = [{"latitude": 44.4, "longitude": 26.1}]
TEST_TILE = mapbox_vector_tile.encode(
    [
        {
            "name": "transportation",
            "features": [
                {
                    "geometry": "LINESTRING(100 100, 3900 3900)",
                    "properties": {"class": "primary"},
                }
            ],
        }
    ]
)


def _load_test_tile(url, _timeout, _maximum_bytes):
    if url.endswith("planet"):
        return json.dumps({"tiles": ["https://tiles.test/{z}/{x}/{y}.pbf"]})
    return TEST_TILE


def _read(directory, name):
    with open(os.path.join(directory, name), "rb") as tile_file:
        return tile_file.read()


class _FakeResponse:
    def __init__(self, body: bytes, content_length: int | None = None):
        self.body = body
        self.headers = {}
        if content_length is not None:
            self.headers["Content-Length"] = str(content_length)
        self.read_sizes: list[int] = []

    def __enter__(self):
        return self

    def __exit__(self, *_args):
        return False

    def read(self, size: int = -1):
        self.read_sizes.append(size)
        return self.body if size < 0 else self.body[:size]


if __name__ == "__main__":
    unittest.main()
