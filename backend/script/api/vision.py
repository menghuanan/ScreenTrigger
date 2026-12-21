"""Screen, image and target operations on the current root's recognition area."""
from contextlib import contextmanager
from dataclasses import asdict
import math
import time
from uuid import uuid4
from typing import Any, Never
from ... import startup_timing

from ...capture.geometry import rect_within
from ...capture.ports import RawImage
from ...storage.errors import StorageError
from ...types.conditions import _validate_color_params
from ...types.region import Rect, Region, validate_region
from ...vision.observation import observation, provider_view, validate
from ...vision.textmatch import (
    DEFAULT_FUZZY_THRESHOLD,
    DEFAULT_MIN_CONFIDENCE,
    MATCH_MODES,
    match_text,
    sort_text_blocks,
)
from ..hostapi import EnvNative


def fail(field, message) -> Never:
    raise StorageError("INVALID_PARAMS", message, field=field)


class Resample(Exception):
    """The root was paused while a read-only operation was in flight."""


class ScreenApi:
    def __init__(self, root):
        self.root = root
        self.capture = root.controller.capture
        self.vision = root.controller.vision
        self.capture_options = ({"window_mode": "background"}
                                if getattr(root.config, "window_mode", "foreground") == "background" else {})

    def region(self, value=None):
        if self.capture is None:
            raise StorageError("CAPABILITY_DENIED", "捕获服务不可用")
        config = self.root.config
        area = self.capture.run_region(config.display_id, config.binding_id, **self.capture_options)
        def rect(value):
            return Rect(value.x, value.y, value.width, value.height)
        for source in (config.region, value):
            if source is None:
                continue
            if isinstance(source, Region):
                narrower = source
            else:
                candidate = source
                if (source is value and isinstance(source, dict)
                        and set(source.keys()) == {"x", "y", "width", "height"}):
                    anchor = ({"binding_id": area.binding_id} if area.binding_id
                              else {"display_id": area.display_id})
                    candidate = dict(source, space=area.space, **anchor)
                narrower = validate_region(candidate)
            if (area.space, area.display_id, area.binding_id) != (
                    narrower.space, narrower.display_id, narrower.binding_id) or not rect_within(rect(narrower), rect(area)):
                raise StorageError("INVALID_REGION", "区域超出当前识别范围或空间不符", field="region")
            area = narrower
        return area

    @contextmanager
    def frame(self, region=None):
        frame = self.capture_frame(region)
        try:
            yield frame
        finally:
            self._release_frame(frame)

    def _release_frame(self, frame):
        self.capture.release_image(frame.image_ref.image_id)
        if getattr(self.root, "trace_stage2", False):
            self.root.trace("release", frame_id=frame.frame_id,
                            retained=self.capture.image_store.has(frame.image_ref.image_id))

    def capture_frame(self, region=None):
        generation = self.root.pause_generation
        area = self.region(region)
        frame = self.capture.capture(area, self.root.gate, **self.capture_options)
        try:
            if getattr(self.root, "trace_stage2", False):
                self.root.trace("capture", frame_id=frame.frame_id, space=frame.space, origin=asdict(frame.origin),
                                roi=asdict(area), geometry_revision=frame.geometry_revision)
            if generation != self.root.pause_generation:
                raise Resample()
            return frame
        except BaseException:
            self._release_frame(frame)
            raise

    def capture_screen(self, region=None):
        frame = self.capture_frame(region)
        ref = asdict(frame.image_ref)
        self.root.images[ref["image_id"]] = ref
        return ref

    def owned(self, image):
        image_id = image.get("image_id") if isinstance(image, dict) else None
        if not isinstance(image_id, str) or self.root.images.get(image_id) != image:
            raise StorageError("IMAGE_EXPIRED", "图像不属于当前执行或引用已失效")
        return image_id

    def release_image(self, image):
        key = image.get("image_id") if isinstance(image, dict) else None
        if isinstance(key, str) and self.root.released_images.get(key) == image:
            return ()
        image_id = self.owned(image)
        self.capture.release_image(image_id)
        self.root.released_images[image_id] = self.root.images.pop(image_id)
        if len(self.root.released_images) > self.capture.image_store.DEFAULT_RELEASED_CAPACITY:
            self.root.released_images.popitem(last=False)
        return ()

    def save_png(self, image):
        from ...image.png import encode_png_bgr
        if not self.root.png_enabled:
            raise StorageError("CAPABILITY_DENIED", "请在运行前选择新建 PNG 文件")
        raw = self.capture.image_store.get(self.owned(image))
        data = encode_png_bgr(raw.data, raw.width, raw.height, self.capture.image_store.png_compression_level)
        if len(data) > 64 * 1024 * 1024:
            fail("image", "PNG 超过 64 MiB")
        action = str(uuid4())
        size = 512 * 1024
        for attempt in range(2):
            try:
                for offset in range(0, len(data), size):
                    self.root.gate.checkpoint()
                    end = min(offset + size, len(data))
                    reply = self.root.controller.text_output("png", self.root.id, action_id=action,
                        offset=offset, hex=data[offset:end].hex(), final_chunk=end == len(data))
                    if reply.get("bytes_written" if end == len(data) else "received") != end:
                        raise StorageError("STORAGE_ERROR", "PNG 提交未确认")
                return len(data)
            except StorageError as exc:
                # Replay exactly the same bytes and action ID to consult the host receipt.
                if attempt or exc.code != "INTERNAL_ERROR" or "timeout_ms" not in (exc.details or {}):
                    raise

    def timing_for_ocr(self, model_id):
        self.root.timing_ocr = str(uuid4())
        return dict(operation_id=self.root.timing_ocr, job_id=None, model_id=model_id,
                    execution_id=self.root.id, script_id=self.root.stack[-1][0] if self.root.stack else self.root.script_id)

    def infer(self, command, image_id, *, timing=None, **params):
        if self.vision is None:
            raise StorageError("CAPABILITY_DENIED", "识别服务不可用")
        generation = self.root.pause_generation
        options = {"catalog": self.root.catalog}
        if command == "recognize_text" and startup_timing.enabled():
            options["timing"] = timing or self.timing_for_ocr(params.get("model_id"))
            startup_timing.mark("ocr_submitted", **options["timing"])
        result = self.vision.run_sync(command, dict(params, image_id=image_id), self.root.gate, **options)
        if "timing" in options:
            startup_timing.mark("ocr_result", **options["timing"], blocks=len(result["blocks"]))
        if generation != self.root.pause_generation:
            raise Resample()
        return result

    def target(self, target_id, image_id, *, structured=False):
        if not isinstance(target_id, str) or not target_id:
            fail("target_id", "目标 ID 必须为非空字符串")
        self.root.reference(target_id)
        return self.infer("evaluate_target_conditions", image_id, target_id=target_id,
                          **({"result_version": 2} if structured else {}))

    def find_target(self, target_id, region=None):
        with self.frame(region) as frame:
            result = self.target(target_id, frame.image_ref.image_id)
            return result["found"], result["matches"]

    def find_target_v2(self, target_id, region=None) -> dict[str, Any]:
        with self.frame(region) as frame:
            return dict(self.target(target_id, frame.image_ref.image_id, structured=True), kind="find_target")

    def poll(self, mode, ids, timeout, interval=None, *, structured=False):
        from . import number
        timeout = number(timeout, "timeout", minimum=0, default=30)
        if interval is not None:
            interval = number(interval, "interval", minimum=0)
        from .targets import check_ids
        check_ids(ids)
        start = self.root.active_time()
        if structured:
            return self._observe_wait(mode, ids, start, timeout, interval)
        while True:
            self.root.gate.checkpoint()
            matches = {}
            with self.frame() as frame:
                for item in ids:
                    result = self.target(item, frame.image_ref.image_id)
                    if result["found"]:
                        hit = result["matches"][0]
                        if mode == "one":
                            return True, hit
                        if mode == "any":
                            return item, hit
                        matches[item] = hit
                    elif mode == "gone":
                        return True
            if mode == "all" and len(matches) == len(ids):
                return True, matches
            delay = interval if interval is not None else 1 / self.root.frequency
            if timeout:
                remaining = timeout - (self.root.active_time() - start)
                if remaining <= 0:
                    nil = EnvNative(None)
                    return {"one": (False, nil), "any": (nil, nil), "all": (False, {}), "gone": False}[mode]
                delay = min(delay, remaining)
            self.root.wait(delay)

    def _observe_wait(self, mode, ids, start, timeout, interval):
        kind = {"one": "wait_for_target", "gone": "wait_until_target_disappear",
                "any": "wait_for_any_target", "all": "wait_for_all_targets"}[mode]
        attempts = 0
        while True:
            self.root.gate.checkpoint()
            generation = self.root.pause_generation
            try:
                with self.frame() as frame:
                    rows = []
                    for item in ids:
                        self.root.gate.checkpoint()
                        if generation != self.root.pause_generation:
                            raise Resample()
                        raw = self.target(item, frame.image_ref.image_id, structured=True)
                        rows.append(dict(raw, kind="find_target"))
                        if mode == "any" and raw["found"]:
                            break
                self.root.gate.checkpoint()
                if generation != self.root.pause_generation:
                    continue
            except Resample:
                continue
            except Exception as exc:
                if getattr(exc, "code", None) != "WINDOW_UNAVAILABLE":
                    raise
                self.root.suspend_window()
                continue
            attempts += 1
            elapsed = self.root.active_time() - start
            hits = sum(row["found"] for row in rows)
            met = {"one": hits == 1, "gone": hits == 0, "all": hits == len(ids), "any": hits > 0}[mode]
            if met or timeout and elapsed >= timeout:
                fields: dict[str, Any] = dict(kind=kind, elapsed_ms=round(elapsed * 1000), attempts=attempts,
                              condition_met=met, status="completed" if met else "timeout")
                if mode in ("one", "gone"):
                    return validate(dict(rows[0], sample_elapsed_ms=rows[0]["elapsed_ms"], **fields))
                from .targets import batch
                return batch(rows, ids, frame_id=frame.frame_id,
                             geometry_revision=frame.geometry_revision, **fields)
            delay = interval if interval is not None else 1 / self.root.frequency
            self.root.wait(min(delay, timeout - elapsed) if timeout else delay)

    def capture_screen_v2(self, region=None):
        start = time.monotonic()
        frame = self.capture_frame(region)
        ref = asdict(frame.image_ref)
        try:
            result = observation("capture_screen", round((time.monotonic() - start) * 1000),
                                 data=dict(image=ref, origin=asdict(frame.origin)), frame_id=frame.frame_id,
                                 geometry_revision=frame.geometry_revision, space=frame.space)
            self.root.gate.checkpoint()
            self.root.images[ref["image_id"]] = ref
            return result
        except BaseException:
            self.capture.release_image(ref["image_id"])
            raise

    def get_pixel_color_v2(self, x, y):
        start = time.monotonic()
        generation = self.root.pause_generation
        rgb = self.get_pixel_color(x, y)
        if generation != self.root.pause_generation:
            raise Resample()
        return observation("get_pixel_color", round((time.monotonic() - start) * 1000),
                           space="screen_physical", data=dict(rgb=rgb, point=dict(x=x, y=y)))

    def get_pixel_color(self, x, y):
        from . import integer
        area = self.region()
        return self.capture.capture_point(integer(x, "x"), integer(y, "y"), area, self.root.gate, **self.capture_options)

    @contextmanager
    def ocr_image(self, image, region):
        if image is None:
            with self.frame(region) as frame:
                yield frame.image_ref.image_id, frame.space, frame.origin.x, frame.origin.y, frame.geometry_revision
            return
        image_id = self.owned(image)
        if region is None:
            yield image_id, "image_pixel", 0, 0, None
            return
        roi = validate_region(region)
        stored = self.capture.image_store.get(image_id)
        if (roi.space != "image_pixel" or roi.image_id != image_id or roi.x < 0 or roi.y < 0
                or roi.x + roi.width > stored.width or roi.y + roi.height > stored.height):
            raise StorageError("INVALID_REGION", "OCR 子区超出图像边界", field="region")
        pixels = memoryview(stored.data)
        rows = []
        for y in range(roi.y, roi.y + roi.height):
            start = (y * stored.width + roi.x) * 3
            rows.append(pixels[start:start + roi.width * 3])
        ref = self.capture.image_store.put(RawImage(roi.width, roi.height, b"".join(rows)), "png")
        try:
            yield ref.image_id, "image_pixel", roi.x, roi.y, None
        finally:
            self.capture.release_image(ref.image_id)

    def parse_text_query(self, text, match_mode=None, options=None, extra_options=None, *, default_index=None):
        mode = "exact" if match_mode is None else match_mode
        if not isinstance(text, str) or not text or mode not in MATCH_MODES:
            fail("text", "文本或匹配模式无效")
        minimum = self.root.settings.get("recognition", {}).get("ocr_min_confidence", DEFAULT_MIN_CONFIDENCE)
        case_sensitive = True
        fuzzy_threshold = DEFAULT_FUZZY_THRESHOLD
        match_index = default_index

        def check_score(value, field):
            if type(value) not in (int, float) or not math.isfinite(value) or not 0 <= float(value) <= 1:
                fail(field, "置信度或阈值必须在 0 到 1 之间")
            return float(value)

        for raw in (options, extra_options):
            if raw is None:
                continue
            if type(raw) in (int, float):
                minimum = check_score(raw, "min_confidence")
                continue
            if not isinstance(raw, dict):
                fail("options", "文字匹配选项必须为对象或置信度数值")
            extra = next((k for k in raw if k not in (
                "min_confidence", "case_sensitive", "fuzzy_threshold", "match_index", "granularity")), None)
            if extra is not None:
                fail("options." + str(extra), "存在未声明的文字匹配选项")
            if raw.get("granularity") is not None:
                if raw["granularity"] != "block":
                    raise StorageError("CAPABILITY_DENIED",
                                       "当前 OCR 能力仅支持整块文字定位，不支持子串字符定位",
                                       field="granularity")
            if "min_confidence" in raw and raw["min_confidence"] is not None:
                minimum = check_score(raw["min_confidence"], "min_confidence")
            if "case_sensitive" in raw and raw["case_sensitive"] is not None:
                if type(raw["case_sensitive"]) is not bool:
                    fail("case_sensitive", "case_sensitive 必须为布尔值")
                case_sensitive = raw["case_sensitive"]
            if "fuzzy_threshold" in raw and raw["fuzzy_threshold"] is not None:
                fuzzy_threshold = check_score(raw["fuzzy_threshold"], "fuzzy_threshold")
            if "match_index" in raw and raw["match_index"] is not None:
                idx = raw["match_index"]
                if type(idx) is not int or idx < 1:
                    fail("match_index", "匹配序号必须为大于等于 1 的整数")
                match_index = idx
        return dict(text=text, mode=mode, min_confidence=minimum, case_sensitive=case_sensitive,
                    fuzzy_threshold=fuzzy_threshold, match_index=match_index)

    @staticmethod
    def _filter_text_blocks(blocks, query):
        selected = [
            b for b in blocks
            if b["confidence"] >= query["min_confidence"]
            and match_text(
                b["text"],
                query["text"],
                mode=query["mode"],
                case_sensitive=query["case_sensitive"],
                fuzzy_threshold=query["fuzzy_threshold"],
            ) is not None
        ]
        ordered = sort_text_blocks(selected)
        idx = query["match_index"]
        if idx is not None:
            return [ordered[idx - 1]] if idx <= len(ordered) else []
        return ordered

    def ocr_v2(self, image=None, region=None, model_id=None, export=None):
        return self.ocr(image, region, model_id, export, kind="ocr")

    def find_text_v2(self, text, match_mode=None, region=None, options=None, extra_options=None):
        query = self.parse_text_query(text, match_mode, options, extra_options)
        return self.ocr(None, region, kind="find_text",
                        select_blocks=lambda blocks: self._filter_text_blocks(blocks, query))

    def poll_text(self, mode, text, match_mode=None, timeout=None, interval=None, region=None, options=None):
        from . import number
        timeout = number(timeout, "timeout", minimum=0, default=30)
        if interval is not None:
            interval = number(interval, "interval", minimum=0)
        query = self.parse_text_query(text, match_mode, options)
        model_id = self.root.settings.get("recognition", {}).get("ocr_model_id")
        if model_id is not None and (not isinstance(model_id, str) or not model_id):
            fail("model_id", "OCR 模型 ID 无效")
        kind = "wait_for_text" if mode == "appear" else "wait_until_text_disappear"
        start = self.root.active_time()
        attempts = 0
        while True:
            self.root.gate.checkpoint()
            generation = self.root.pause_generation
            round_started = time.monotonic()
            try:
                with self.frame(region) as frame:
                    blocks = self.infer("recognize_text", frame.image_ref.image_id, model_id=model_id)["blocks"]
                    selected = self._filter_text_blocks(blocks, query)
                    row = provider_view(
                        "find_text",
                        {"blocks": selected},
                        round((time.monotonic() - round_started) * 1000),
                        frame.space,
                        frame.origin.x,
                        frame.origin.y,
                        frame.geometry_revision,
                        frame_id=frame.frame_id,
                    )
                self.root.gate.checkpoint()
                if generation != self.root.pause_generation:
                    continue
            except Resample:
                continue
            except Exception as exc:
                if getattr(exc, "code", None) != "WINDOW_UNAVAILABLE":
                    raise
                self.root.suspend_window()
                continue
            attempts += 1
            elapsed = self.root.active_time() - start
            met = row["found"] if mode == "appear" else not row["found"]
            if getattr(self.root, "trace_stage2", False):
                self.root.trace("poll", frame_id=frame.frame_id, mode=mode, attempt=attempts, met=met)
            if met or timeout and elapsed >= timeout:
                return validate(dict(
                    row,
                    sample_elapsed_ms=row["elapsed_ms"],
                    kind=kind,
                    elapsed_ms=round(elapsed * 1000),
                    attempts=attempts,
                    condition_met=met,
                    status="completed" if met else "timeout",
                ))
            delay = interval if interval is not None else 1 / self.root.frequency
            self.root.wait(min(delay, timeout - elapsed) if timeout else delay)

    def ocr(self, image=None, region=None, model_id=None, export=None, *, kind=None, select=None, select_blocks=None):
        started = time.monotonic()
        if export is not None and not isinstance(export, bool):
            fail("export", "OCR 导出选项必须为布尔值")
        authorized = getattr(self.root, "export_enabled", False)
        if export is True and not authorized:
            fail("output_token", "请在开始工作时选择 OCR 导出的 TXT 文件。")
        entered_ns = time.perf_counter_ns() if startup_timing.enabled() else None
        if model_id is None:
            model_id = self.root.settings.get("recognition", {}).get("ocr_model_id")
        if model_id is not None and (not isinstance(model_id, str) or not model_id):
            fail("model_id", "OCR 模型 ID 无效")
        timing = self.timing_for_ocr(model_id) if entered_ns is not None else None
        if timing:
            startup_timing.mark("lua_ocr_request", qpc_ns=entered_ns, **timing)
        with self.ocr_image(image, region) as (image_id, space, x, y, revision):
            blocks = self.infer("recognize_text", image_id, model_id=model_id, timing=timing)["blocks"]
            result = None
            if kind:
                meta = self.capture.image_store.get_frame(self.owned(image) if image else image_id)
                source = {"frame_id": meta.frame_id} if meta else {}
                if image:
                    source["image_id"] = image["image_id"]
                if select_blocks is not None:
                    selected = select_blocks(blocks)
                elif select is not None:
                    selected = [b for b in blocks if select(b)]
                else:
                    selected = blocks
                result = provider_view(kind, {"blocks": selected}, round((time.monotonic() - started) * 1000),
                                       space, x, y, revision, **source)
            if authorized and (export is True or kind is None and export is not False):
                binding = self.root.config.binding_id
                if binding and revision is not None:
                    snapshot = self.root.controller.input.window_snapshot(binding)
                    if snapshot["geometry_revision"] != revision:
                        raise Resample()
                self.root.export_blocks(blocks)
            if result is not None:
                return result
            return [dict(block, space=space, polygon=[{"x": p["x"] + x, "y": p["y"] + y}
                         for p in block["polygon"]]) for block in blocks]

    def find_text(self, text, match_mode=None, region=None):
        mode = "exact" if match_mode is None else match_mode
        if not isinstance(text, str) or not text or mode not in MATCH_MODES:
            fail("text", "文本或匹配模式无效")
        minimum = self.root.settings.get("recognition", {}).get(
            "ocr_min_confidence", DEFAULT_MIN_CONFIDENCE)
        blocks = [b for b in self.ocr(None, region) if b["confidence"] >= minimum
                  and match_text(b["text"], text, mode=mode) is not None]
        return bool(blocks), blocks

    def find_color_v2(self, params, region=None):
        if not isinstance(params, dict):
            fail("params", "颜色参数必须为对象")
        _validate_color_params(params)
        with self.frame(region) as frame:
            result = self.infer("detect_color", frame.image_ref.image_id, params=params, result_version=2)
            return dict(result, kind="find_color")

    def find_color(self, params, region=None):
        if not isinstance(params, dict):
            fail("params", "颜色参数必须为对象")
        _validate_color_params(params)
        with self.frame(region) as frame:
            values = self.infer("detect_color", frame.image_ref.image_id, params=params)["matches"]
            matches = []
            for item in values:
                candidate = dict(item, space=frame.space)
                for field in ("bbox", "center"):
                    point = item[field]
                    candidate[field] = dict(point, x=point["x"] + frame.origin.x,
                                            y=point["y"] + frame.origin.y)
                matches.append(candidate)
            return bool(matches), matches
