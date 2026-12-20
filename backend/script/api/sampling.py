"""Read-only Lua sampling. Each wait owns at most one baseline between polls."""
from dataclasses import dataclass
from typing import Any

from ...types.conditions import _validate_color_params
from ...types.region import Frame
from ...vision.observation import observation, validate
from ...vision.ports import SessionPixelReader
from ...vision.providers._algo import rgb_within
from ...vision.providers.color import ColorProvider
from .vision import Resample, ScreenApi, fail


def _options(options, *keys):
    from . import integer
    if not isinstance(options, dict) or set(options) - {"region", "tolerance", *keys}:
        fail("options", "采样选项必须为对象且只含当前模式支持的字段")
    tolerance = integer(options.get("tolerance", 0), "tolerance")
    if not 0 <= tolerance <= 255:
        fail("tolerance", "通道容差须在 0–255 之间")
    return tolerance


def _rgb(options, tolerance) -> dict[str, Any]:
    params = dict(color_space="rgb", color=options.get("color"),
                  tolerance=dict.fromkeys("rgb", tolerance))
    _validate_color_params(params)
    return params


@dataclass
class _Segment:
    screen: ScreenApi
    frame: Frame | None = None
    generation: int = -1
    last: float = 0
    stable: float = 0

    def reset(self):
        if self.frame is not None:
            old, self.frame = self.frame, None
            self.screen._release_frame(old)
        self.stable = 0

    def sample(self, options, generation, interval, tolerance, threshold, duration):
        root = self.screen.root
        if generation != self.generation:
            self.reset()
            self.generation = generation
        current = self.screen.capture_frame(options.get("region"))
        try:
            now = root.active_time()
            gap = now - self.last
            self.last = now
            if duration is not None and gap >= 2 * interval:
                self.reset()
            percent = None if self.frame is None else self.screen.capture.change_percent(
                self.frame, current, tolerance, root.gate)
            data = {}
            replace = percent is None
            met = False
            if percent is not None:
                data["change_percent"] = percent
                if duration is None:
                    met = percent > 0 and percent >= threshold
                    replace = options.get("reference") == "previous"
                elif percent > threshold:
                    replace = True
                else:
                    self.stable += min(gap, interval)
                    met = round(self.stable, 9) >= duration
            if replace:
                self.reset()
                self.frame = current
            if duration is not None:
                data["stable_ms"] = round(self.stable * 1000)
            return dict(data=data, frame_id=current.frame_id, space=current.space,
                        geometry_revision=current.geometry_revision), met
        finally:
            if current is not self.frame:
                self.screen._release_frame(current)


class SamplingApi:
    def __init__(self, screen: ScreenApi):
        self.screen = screen
        self.root = screen.root

    def progress(self, options):
        tolerance = _options(options, "color", "mode")
        params = _rgb(options, tolerance)
        mode = options.get("mode", "area")
        if mode not in ("area", "left", "right", "up", "down"):
            fail("mode", "请选择面积或有效的填充方向")
        if options.get("region") is None:
            fail("region", "请指定不含边框的完整进度条内区")
        generation = self.root.pause_generation
        start = self.root.active_time()
        with self.screen.frame(options["region"]) as frame:
            provider = ColorProvider(SessionPixelReader(self.screen.capture.image_store))
            percent = provider.progress_percent(frame, params, mode, self.root.gate)
        self.root.gate.checkpoint()
        if generation != self.root.pause_generation:
            raise Resample()
        return observation("read_progress", round((self.root.active_time() - start) * 1000),
                           data=dict(progress_percent=percent), frame_id=frame.frame_id,
                           geometry_revision=frame.geometry_revision, space=frame.space)

    def wait_color(self, options):
        tolerance = _options(options, "timeout", "interval", "color", "direction", "point")
        params = _rgb(options, tolerance)
        direction = options.get("direction")
        if direction not in ("appear", "disappear"):
            fail("direction", "请选择颜色出现或消失")
        point = options.get("point")
        if "point" in options and ("region" in options or not isinstance(point, dict)
                                   or set(point) != {"x", "y"}):
            fail("point", "请指定单点坐标或识别区域，不能同时指定")

        def sample(*_):
            if point is None:
                row = self.screen.find_color_v2(params, options.get("region"))
                present = row["found"]
            else:
                row = self.screen.get_pixel_color_v2(point["x"], point["y"])
                rgb = row["data"]["rgb"]
                present = rgb_within(**rgb, target=params["color"], tolerance=params["tolerance"])
            return row, present == (direction == "appear")

        return self._poll("wait_color_change", options, sample)

    def wait_change(self, options):
        return self._compare(options, stable=False)

    def wait_stable(self, options):
        return self._compare(options, stable=True)

    def _compare(self, options, stable):
        from . import number
        tolerance = _options(options, "timeout", "interval", "threshold", "mode",
                             "duration" if stable else "reference")
        mode = options.get("mode", "exact")
        if mode not in ("exact", "tolerant") or mode == "exact" and tolerance:
            fail("mode", "精确模式容差必须为零，非零容差请选择 tolerant")
        if options.get("reference", "initial") not in ("initial", "previous"):
            fail("reference", "比较基准须为初始帧或上一帧")
        threshold = number(options.get("threshold"), "threshold", 0, 100, 0)
        duration = None
        if stable:
            duration = number(options.get("duration"), "duration", 0)
            if not duration:
                fail("duration", "稳定时长须大于零")
        segment = _Segment(self.screen)
        try:
            return self._poll("wait_screen_stable" if stable else "wait_screen_change", options,
                              lambda gen, iv: segment.sample(options, gen, iv, tolerance, threshold, duration),
                              segment.reset)
        finally:
            segment.reset()

    def _poll(self, kind, options, sample, reset=lambda: None):
        from . import number
        root = self.root
        timeout = number(options.get("timeout"), "timeout", 0, default=30)
        interval = number(options.get("interval"), "interval", 0, default=1 / root.frequency)
        if not interval:
            fail("interval", "采样间隔须大于零")
        start = root.active_time()
        attempts = 0
        while True:
            root.gate.checkpoint()
            generation = root.pause_generation
            tick = root.active_time()
            try:
                row, met = sample(generation, interval)
                root.gate.checkpoint()
                if generation != root.pause_generation:
                    raise Resample()
            except Resample:
                reset()
                continue
            except Exception as exc:
                reset()
                code = getattr(exc, "code", None)
                if code == "WINDOW_UNAVAILABLE":
                    root.suspend_window()
                    continue
                if code != "STALE_FRAME" or timeout and root.active_time() - start >= timeout:
                    raise
                root.wait(min(interval, max(0, timeout - (root.active_time() - start))) if timeout else interval)
                continue
            attempts += 1
            elapsed = root.active_time() - start
            if met or timeout and elapsed >= timeout:
                fields: dict[str, Any] = dict(kind=kind, status="completed" if met else "timeout",
                              condition_met=met, attempts=attempts, elapsed_ms=round(elapsed * 1000),
                              sample_elapsed_ms=round((root.active_time() - tick) * 1000))
                if "version" in row:
                    return validate(dict(row, **fields))
                return observation(**row, **fields)
            root.wait(min(interval, timeout - elapsed) if timeout else interval)
