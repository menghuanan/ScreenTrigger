"""TASK-089..092 deterministic physical-pixel fixtures, without desktop input."""
from threading import Event
from types import SimpleNamespace
import unittest
from unittest.mock import Mock

from backend.capture.errors import CaptureError
from backend.capture.ports import RawImage
from backend.capture.service import CaptureService
from backend.image.store import SessionImageStore
from backend.script.api.sampling import SamplingApi
from backend.script.api.vision import ScreenApi
from backend.script.cancel import CheckpointCancelled
from backend.storage.errors import StorageError
from backend.tests.test_flow_phase2 import NegativeOriginScreen
from backend.types.region import Rect
from backend.vision.observation import observation
from backend.vision.ports import SessionPixelReader
from backend.vision.providers.color import ColorProvider


RED = dict(r=255, g=0, b=0)
ROI = dict(x=0, y=0, width=10, height=10)


class Sampling(unittest.TestCase):
    def setUp(self):
        self.clock = 0.
        self.screen = NegativeOriginScreen()
        self.store = SessionImageStore("sampling")
        self.backend = Mock(name="pixels")
        self.backend.capture_bgr = self.screen.capture_bgr
        self.capture = CaptureService(self.backend, self.screen, self.screen, self.store)
        self.root = SimpleNamespace(
            config=SimpleNamespace(display_id="d", binding_id=None, region=None),
            controller=SimpleNamespace(capture=self.capture, vision=Mock()),
            frequency=1, gate=Mock(), pause_generation=0,
            active_time=lambda: self.clock, wait=self.advance, catalog=None)
        self.api = SamplingApi(ScreenApi(self.root))

    def tearDown(self):
        self.assertEqual(self.store.bytes_used, 0)

    def advance(self, seconds):
        self.clock += seconds

    def frames(self, *counts, value=255):
        # A growing prefix in one channel. Exhaustion is a failure, never a retry.
        self.backend.capture_bgr = Mock(side_effect=[
            RawImage(10, 10, bytes([0, 0, value]) * n + bytes(3 * (100 - n))) for n in counts])

    def test_point_inclusive_and_region_isolation(self):
        options = dict(color=dict(r=10, g=10, b=10), tolerance=2, direction="disappear")
        self.backend.capture_bgr = Mock(side_effect=[
            RawImage(1, 1, bytes([8, 12, 8])), RawImage(1, 1, bytes([8, 13, 8]))])
        row = self.api.wait_color(dict(options, point=dict(x=-80, y=5)))
        self.assertEqual((row["attempts"], row["condition_met"]), (2, True))
        with self.assertRaises(CaptureError) as error:
            self.api.wait_color(dict(options, point=dict(x=-301, y=5)))
        self.assertEqual(error.exception.code, "INVALID_REGION")

        def infer(command, params, gate, **kwargs):
            self.assertEqual(command, "detect_color")
            image = self.store.get_frame(params["image_id"])
            assert image is not None
            result = ColorProvider(SessionPixelReader(self.store)).recognize(
                SimpleNamespace(image_ref=self.store.get(params["image_id"]), space=image.space),
                params, gate)
            self.assertFalse(result.candidates)
            return observation("detect_color", 0, frame_id=image.frame_id)

        self.root.controller.vision.run_sync.side_effect = infer
        # Only pixels to the left of the requested ROI change.
        def read(x, y, w, h, gate):
            self.assertEqual((x, y, w, h), (0, 0, 10, 10))
            return RawImage(w, h, bytes([int(self.clock) if x < 0 else 0, 0, 0]) * w * h)
        self.backend.capture_bgr = read
        row = self.api.wait_color(dict(options, region=ROI, direction="appear", timeout=2))
        self.assertEqual((row["status"], row["attempts"]), ("timeout", 3))
        self.assertTrue(self.api.wait_color(dict(options, region=ROI))["condition_met"])

    def test_equal_hash_threshold_and_tolerance(self):
        self.frames(0, 0, 1)
        row = self.api.wait_change(dict(region=ROI, threshold=1))
        self.assertEqual((row["attempts"], row["data"]), (3, {"change_percent": 1}))
        self.assertTrue(row["condition_met"])
        self.frames(0, 1)
        self.assertEqual(self.api.wait_change(dict(region=ROI, threshold=1.01, timeout=1))["status"], "timeout")
        self.frames(0, 1, value=5)
        self.assertFalse(self.api.wait_change(dict(region=ROI, mode="tolerant", tolerance=5, timeout=1))["condition_met"])
        for reference in ("previous", "initial"):
            self.frames(0, 1, 2)
            row = self.api.wait_change(dict(region=ROI, reference=reference, threshold=2, timeout=2))
            self.assertEqual(row["condition_met"], reference == "initial")

    def test_pure_window_translation_discards_baseline(self):
        self.root.config.binding_id = "w"
        self.frames(0, 100, 99)
        def move(seconds):
            self.advance(seconds)
            self.screen.client_rect = Rect(129, 151, 504, 221)
        self.root.wait = move
        row = self.api.wait_change(dict(region=ROI, threshold=1))
        self.assertEqual((row["attempts"], row["data"]["change_percent"]), (3, 1))

    def test_stable_segment_uses_fixed_start_and_resets_on_interrupt(self):
        self.frames(0, 1, 2, 2, 2)
        row = self.api.wait_stable(dict(region=ROI, threshold=1, duration=2))
        self.assertEqual((row["attempts"], row["data"]["stable_ms"]), (5, 2000))
        self.frames(0, 100, 0, 100)
        row = self.api.wait_stable(dict(region=ROI, duration=1, timeout=3))
        self.assertEqual((row["status"], row["data"]["stable_ms"]), ("timeout", 0))

    def test_pause_and_missed_frame_cannot_extend_a_segment(self):
        self.frames(0, 0, 0, 0, 0, 0)
        def interrupted(seconds):
            self.advance(seconds)
            if self.clock == 2:
                self.root.pause_generation += 1
            if self.clock == 3:
                self.advance(4)
        self.root.wait = interrupted
        row = self.api.wait_stable(dict(region=ROI, duration=2))
        self.assertEqual((row["attempts"], row["elapsed_ms"]), (6, 9000))

    def test_vm_pause_then_stop_releases_baseline_without_input(self):
        from backend.tests.test_execution_runtime import ExecutionRuntime
        case = ExecutionRuntime()
        self.addCleanup(case.doCleanups)
        case.setUp()
        compared = Event()
        compare = case.capture.change_percent

        def tracked(*args):
            result = compare(*args)
            compared.set()
            return result

        case.capture.change_percent = Mock(side_effect=tracked)
        source = 'wait_screen_stable_v2{duration=30,interval=0.05,timeout=0}; click()'
        root = case.start(case.save(source))
        self.assertTrue(compared.wait(4))
        case.controller.command("pause_script", {"execution_id": root})
        case.await_state(root, "paused")
        case.controller.stop_all()
        case.await_state(root, "cancelled")
        self.assertEqual(case.store.bytes_used, 0)
        self.assertFalse(case.input.actions)

    def test_stale_capture_discards_segment(self):
        still = RawImage(10, 10, bytes(300))
        self.backend.capture_bgr = Mock(side_effect=[
            still, CaptureError("STALE_FRAME", "moved"), still, still])
        result = self.api.wait_stable(dict(region=ROI, duration=1, timeout=4))
        self.assertEqual((result["attempts"], result["elapsed_ms"]), (3, 3000))

    def test_cancel_and_error_release(self):
        def stop(seconds):
            raise CheckpointCancelled()
        self.root.wait = stop
        for operation, opts in [(self.api.wait_stable, dict(duration=1)), (self.api.wait_change, {}),
                                (self.api.wait_color, dict(color=RED, point=dict(x=3,y=4), direction="appear"))]:
            with self.assertRaises(CheckpointCancelled):
                operation(dict(timeout=0, **opts))
            self.assertEqual(self.store.bytes_used, 0)
        self.root.wait = self.advance
        self.backend.capture_bgr = Mock(side_effect=[RawImage(10, 10, bytes(300)), CaptureError("CAPTURE_FAILED", "fixture")])
        with self.assertRaises(CaptureError):
            self.api.wait_change(dict(region=ROI))

    def test_full_inner_region_area_length_noise_and_reverse(self):
        for mode, width, height in [("area", 100, 10), ("right", 100, 10), ("left", 100, 10),
                                    ("up", 10, 100), ("down", 10, 100)]:
            for filled in (0, 37, 100):
                def read(x, y, w, h, gate):
                    self.assertEqual((x, y, w, h), (1, 1, width, height))
                    def match(i, j):
                        distance = {"left": w-1-i, "up": h-1-j, "down": j}.get(mode, i)
                        return (distance < filled or (mode != "area" and distance == 70)
                                or (mode != "area" and i == j == 0))
                    return RawImage(w, h, b"".join(b"\0\0\xff" if match(i,j) else bytes(3)
                                                  for j in range(h) for i in range(w)))
                self.backend.capture_bgr = read
                row = self.api.progress(dict(region=dict(x=1, y=1, width=width, height=height), color=RED, mode=mode))
                self.assertEqual(row["data"], dict(progress_percent=filled))
                self.assertEqual(row["matches"], [])
        with self.assertRaises(StorageError):
            self.api.progress(dict(color=RED, region=dict(ROI, x=499)))
        with self.assertRaises(StorageError):
            self.api.wait_change(dict(region=ROI, threshold=101))
