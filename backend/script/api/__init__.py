"""Bindings for the documented Lua 5.4 host API. All physical input goes through the lease."""
import math
import random
from uuid import uuid4
from typing import Any

from ...storage.errors import StorageError
from ...input_proxy.proxy import InputProxy
from ...types.anchor import AnchoredPoint
from ...types.action_policy import effective_policy, validate_policy
from ..cancel import CheckpointCancelled
from .vision import Resample, ScreenApi, fail
from .variables import execution_counter, regex_extract
from .data_tools import parse_json, wall_time
from .sampling import SamplingApi
from .targets import TargetApi


def number(value, field, minimum=None, maximum=None, default=None):
    if value is None:
        value = default
    if (value is None or type(value) not in (int, float) or not math.isfinite(value)
            or minimum is not None and value < minimum or maximum is not None and value > maximum):
        fail(field, "数值不在允许范围内")
    return value


def integer(value, field):
    if type(value) is not int:
        fail(field, "需要整数")
    return value


_NAMED_KEYS = frozenset({
    "up", "down", "left", "right", "enter", "space", "kana", "convert", "nonconvert",
    "tab", "backspace", "delete", "esc", "ctrl", "shift", "alt", "win",
    "home", "end", "pageup", "pagedown", "insert", "printscreen",
    *(f"f{i}" for i in range(1, 13)),
})


def _is_valid_key_name(name: str) -> bool:
    lowered = name.lower()
    if len(lowered) == 1 and (("a" <= lowered <= "z") or ("0" <= lowered <= "9")):
        return True
    return lowered in _NAMED_KEYS


def validate_hotkey_keys(keys: tuple[Any, ...]) -> list[str]:
    if not 1 <= len(keys) <= 5:
        fail("keys", "hotkey 需要 1 到 5 个按键")
    seen: set[str] = set()
    out: list[str] = []
    for key in keys:
        if not isinstance(key, str) or not key or not _is_valid_key_name(key):
            fail("keys", f"不支持的按键名称：{key}")
        norm = key.lower()
        if norm in seen:
            fail("keys", f"hotkey 存在重复按键：{norm}")
        seen.add(norm)
        out.append(key)
    return out


def milliseconds(value, default):
    return math.ceil(number(value, "duration", 0, 5, default) * 1000)


def hold_fields(hold_ms):
    if hold_ms is None:
        return {}
    return {"hold_ms": number(integer(hold_ms, "hold_ms"), "hold_ms", 0, 1800000)}


