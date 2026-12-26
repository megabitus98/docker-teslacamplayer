import json
import os
import subprocess
import sys
import tempfile
import unittest

from PIL import Image

import hud_renderer
from hud_renderer import HudRenderState, create_hud_frame


WIDTH, HEIGHT = 640, 360
LOCATION = ("Main Street, Springfield", 44.41, 26.16)


def telemetry(index):
    return {
        "vehicleSpeedMps": index * 0.7,
        "steeringWheelAngle": index * 9.0 - 60,
        "gearState": ["GEAR_PARK", "GEAR_DRIVE", "GEAR_REVERSE"][index // 5 % 3],
        "brakeApplied": index % 6 < 2,
        "throttlePct": index * 3.0,
        "leftBlinkerOn": index < 12,
        "rightBlinkerOn": index > 8,
        "autopilotState": ["NONE", "TACC", "AUTOSTEER"][index // 4 % 3],
        "latitude": 44.41 + index * 0.0001,
        "longitude": 26.16,
    }


class HudRendererTests(unittest.TestCase):
    def test_stream_holds_every_drawn_pixel_of_every_frame(self):
        # Repeats and gaps cover the reuse of drawn chips and of whole frames.
        frames = [telemetry(i) for i in range(20)] * 2 + [None, None, None, telemetry(3)]

        regions, images = self._stream(frames)

        self.assertEqual(len(frames), len(images))
        state = HudRenderState(30)
        for index, (data, image) in enumerate(zip(frames, images)):
            hud_renderer._drawn_chips.clear()
            expected = create_hud_frame(WIDTH, HEIGHT, data, False, state, True, *LOCATION)
            actual = Image.new("RGBA", (WIDTH, HEIGHT), (0, 0, 0, 0))
            top = 0
            for x, y, width, height in regions:
                actual.paste(image.crop((0, top, width, top + height)), (x, y))
                top += height
            self.assertEqual(expected.tobytes(), actual.tobytes(), f"frame {index}")

    def test_speed_is_rounded_as_in_the_player(self):
        def frame(kmh):
            data = {**telemetry(3), "vehicleSpeedMps": kmh / 3.6}
            return create_hud_frame(WIDTH, HEIGHT, data, False).tobytes()

        self.assertEqual(frame(60.0), frame(59.6))
        self.assertEqual(frame(59.0), frame(59.4))
        self.assertNotEqual(frame(59.0), frame(60.0))

    @unittest.skipUnless(os.path.exists(hud_renderer.CJK_FONT), "the image has no CJK font")
    def test_chinese_japanese_and_korean_places_are_readable(self):
        def location(text):
            return create_hud_frame(WIDTH, HEIGHT, None, False, None, True, text, 35.68950, 139.69170).tobytes()

        # Characters that the font lacks all look the same.
        texts = ["東京都 1", "東京郡 1", "서울", "서월", "长安街 A", "长安街 B"]
        self.assertEqual(len(texts), len({location(text) for text in texts}))

    def test_other_places_keep_their_font(self):
        self.assertFalse(hud_renderer.needs_cjk_font("Șoseaua Ștefan cel Mare, București (44.45, 26.11) Жщ Ωλ"))
        self.assertFalse(hud_renderer.needs_cjk_font(None))

    def _stream(self, frames):
        with tempfile.TemporaryDirectory() as directory:
            sei_path = os.path.join(directory, "sei.json")
            with open(sei_path, "w", encoding="utf-8") as sei_file:
                json.dump(frames, sei_file)
            output = subprocess.run(
                [
                    sys.executable, hud_renderer.__file__,
                    "--sei-json", sei_path,
                    "--width", str(WIDTH), "--height", str(HEIGHT),
                    "--enable-sei-hud", "--enable-location-overlay",
                    "--location-text", LOCATION[0],
                    "--fallback-lat", str(LOCATION[1]), "--fallback-lon", str(LOCATION[2]),
                ],
                stdout=subprocess.PIPE,
                stderr=subprocess.DEVNULL,
                check=True,
            ).stdout

        header, data = output.split(b"\n", 1)
        regions = [tuple(map(int, region.split(b","))) for region in header.split()]
        size = (max(r[2] for r in regions), sum(r[3] for r in regions))
        frame_length = size[0] * size[1] * 4
        self.assertEqual(0, len(data) % frame_length)
        return regions, [
            Image.frombytes("RGBA", size, data[start:start + frame_length])
            for start in range(0, len(data), frame_length)
        ]


if __name__ == "__main__":
    unittest.main()