class ScriptApi:
    def __init__(self, root):
        self.root = root
        self.screen = ScreenApi(root)
        settings = root.settings.get("input", {})
        self.move_ms = settings.get("move_duration_ms", 200)
        self.type_ms = settings.get("type_interval_ms", 50)
        self.override = {}

    def dispatch(self, kind, revision=None, **action):
        return self._dispatch(kind, revision, action)

    def _dispatch(self, kind, revision, action, *, receipt=False, generation=None, diag=None):
        root = self.root
        proxy = root.controller.input
        if proxy is None or not root.lease:
            raise StorageError("CAPABILITY_DENIED", "当前执行没有输入租约")
        if revision is None:
            revision = 0
            if root.config.binding_id:
                revision = proxy.window_snapshot(root.config.binding_id)["geometry_revision"]
        root.gate.checkpoint()
        if generation is not None and generation != root.pause_generation:
            raise Resample()
        action_id = str(uuid4())
        stack = getattr(root, "stack", ())
        defaults = root.scripts[stack[-1][0]].get("action_policy", {}) if stack else {}
        active = effective_policy(defaults, self.override, kind)
        if len(active)>1:
            action["policy"] = active
        if getattr(root, "trace_stage2", False):
            root.trace("attempt", **self._collect_bounds_diagnostic(proxy, action_id, kind, revision, active, diag))
            root.gate.checkpoint()
            if generation is not None and generation != root.pause_generation:
                raise Resample()
        try:
            options = {"require_ack": True} if receipt and isinstance(proxy, InputProxy) else {}
            confirmed = proxy.dispatch_action(root.id, root.lease, action_id, revision, dict(action, kind=kind),
                                              remaining_ms=root.gate.remaining_ms(), **options)
            if receipt and confirmed is not True:
                raise StorageError("INPUT_FAILED", "宿主未确认派发", details={"delivery_unknown": True})
        except Exception as exc:
            code = getattr(exc, "code", "INPUT_FAILED")
            root.log("error", "input_action", "输入动作失败", action_id=action_id, kind=kind,
                     error_code=code, sample_no=root.sample_no)
            if getattr(root, "trace_stage2", False) and code == "REGION_LIMIT_VIOLATION":
                payload = self._collect_bounds_diagnostic(proxy, action_id, kind, revision, active, diag)
                root.log("error", "input_bounds_diagnostic", "输入越界现场诊断", **payload)
            if getattr(exc, "code", None) in ("INTERNAL_ERROR", "ENGINE_UNAVAILABLE", "PROTOCOL_ERROR"):
                if root.gate.deadline_exceeded():
                    raise CheckpointCancelled() from exc
                raise StorageError("INPUT_FAILED", "宿主未确认输入的最终状态",
                                   details={"delivery_unknown": True}) from exc
            raise
        root.log("info", "input_action", "输入已派发", action_id=action_id, kind=kind,
                 dispatched=True, sample_no=root.sample_no)
        return dict(action_id=action_id, dispatched=True) if receipt else ()

    def _collect_bounds_diagnostic(self, proxy, action_id, kind, revision, active_policy, diag):
        info = dict(diag or {})
        info.update(action_id=action_id, kind=kind, geometry_revision=revision,
                    policy_offset=active_policy.get("offset"), active_policy=active_policy,
                    window_mode=getattr(self.root.config, "window_mode", "foreground"),
                    sampled_policy_offset="unavailable" if active_policy.get("offset") else [0, 0])
        try:
            info["cursor_pos"] = proxy.query_pointer(self.root.id, self.root.lease) if getattr(
                self.root.config, "window_mode", "foreground") == "background" else proxy.query_pointer()
        except Exception:
            info["cursor_pos"] = "unavailable"
        try:
            if self.root.config.binding_id:
                info["window_snapshot"] = proxy.window_snapshot(self.root.config.binding_id)
        except Exception:
            info["window_snapshot"] = "unavailable"
        try:
            if self.screen.capture:
                info["displays"] = [
                    {"id": d.id, "rect": {"x": d.rect.x, "y": d.rect.y, "width": d.rect.width, "height": d.rect.height},
                     "dpi_scale": d.dpi_scale}
                    for d in self.screen.capture.list_displays()
                ]
        except Exception:
            info["displays"] = "unavailable"
        return info

    def pointer(self):
        proxy = self.root.controller.input
        if proxy is None:
            raise StorageError("CAPABILITY_DENIED", "未连接宿主指针服务")
        if getattr(self.root.config, "window_mode", "foreground") == "background":
            point = proxy.query_pointer(self.root.id, self.root.lease)
        else:
            point = proxy.query_pointer()
        return point["x"], point["y"]

    def move_to(self, x, y, duration=None):
        return self.dispatch("move", x=integer(x, "x"), y=integer(y, "y"),
                             duration_ms=self.move_ms if duration is None else milliseconds(duration, .2))

    def click_at(self, x, y, button=None, clicks=None, hold_ms=None):
        return self.dispatch("click", x=integer(x, "x"), y=integer(y, "y"),
                             button="left" if button is None else button, clicks=1 if clicks is None else clicks, **hold_fields(hold_ms))

    def click(self, button=None, clicks=None, hold_ms=None):
        return self.click_at(*self.pointer(), button, clicks, hold_ms)

    def mouse_edge(self, kind, button):
        if getattr(self.root.config, "window_mode", "foreground") == "background":
            raise StorageError("CAPABILITY_DENIED", "后台窗口未声明独立鼠标边沿能力")
        if button not in ("left", "middle", "right"):
            fail("button", "鼠标按钮无效")
        return self.dispatch(kind, button=button)

    def click_anchor(self, anchor, button=None, clicks=None, hold_ms=None):
        AnchoredPoint.parse(anchor)
        return self.dispatch("click_anchor", anchor=anchor, button="left" if button is None else button,
                             clicks=1 if clicks is None else clicks,
                             **hold_fields(hold_ms))

    def drag_anchor(self, points, duration_ms):
        return self.dispatch("drag_anchor", points=points, duration_ms=integer(duration_ms, "duration_ms"))

    def scroll_anchor(self, anchor, delta_raw):
        AnchoredPoint.parse(anchor)
        return self.dispatch("scroll_anchor", anchor=anchor, delta_raw=integer(delta_raw, "delta_raw"))

    def recorded_keys(self, scope, events):
        return self.dispatch("recorded_keys", scope=scope, events=events)

    def drag(self, from_x, from_y, to_x, to_y, duration=None):
        start = {"x": integer(from_x, "from_x"), "y": integer(from_y, "from_y")}
        end = {"x": integer(to_x, "to_x"), "y": integer(to_y, "to_y")}
        return self.dispatch("drag", **{"from": start, "to": end}, duration_ms=milliseconds(duration, 1))

    def _dispatch_hit(self, kind, hit, ox, oy, option, generation, *, clicks=1, hold_ms=None, structured=False, diag=None):
        if hit.get("space") == "image_pixel":
            fail("space", "图内坐标不能派发输入")
        point = dict(x=hit["center"]["x"] + ox, y=hit["center"]["y"] + oy)
        if kind == "move":
            point["duration_ms"] = self.move_ms if option is None else milliseconds(option, .2)
        else:
            button = "left" if option is None else option
            if button not in ("left", "right", "middle"):
                fail("button", "鼠标按钮必须为 left、right 或 middle")
            point.update(button=button, clicks=clicks, **hold_fields(hold_ms))
        self.root.gate.checkpoint()
        if generation != self.root.pause_generation:
            raise Resample()
        merged_diag = dict(diag or {}, space=hit.get("space"), hit_bbox=hit.get("bbox"),
                           hit_center=hit.get("center"), user_offset={"x": ox, "y": oy},
                           target_point={"x": point["x"], "y": point["y"]})
        return self._dispatch(kind, hit["geometry_revision"], point,
                              generation=generation, receipt=structured, diag=merged_diag)

    def target_action(self, kind, target_id, ox=None, oy=None, option=None, hold_ms=None, clicks=1, *, structured=False):
        if kind == "move" and (hold_ms is not None or clicks != 1):
            fail("hold_ms", "移动不接受点击属性")
        hold_fields(hold_ms)
        ox = integer(0 if ox is None else ox, "offset_x")
        oy = integer(0 if oy is None else oy, "offset_y")
        for attempt in range(2):
            try:
                generation = self.root.pause_generation
                result: dict[str, Any] = {}
                if structured:
                    result = self.screen.find_target_v2(target_id)
                    result["kind"] = "click_target" if kind == "click" else "move_to_target"
                    result["dispatch"] = {"dispatched": False}
                    found, matches = result["found"], result["matches"]
                else:
                    found, matches = self.screen.find_target(target_id)
                if not found:
                    return result if structured else False
                receipt = self._dispatch_hit(kind, matches[0], ox, oy, option, generation, structured=structured, hold_ms=hold_ms, clicks=clicks)
                if structured:
                    result["dispatch"] = receipt
                    return result
                return True
            except Exception as exc:
                details = getattr(exc, "details", {}) or {}
                if details.get("partially_dispatched") or details.get("delivery_unknown"):
                    raise StorageError("INPUT_FAILED", str(exc), details=details) from exc
                if attempt or getattr(exc, "code", None) != "STALE_FRAME":
                    raise

    def text_action(self, kind, text, match_mode=None, ox=None, oy=None, button=None, options=None):
        region = None
        clicks = 1
        text_opts = None
        if isinstance(match_mode, dict) and ox is None and oy is None and button is None and options is None:
            opts = match_mode
            extra = next((k for k in opts if k not in (
                "match_mode", "region", "min_confidence", "case_sensitive", "fuzzy_threshold",
                "match_index", "granularity", "offset_x", "offset_y", "button", "clicks")), None)
            if extra is not None:
                fail("options." + str(extra), "存在未声明的文字点击选项")
            match_mode = opts.get("match_mode")
            region = opts.get("region")
            ox = opts.get("offset_x")
            oy = opts.get("offset_y")
            button = opts.get("button")
            clicks = 1 if opts.get("clicks") is None else opts.get("clicks")
            text_opts = {k: opts[k] for k in ("min_confidence", "case_sensitive", "fuzzy_threshold", "match_index", "granularity") if k in opts}
        elif options is not None:
            if not isinstance(options, dict):
                fail("options", "文字点击选项必须为对象")
            extra = next((k for k in options if k not in (
                "region", "min_confidence", "case_sensitive", "fuzzy_threshold",
                "match_index", "granularity", "clicks")), None)
            if extra is not None:
                fail("options." + str(extra), "存在未声明的文字点击选项")
            region = options.get("region")
            clicks = 1 if options.get("clicks") is None else options.get("clicks")
            text_opts = {k: options[k] for k in ("min_confidence", "case_sensitive", "fuzzy_threshold", "match_index", "granularity") if k in options}
        ox = integer(0 if ox is None else ox, "offset_x")
        oy = integer(0 if oy is None else oy, "offset_y")
        button = "left" if button is None else button
        if button not in ("left", "right", "middle"):
            fail("button", "鼠标按钮必须为 left、right 或 middle")
        if type(clicks) is not int or clicks not in (1, 2):
            fail("clicks", "点击次数必须为 1 或 2")
        query = self.screen.parse_text_query(text, match_mode, text_opts, default_index=1)
        clean_opts = {
            "min_confidence": query["min_confidence"],
            "case_sensitive": query["case_sensitive"],
            "fuzzy_threshold": query["fuzzy_threshold"],
            "match_index": query["match_index"],
        }
        # Pausing invalidates a sample, not the STALE_FRAME budget of this Lua call.
        # Keep the budget here even when the window is temporarily unavailable.
        attempt = 0
        while True:
            self.root.gate.checkpoint()
            try:
                generation = self.root.pause_generation
                result = self.screen.find_text_v2(query["text"], query["mode"], region, clean_opts)
                self.root.gate.checkpoint()
                if generation != self.root.pause_generation:
                    continue
                result["kind"] = "click_text"
                result["dispatch"] = {"dispatched": False}
                if not result["found"]:
                    return result
                receipt = self._dispatch_hit(
                    kind, result["matches"][0], ox, oy, button, generation,
                    clicks=clicks, structured=True,
                    diag={"attempt": attempt + 1, "frame_id": result.get("frame_id"), "roi": region},
                )
                result["dispatch"] = receipt
                return result
            except Resample:
                continue
            except Exception as exc:
                details = getattr(exc, "details", {}) or {}
                if details.get("partially_dispatched") or details.get("delivery_unknown"):
                    raise StorageError("INPUT_FAILED", str(exc), details=details) from exc
                code = getattr(exc, "code", None)
                if code == "WINDOW_UNAVAILABLE":
                    self.root.suspend_window()
                    continue
                if attempt or code != "STALE_FRAME":
                    raise
                attempt += 1

    def screen_size(self, display_id=None):
        displays = self.screen.capture.list_displays() if self.screen.capture else ()
        if display_id is None:
            display_id = self.root.config.display_id
            if self.root.config.binding_id:
                rect = self.root.controller.input.window_snapshot(self.root.config.binding_id)["client_rect"]
                def overlap(display):
                    r = display.rect
                    return (max(0, min(rect["x"] + rect["width"], r.x + r.width) - max(rect["x"], r.x))
                            * max(0, min(rect["y"] + rect["height"], r.y + r.height) - max(rect["y"], r.y)))
                best = max(displays, key=overlap, default=None)
                display_id = best.id if best and overlap(best) else None
        for display in displays:
            if display.id == display_id:
                return display.rect.width, display.rect.height
        raise StorageError("DISPLAY_NOT_FOUND", "显示器不存在", field="display_id")

    def wait(self, seconds):
        self.root.wait(number(seconds, "seconds", 0))
        return ()

    def step_delay(self):
        stack = self.root.stack
        policy = (self.root.scripts[stack[-1][0]].get("action_policy") or {}) if stack else {}
        lo, hi = policy.get("delay_ms") or (0, 0)
        return lo / 1000, hi / 1000

    def wait_random(self, minimum, maximum):
        lo = number(minimum, "min", 0)
        return self.wait(random.uniform(lo, number(maximum, "max", lo)))

    def random(self, *args):
        if not args:
            return random.random()
        if len(args) != 2:
            fail("random", "需同时提供两个整数边界")
        lo, hi = (integer(v, "random") for v in args)
        if lo > hi:
            fail("min", "min 超出 max")
        return random.randint(lo, hi)

    def beep(self, frequency=None, duration=None):
        hz = integer(800 if frequency is None else frequency, "frequency")
        if not 37 <= hz <= 32767:
            fail("frequency", "频率需在 37 至 32767 Hz 范围内")
        remaining = milliseconds(duration, .2)
        while remaining:
            self.root.gate.checkpoint()
            part = min(50, remaining)
            self.root.controller.beep(hz, part)
            remaining -= part
        return ()

    def log(self, message, level=None):
        level = "info" if level is None else level
        if not isinstance(message, str) or len(message) > 4096 or level not in ("debug", "info", "warning", "error"):
            fail("log", "日志级别或消息无效")
        self.root.log(level, "script_log", message)
        return ()

    def stop(self, reason=None):
        if reason is not None and not isinstance(reason, str):
            fail("reason", "原因必须为字符串")
        self.root.stop(reason or "script_requested")
        raise CheckpointCancelled()

    def frequency(self, hz):
        self.root.frequency = number(hz, "hz", .1, 30)
        return ()

    def guarded(self, function):
        def invoke(*args):
            while True:
                self.root.gate.checkpoint()
                try:
                    return function(*args)
                except Resample:
                    continue
                except Exception as exc:
                    code = getattr(exc, "code", None)
                    if code == "WINDOW_UNAVAILABLE":
                        self.root.suspend_window()
                        continue
                    details = getattr(exc, "details", {}) or {}
                    if code == "INPUT_FAILED" and (details.get("partially_dispatched") or details.get("delivery_unknown")):
                        self.root.fail(exc)
                        raise CheckpointCancelled() from exc
                    if code == "WINDOW_NOT_FOUND" and self.root.config.binding_id:
                        self.root.fail(exc)
                        raise CheckpointCancelled() from exc
                    raise
        return invoke

    def install(self, vm):
        s = self.screen
        sampling = SamplingApi(s)
        targets = TargetApi(self)
        functions = {
            "find_targets_v2": lambda ids: targets.query(ids),
            "priority_target_v2": lambda ids: targets.query(ids, True),
            "find_first_target_v2": targets.first,
            "find_positions_v2": targets.positions,
            "next_positions_v2": targets.next_page,
            "find_relative_v2": targets.relative,
            "drag_targets_v2": targets.drag,
            "wait_color_change_v2": sampling.wait_color,
            "wait_screen_change_v2": sampling.wait_change,
            "wait_screen_stable_v2": sampling.wait_stable,
            "read_progress_v2": sampling.progress,
            "wall_time_v2": wall_time,
            "parse_json_v2": parse_json,
            "variable_v2": lambda *args: self.root.controller.variable_service.access(self.root, *args),
            "regex_extract_v2": lambda *args: regex_extract(self.root.gate, *args),
            "execution_counter_v2": lambda *args: execution_counter(self.root, *args),
            "find_target_v2": s.find_target_v2, "find_text_v2": s.find_text_v2,
            "find_color_v2": s.find_color_v2, "ocr_v2": s.ocr_v2,
            "capture_screen_v2": s.capture_screen_v2, "get_pixel_color_v2": s.get_pixel_color_v2,
            "wait_for_target_v2": lambda id, timeout=None, interval=None:
                s.poll("one", [id], timeout, interval, structured=True),
            "wait_for_any_target_v2": lambda ids, timeout=None: s.poll("any", ids, timeout, structured=True),
            "wait_for_all_targets_v2": lambda ids, timeout=None: s.poll("all", ids, timeout, structured=True),
            "wait_until_target_disappear_v2": lambda id, timeout=None, interval=None:
                s.poll("gone", [id], timeout, interval, structured=True),
            "wait_for_text_v2": lambda text, match_mode=None, timeout=None, interval=None, region=None, options=None:
                s.poll_text("appear", text, match_mode, timeout, interval, region, options),
            "wait_until_text_disappear_v2": lambda text, match_mode=None, timeout=None, interval=None, region=None, options=None:
                s.poll_text("disappear", text, match_mode, timeout, interval, region, options),
            "move_to_target_v2": lambda *args: self.target_action("move", *args, structured=True),
            "click_target_v2": lambda *args: self.target_action("click", *args, structured=True),
            "click_text_v2": lambda *args: self.text_action("click", *args),
            "find_target": s.find_target,
            "wait_for_target": lambda id, timeout=None, interval=None: s.poll("one", [id], timeout, interval),
            "wait_for_any_target": lambda ids, timeout=None: s.poll("any", ids, timeout),
            "wait_for_all_targets": lambda ids, timeout=None: s.poll("all", ids, timeout),
            "wait_until_target_disappear": lambda id, timeout=None: s.poll("gone", [id], timeout),
            "pointer_mode": lambda: getattr(self.root.config, "window_mode", "foreground"),
            "mouse_down": lambda button: self.mouse_edge("mouse_down", button),
            "mouse_up": lambda button: self.mouse_edge("mouse_up", button),
            "move_to": self.move_to, "click": self.click, "click_at": self.click_at,
            "click_anchor": self.click_anchor, "drag": self.drag,
            "drag_anchor": self.drag_anchor, "scroll_anchor": self.scroll_anchor, "recorded_keys": self.recorded_keys,
            "move_to_target": lambda *args: self.target_action("move", *args),
            "click_target": lambda *args: self.target_action("click", *args),
            "scroll": lambda delta: self.dispatch("scroll", delta=integer(delta, "delta")),
            "press_key": lambda key: self.dispatch("key", key=key, state="tap"),
            "key_down": lambda key: self.dispatch("key", key=key, state="down"),
            "key_up": lambda key: self.dispatch("key", key=key, state="up"),
            "hotkey": lambda *keys: self.dispatch("hotkey", keys=validate_hotkey_keys(keys)),
            "type_text": lambda text, interval=None: self.dispatch("text", text=text,
                interval_ms=self.type_ms if interval is None else milliseconds(interval, .05)),
            "save_png": s.save_png, "capture_screen": s.capture_screen, "release_image": s.release_image, "ocr": s.ocr,
            "find_text": s.find_text, "find_color": s.find_color, "get_pixel_color": s.get_pixel_color,
            "get_screen_size": self.screen_size, "get_mouse_position": self.pointer,
            "wait": self.wait, "wait_random": self.wait_random, "step_delay_v2": self.step_delay, "random": self.random, "beep": self.beep,
            "get_time": self.root.active_time, "log": self.log, "stop_script": self.stop,
            "should_stop": self.root.gate.is_cancelled, "set_recognition_frequency": self.frequency,
            "call_script": self.root.call,
        }
        input_names = ("drag_targets_v2","mouse_down","mouse_up","move_to","move_to_target","move_to_target_v2","click","click_at","click_anchor",
                       "click_target","click_target_v2","click_text_v2",
                       "drag","scroll","press_key","key_down","key_up","hotkey","type_text",
                       "drag_anchor","scroll_anchor","recorded_keys")
        def with_policy(options, name, *args):
            if name not in input_names:
                fail("api_name","需要已注册的输入动作")
            policy = validate_policy(options)
            previous, self.override = self.override, policy
            try:
                return functions[name](*args)
            finally:
                self.override = previous
        functions["action_with_policy"] = with_policy
        for name, fn in functions.items():
            vm.registry.register(name, self.guarded(fn))
        tostring = vm.interop.eval("tostring")
        vm.registry.register("print", lambda *values: self.log("\t".join(tostring(v) for v in values)), raw=True)
