"""Phase 2 end-to-end Win32 window verification ("加载中 -> 确定 -> 完成").

Reuses the desktop DLL host and Win32 GDI text painting on a dedicated window to test:
1. Main chain: wait_until_text_disappear_v2("加载中") -> find_text_v2("确定") -> call_script -> click_text_v2("确定") -> find_text_v2("完成") -> Switch -> hotkey("ctrl","shift","s")
2. Hotkey key-down order (Ctrl -> Shift -> S) & reverse key-up order (S -> Shift -> Ctrl)
3. Four branch/error paths: miss (zero click), wait timeout, user cancel, child call error (script_id/line/call_stack)
4. Legacy recording script roundtrip validation against the window catalog
"""
from __future__ import annotations

import argparse
import ctypes as ct
from ctypes import wintypes as wt
import hashlib
import json
import traceback
import multiprocessing as mp
import os
from pathlib import Path
import sys
import time
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "tools/probes/windows"))
import common  # noqa: E402
from input_probe import make_foreground  # noqa: E402
from verify_p1_runtime import Host, Window, wait  # noqa: E402

user32 = common.user32
gdi32 = common.gdi32
WM_PAINT = 0x000F
WM_LBUTTONDOWN = 0x0201
WM_LBUTTONUP = 0x0202
# Local window messages only. No hooks, global keyboard capture, or layout changes.
CONTEXT_MESSAGES = {
    0x0007: "focus", 0x0008: "blur", 0x001C: "activation",
    0x0050: "layout_request", 0x0051: "layout_change",
    0x010D: "ime_start", 0x010E: "ime_end", 0x0290: "ime_down", 0x0291: "ime_up",
}
KEY_EDGES = [["down", 17], ["down", 16], ["down", 83], ["up", 83], ["up", 16], ["up", 17]]
WM_KEYDOWN = 0x0100
WM_KEYUP = 0x0101
WM_SYSKEYDOWN = 0x0104
WM_SYSKEYUP = 0x0105

user32.BeginPaint.argtypes = [ct.c_void_p, ct.c_void_p]
user32.BeginPaint.restype = ct.c_void_p
user32.EndPaint.argtypes = [ct.c_void_p, ct.c_void_p]
user32.InvalidateRect.argtypes = [ct.c_void_p, ct.c_void_p, ct.c_int]
user32.DrawTextW.argtypes = [ct.c_void_p, wt.LPCWSTR, ct.c_int, ct.POINTER(wt.RECT), wt.UINT]
user32.WindowFromPoint.argtypes = [wt.POINT]
user32.WindowFromPoint.restype = ct.c_void_p
gdi32.CreateFontW.restype = ct.c_void_p
gdi32.SelectObject.argtypes = [ct.c_void_p, ct.c_void_p]
gdi32.SelectObject.restype = ct.c_void_p
gdi32.SetBkMode.argtypes = [ct.c_void_p, ct.c_int]
gdi32.SetTextColor.argtypes = [ct.c_void_p, wt.DWORD]


gdi32.GetTextExtentPoint32W.argtypes = [ct.c_void_p, wt.LPCWSTR, ct.c_int, ct.POINTER(wt.SIZE)]
gdi32.DeleteObject.argtypes = [ct.c_void_p]
user32.GetDpiForWindow.argtypes = [wt.HWND]
user32.GetFocus.restype = wt.HWND
user32.SetFocus.argtypes = [wt.HWND]
user32.SetFocus.restype = wt.HWND
user32.BringWindowToTop.argtypes = [wt.HWND]
user32.GetKeyboardLayout.argtypes = [wt.DWORD]
user32.GetKeyboardLayout.restype = wt.HANDLE
user32.GetKeyState.argtypes = [ct.c_int]
user32.GetKeyState.restype = ct.c_short
user32.GetMessageTime.restype = wt.LONG
user32.GetMessageExtraInfo.restype = ct.c_ssize_t
user32.GetAsyncKeyState.argtypes = [ct.c_int]
user32.GetAsyncKeyState.restype = ct.c_short


def shortcut_availability():
    # Probe from the driver thread only. Never own the chord during execution.
    api = ct.WinDLL("user32", use_last_error=True)
    api.RegisterHotKey.argtypes = [wt.HWND, ct.c_int, wt.UINT, wt.UINT]
    api.UnregisterHotKey.argtypes = [wt.HWND, ct.c_int]
    probe_id = 0x527
    stamp = time.monotonic_ns()
    ct.set_last_error(0)
    if not api.RegisterHotKey(None, probe_id, 0x0002 | 0x0004, 0x53):  # Ctrl + Shift + S
        code = ct.get_last_error()
        return dict(status="occupied" if code == 1409 else "unknown", winerror=code, monotonic_ns=stamp)
    if not api.UnregisterHotKey(None, probe_id):
        raise ct.WinError(ct.get_last_error())
    return dict(status="available", released=True, monotonic_ns=stamp, released_ns=time.monotonic_ns())


def unavailable_reason(probe):
    if probe["status"] == "available" and probe.get("released"):
        return None
    why = "已被注册" if probe["status"] == "occupied" else "可用性未知"
    return f"Ctrl+Shift+S {why}（Win32 {probe.get('winerror')}），未启动主链"


def snapshot(hwnd):
    pt, rect = wt.POINT(), wt.RECT()
    assert user32.GetCursorPos(ct.byref(pt)) and user32.GetClientRect(hwnd, ct.byref(rect))
    return dict(monotonic_ns=time.monotonic_ns(), foreground=user32.GetForegroundWindow(), hwnd=hwnd,
                client_origin=list(common.client_screen_origin_helper(hwnd)), size=[rect.right, rect.bottom],
                dpi=user32.GetDpiForWindow(hwnd), cursor=[pt.x, pt.y],
                held=[v for v in (1, 2, 4, 16, 17, 18, 83, 91, 92) if user32.GetAsyncKeyState(v) & 0x8000])


def thread_context():
    # Called on the receiver thread only. GetKeyState follows its input queue.
    return dict(focus=user32.GetFocus(), layout=user32.GetKeyboardLayout(0),
                queued_held=[vk for vk in (16, 17, 83) if user32.GetKeyState(vk) & 0x8000])


class PAINTSTRUCT(ct.Structure):
    _fields_ = [
        ("hdc", ct.c_void_p),
        ("fErase", ct.c_int),
        ("rcPaint", wt.RECT),
        ("fRestore", ct.c_int),
        ("fIncUpdate", ct.c_int),
        ("rgbReserved", ct.c_byte * 32),
    ]


class StageWindow(common.MiniWindow):
    def __init__(self, title: str, x: int, y: int, w: int, h: int):
        self.label_text = "加载中"
        self.clicks = []
        self.bounds = None
        self.painted = None
        self.ups = []
        self.key_events = []
        self.queue_events = []
        self.timeline = []
        self.changes = []
        self.last_position = None
        self.overflow = False
        self.font = gdi32.CreateFontW(-48, 0, 0, 0, 700, 0, 0, 0, 1, 0, 0, 4, 0, "Microsoft YaHei UI")
        super().__init__(title, x, y, w, h, bg_brush=gdi32.GetStockObject(0))  # WHITE_BRUSH=0

    def set_text(self, text: str):
        self.label_text = text
        if self.hwnd:
            user32.InvalidateRect(self.hwnd, None, 1)

    def reset_case(self):
        self.clicks.clear()
        self.ups.clear()
        self.key_events.clear()
        self.queue_events.clear()
        self.timeline.clear()
        self.changes.clear()
        self.last_position = None
        self.overflow = False

    def pump(self, ms=100):
        # Same message loop as MiniWindow, with a second observation point before translation.
        msg = common.MSG()
        end = time.perf_counter() + ms / 1000
        while time.perf_counter() < end:
            while user32.PeekMessageW(ct.byref(msg), None, 0, 0, 1):
                if msg.hwnd == self.hwnd and msg.message in (WM_KEYDOWN, WM_SYSKEYDOWN, WM_KEYUP, WM_SYSKEYUP):
                    if len(self.queue_events) < 128:
                        self.queue_events.append(dict(
                            monotonic_ns=time.monotonic_ns(), message_time_ms=msg.time,
                            direction="down" if msg.message in (WM_KEYDOWN, WM_SYSKEYDOWN) else "up",
                            vk=msg.wParam if msg.wParam in (16, 17, 83) else "unexpected",
                            previously_down=bool(msg.lParam & (1 << 30)),
                            host_tag=user32.GetMessageExtraInfo() == 0x5354494E))
                    else:
                        self.overflow = True
                user32.TranslateMessage(ct.byref(msg))
                user32.DispatchMessageW(ct.byref(msg))
            time.sleep(0.005)

    def record_context(self):
        at = snapshot(self.hwnd)
        position = (at["client_origin"], at["size"], at["dpi"], at["cursor"], at["foreground"] == self.hwnd)
        if self.last_position != position:
            self.last_position = position
            if len(self.changes) < 128:
                self.changes.append(at)
            else:
                self.overflow = True

    def record_message(self, name, **fields):
        if len(self.timeline) >= 128:
            self.overflow = True
            return
        self.timeline.append(dict(event=name, monotonic_ns=time.monotonic_ns(),
                                  message_time_ms=user32.GetMessageTime() & 0xFFFFFFFF,
                                  foreground=user32.GetForegroundWindow() == self.hwnd,
                                  **thread_context(), **fields))

    def observation(self):
        return dict(text=self.painted, bounds=self.bounds, ups=list(self.ups),
                    snapshot=snapshot(self.hwnd), receiver=thread_context(),
                    clicks=list(self.clicks), keys=list(self.key_events), queue=list(self.queue_events))

    def settle(self, clicks, keys):
        # A terminal host state does not drain this thread's Win32 input queue.
        # Preserve the first view, continue pumping the SAME execution, then
        # require a quiet interval too so duplicate/late edges remain visible.
        first = self.observation()
        start = quiet_since = time.monotonic()
        count = len(self.timeline)
        while True:
            self.pump(10)
            self.record_context()
            now = time.monotonic()
            if len(self.timeline) != count:
                count = len(self.timeline)
                quiet_since = now
            final = self.observation()
            ready = (min(len(self.clicks), len(self.ups)) >= clicks and len(self.key_events) >= keys
                     and not final["snapshot"]["held"] and not final["receiver"]["queued_held"]
                     and now - quiet_since >= 0.12)
            if ready or now - start >= 1.5:
                final.update(first=first, timeline=list(self.timeline), changes=list(self.changes),
                             overflow=self.overflow, settled=ready, duration_ms=round(1000 * (now - start)))
                return final

    def _wndproc(self, hwnd, msg, wparam, lparam):
        if msg == WM_PAINT:
            ps = PAINTSTRUCT()
            hdc = user32.BeginPaint(hwnd, ct.byref(ps))
            if hdc:
                rc = wt.RECT()
                user32.GetClientRect(hwnd, ct.byref(rc))
                old = gdi32.SelectObject(hdc, self.font)
                gdi32.SetBkMode(hdc, 1)  # TRANSPARENT
                gdi32.SetTextColor(hdc, 0x00101010)
                size = wt.SIZE()
                self.bounds = self.painted = None
                if gdi32.GetTextExtentPoint32W(hdc, self.label_text, len(self.label_text), ct.byref(size)):
                    x, y = (rc.right - size.cx) // 2, (rc.bottom - size.cy) // 2
                    box = wt.RECT(x, y, x + size.cx, y + size.cy)
                    if user32.DrawTextW(hdc, self.label_text, -1, ct.byref(box), 0x120):  # SINGLELINE | NOCLIP
                        self.bounds = (box.left, box.top, box.right, box.bottom)
                        self.painted = self.label_text
                if old:
                    gdi32.SelectObject(hdc, old)
            user32.EndPaint(hwnd, ct.byref(ps))
            return 0
        if msg in CONTEXT_MESSAGES:
            self.record_message(CONTEXT_MESSAGES[msg])
        if msg == WM_LBUTTONUP:
            self.record_message("button_up")
            self.ups.append([ct.c_short(lparam & 0xFFFF).value, ct.c_short((lparam >> 16) & 0xFFFF).value])
        if msg == WM_LBUTTONDOWN:
            self.record_message("button_down")
            x = ct.c_short(lparam & 0xFFFF).value
            y = ct.c_short((lparam >> 16) & 0xFFFF).value
            left, top, right, bottom = self.bounds or (0, 0, 0, 0)
            inside = left <= x < right and top <= y < bottom and self.painted == self.label_text
            self.clicks.append(dict(point=[x, y], text=self.painted, bounds=self.bounds, inside=inside,
                                    event=snapshot(hwnd)))
            if inside and self.label_text == "确定":
                self.set_text("完成")
            return 0
        if msg in (WM_KEYDOWN, WM_SYSKEYDOWN, WM_KEYUP, WM_SYSKEYUP):
            direction = "down" if msg in (WM_KEYDOWN, WM_SYSKEYDOWN) else "up"
            key = int(wparam) if wparam in (16, 17, 83) else "unexpected"
            self.key_events.append([direction, key])
            self.record_message("key", direction=direction, vk=key, repeat=lparam & 0xFFFF,
                                previously_down=bool(lparam & (1 << 30)))
        return super()._wndproc(hwnd, msg, wparam, lparam)


def window_owner(hwnd):
    pid = wt.DWORD()
    thread = user32.GetWindowThreadProcessId(hwnd, ct.byref(pid)) if hwnd else 0
    return (thread, pid.value) if thread else None


class GuardWindow(common.MiniWindow):
    """An inert second receiver owned by the fixture, never an external application."""

    def __init__(self, title):
        self.buttons = []
        super().__init__(title, 32, 180, 40, 40, bg_brush=gdi32.GetStockObject(0), popup=True)

    def _wndproc(self, hwnd, msg, wp, lp):
        if msg in (WM_LBUTTONDOWN, WM_LBUTTONUP, 0x204, 0x205, 0x207, 0x208):
            self.buttons.append([msg, time.monotonic_ns()])
        return super()._wndproc(hwnd, msg, wp, lp)


def stage_window_worker(channel, with_guard):
    common.set_per_monitor_v2()
    title = "ScreenTrigger Stage2 " + str(uuid4())[:8]
    guard = GuardWindow(title + " observer") if with_guard else None
    win = StageWindow(title, 120, 120, 520, 260)
    try:
        user32.SetForegroundWindow(win.hwnd)
        win.pump(60)
        channel.send((win.hwnd, title))
        while True:
            win.pump(10)
            win.record_context()
            if not channel.poll():
                continue
            cmd = channel.recv()
            if isinstance(cmd, tuple) and cmd[0] == "quit":
                # The worker still owns the foreground here. Transfer it before destroying the window.
                _, previous, owner = cmd
                before = user32.GetForegroundWindow()
                requested = None
                if before == win.hwnd and owner and window_owner(previous) == owner:
                    requested = bool(user32.SetForegroundWindow(previous))
                    deadline = time.monotonic() + 1
                    while user32.GetForegroundWindow() != previous and time.monotonic() < deadline:
                        win.pump(25)
                channel.send(dict(before=before, previous=previous, requested=requested,
                                  after=user32.GetForegroundWindow()))
                break
            if isinstance(cmd, tuple) and cmd[0] == "settle":
                channel.send(win.settle(*cmd[1:]))
                continue
            if isinstance(cmd, tuple) and cmd[0] == "guard":
                _, mode = cmd
                assert guard and guard.hwnd
                if mode == "lose_focus":
                    user32.SetForegroundWindow(guard.hwnd)
                elif mode == "restore":
                    if user32.GetForegroundWindow() == guard.hwnd:
                        user32.SetForegroundWindow(win.hwnd)
                    assert user32.SetWindowPos(guard.hwnd, -2, 32, 180, 0, 0, 0x11)
                elif mode in ("outside_start", "covered_start"):
                    info = snapshot(win.hwnd)
                    x, y = info["cursor"]
                    if mode == "outside_start":
                        x = info["client_origin"][0] - 56
                    # Topmost without activation. Only the start point changes.
                    assert user32.SetWindowPos(guard.hwnd, -1, x - 20, y - 20, 0, 0, 0x11)
                    assert user32.SetCursorPos(x, y)
                win.pump(80)
                info = snapshot(win.hwnd)
                channel.send(dict(hwnd=guard.hwnd, buttons=list(guard.buttons), stage=info,
                                  cursor_owner=user32.WindowFromPoint(wt.POINT(*info["cursor"]))))
                continue
            if cmd == "move_paused":
                rect = wt.RECT()
                assert user32.GetWindowRect(win.hwnd, ct.byref(rect))
                assert user32.SetWindowPos(win.hwnd, None, rect.left + 24, rect.top + 16, 0, 0, 0x15)
                win.set_text("确定")
                win.pump(120)
                channel.send(win.observation())
                continue
            if isinstance(cmd, tuple):
                if cmd[0] == "set":
                    win.reset_case()
                win.set_text(cmd[1])
                win.pump(50)
            elif cmd in ("initial_focus", "focus"):
                before = snapshot(win.hwnd)
                requested = bool(user32.SetForegroundWindow(win.hwnd))
                win.pump(60)
                ordinary = snapshot(win.hwnd)
                fallback = None
                # Reuse the input probe on the window owner thread only before binding.
                # No synthetic key or click to request foreground. Never retry an action.
                if (cmd == "initial_focus" and ordinary["foreground"] != win.hwnd
                        and not before["held"] and not ordinary["held"]):
                    fallback = make_foreground(win.hwnd)
                    win.pump(60)
                reply = win.observation()
                reply["activation"] = dict(before=before, requested=requested, ordinary=ordinary,
                                           fallback=fallback, after=reply["snapshot"], receiver=reply["receiver"])
                channel.send(reply)
                continue
            channel.send(win.observation())
    finally:
        if guard:
            guard.destroy()
        win.destroy()
        gdi32.DeleteObject(win.font)



def original_scripts(save):
    child_id = save("child", """
local click_res = click_text_v2(args.target, "exact")
if not click_res.found or not click_res.dispatch.dispatched then
  return {state = "missed", action_id = json_null}
end
wait(0.15)
local fin = find_text_v2("完成", "exact")
return {state = fin.found and "done" or "not_done", action_id = click_res.dispatch.action_id}
""", [{"name": "target", "type": "string", "required": True, "default": None}])

    parent_id = save("parent", f"""
local w = wait_until_text_disappear_v2("加载中", "exact", 10, 0.15)
if not w.condition_met then return {{ok = false, stage = "timeout"}} end
local ok_btn = find_text_v2("确定", "exact")
if ok_btn.found == true then
  local res = call_script("{child_id}", {{target = "确定"}})
  local sw = res.state
  if sw == "done" then
    hotkey("ctrl", "shift", "s")
    return {{ok = true, stage = sw, action_id = res.action_id}}
  elseif sw == "missed" then
    return {{ok = false, stage = "missed"}}
  end
end
return {{ok = false, stage = "no_confirm"}}
""")

    return parent_id, child_id


TERMINAL = ("failed", "cancelled", "completed")
SCENARIOS = ("main_chain", "miss", "timeout", "cancel", "child_error", "legacy_recording_roundtrip")
GUARDS = ("outside_start", "covered_start", "lost_focus")
EXTRA = (*GUARDS, "move_paused")


def phases(logs, name):
    return [e["details"] for e in logs if e["event"] == "stage2_trace" and e["message"] == name]


def point_evidence(attempt, snapshot_record):
    """Compare observed physical coordinates only. Never adjust a dispatched point."""
    snap = snapshot_record.get("window_snapshot")
    rect = snap.get("client_rect") if isinstance(snap, dict) else None
    result = dict(action_id=attempt["action_id"], monotonic_ns=snapshot_record.get("monotonic_ns"),
                  client_rect=rect, cursor=snapshot_record.get("cursor_pos"), target=attempt.get("target_point"))
    for field in ("cursor", "target"):
        p = result[field]
        inside = None
        if isinstance(p, dict) and rect:
            inside = all(rect[a] <= p[a] < rect[a] + rect[size] for a, size in (("x", "width"), ("y", "height")))
        result[field + "_inside"] = inside
    return result


def verify(name, row):
    state, logs, window = row["terminal"], row["logs"], row["window"]
    calls = [e["call_stack"] for e in phases(logs, "call")]
    frames = [e["frame_id"] for e in phases(logs, "capture")]
    releases = phases(logs, "release")
    attempts = phases(logs, "attempt")
    polls = phases(logs, "poll")
    actions = [e["details"] for e in logs if e["event"] == "input_action"]
    ids = [a["action_id"] for a in actions]
    row["observed"] = dict(samples=len(frames), releases=len(releases), polls=len(polls), calls=calls,
                           attempts=len(attempts), action_ids=ids, clicks=len(window["clicks"]),
                           button_ups=len(window["ups"]), key_edges=len(window["keys"]))
    row["bounds_checks"] = []
    for attempt in attempts:
        if attempt["kind"] != "click":
            continue
        check = dict(before=point_evidence(attempt, attempt))
        for event in logs:
            if event["event"] == "input_bounds_diagnostic" and event["details"]["action_id"] == attempt["action_id"]:
                check["rejection"] = point_evidence(attempt, event["details"])
                check["rejected_at"] = event["timestamp"]
        row["bounds_checks"].append(check)
    row["step"] = "terminal status"
    assert state["status"] == row["expected"]["status"], state
    row["step"] = "trace and lease"
    assert len(phases(logs, "lease_released")) == 1
    assert all(e["execution_id"] == row["execution_id"] for e in logs)
    assert frames == [e["frame_id"] for e in releases] and not any(e["retained"] for e in releases)
    assert len(set(frames)) == len(frames)
    assert calls == row["expected"]["calls"], calls
    assert ids == [a["action_id"] for a in attempts] and len(ids) == len(set(ids))
    assert [a["kind"] for a in actions] == row["expected"]["actions"]
    if name in ("outside_start", "covered_start"):
        code = "REGION_LIMIT_VIOLATION" if name == "outside_start" else "WINDOW_UNAVAILABLE"
        assert len(actions) == len(frames) == 1 and attempts[0]["frame_id"] == frames[0]
        assert actions[0].get("error_code") == code and not actions[0].get("dispatched"), actions
        before = row["bounds_checks"][0]["before"]
        assert before["target_inside"] is True and before["cursor_inside"] is (name == "covered_start")
        assert [before["cursor"][k] for k in ("x", "y")] == row["guard"]["stage"]["cursor"]
        if name == "outside_start":
            assert state["error"]["code"] == code
            assert row["bounds_checks"][0]["rejection"]["cursor_inside"] is False
    else:
        assert all(a.get("dispatched") is True for a in actions)
    if name in GUARDS:
        assert row["guard"]["hwnd"] == row["guard_after"]["hwnd"]
        assert not row["guard_after"]["buttons"] and not row["guard_restored"]["buttons"]
        if name != "outside_start":
            assert row["paused"]["status"] == "paused"
            assert any(e["event"] == "script_state_changed" and e["message"] == "paused"
                       and e["details"]["reason"] == "window_unavailable" for e in logs)
        if name == "lost_focus":
            assert polls and not any(p["met"] for p in polls)
            assert row["guard_after"]["stage"]["foreground"] == row["guard"]["hwnd"]
        else:
            assert row["guard_after"]["cursor_owner"] == row["guard"]["hwnd"]
    row["step"] = "window click"
    assert window["snapshot"]["foreground"] == window["snapshot"]["hwnd"]
    assert len(window["clicks"]) == len(window["ups"]) == row["expected"]["clicks"]
    assert [p["attempt"] for p in polls] == list(range(1, len(polls) + 1))
    result = state.get("result")
    if name in ("main_chain", "child_click", "legacy_recording_roundtrip"):
        click, = window["clicks"]
        assert click["inside"] and click["text"] == "确定" and window["text"] == "完成"
        assert [click["point"]] == window["ups"]
        at = click["event"]
        assert at["foreground"] == at["hwnd"]
        assert attempts[0]["monotonic_ns"] <= at["monotonic_ns"]
        if name in ("main_chain", "child_click"):
            assert result["action_id"] == ids[0]
            if name == "main_chain":
                assert result["ok"] is True and result["stage"] == "done"
                assert len(polls) >= 2 and polls[-1]["met"] and not any(p["met"] for p in polls[:-1])
                assert len(frames) == len(polls) + 3
                assert attempts[0]["call_stack"] == calls[1] and attempts[1]["call_stack"] == calls[0]
            else:
                assert result["state"] == "done" and not polls and len(frames) == 2
                assert attempts[0]["call_stack"] == calls[0]
            assert attempts[0]["frame_id"] == frames[-2]
            assert attempts[0]["attempt"] == 1
            trace = attempts[0]
            frame = phases(logs, "capture")[-2]
            rect = trace["window_snapshot"]["client_rect"]
            received = [x + delta for x, delta in zip(at["client_origin"], click["point"])]
            target = [trace["target_point"][a] for a in ("x", "y")]
            row["click_check"] = dict(action_id=ids[0], frame_id=frame["frame_id"], target=target,
                                      screen_received=received, client_received=click["point"], inside=click["inside"])
            assert trace["space"] == frame["space"] == "screen_physical"
            assert frame["geometry_revision"] == trace["geometry_revision"] == trace["window_snapshot"]["geometry_revision"]
            assert list(at["client_origin"]) == [rect["x"], rect["y"]] == [frame["origin"][k] for k in ("x", "y")]
            assert at["size"] == [rect["width"], rect["height"]]
            assert row["bounds_checks"][0]["before"]["target_inside"] is True
            assert target == [trace["hit_center"][k] + trace["user_offset"][k] for k in ("x", "y")]
            assert trace["sampled_policy_offset"] == [0, 0] and target == received, row["click_check"]
            row["click_check"]["status"] = "PASS"
            if name == "main_chain" and row["source_kind"] == "assembly":
                assert result["attempts"] == len(polls)
        else:
            assert not frames
            assert click["point"] == [(n * (size - 1) + (ref - 1) // 2) // (ref - 1)
                                      for n, size, ref in zip((260, 130), at["size"], (520, 260))]
    elif name == "miss":
        assert len(frames) == 1 and result["misses"] == 1
        assert result["hit"]["found"] is False and result["hit"]["dispatch"]["dispatched"] is False
    elif name == "timeout":
        assert result["timeouts"] == 1 and result["wait"]["status"] == "timeout"
        assert result["wait"]["condition_met"] is False and not any(p["met"] for p in polls)
        assert len(frames) == result["wait"]["attempts"] == len(polls) > 0
    elif name == "cancel":
        assert polls and not any(p["met"] for p in polls)
        assert len(frames) in (len(polls), len(polls) + 1)
        assert polls[0]["monotonic_ns"] < row["stop_ns"]
    elif name == "move_paused":
        row["step"] = "paused window geometry and resumed OCR frame"
        first, last = (phases(logs, "capture")[i] for i in (0, -1))
        assert row["paused"]["status"] == "paused" and row["moved"]["text"] == "确定"
        assert result["condition_met"] and result["attempts"] == len(polls) >= 2
        assert polls[-1]["met"] and not any(p["met"] for p in polls[:-1])
        assert first["geometry_revision"] != last["geometry_revision"] and first["origin"] != last["origin"]
        for phase, captured, observed in (("before", first, row["before"]), ("moved", last, row["moved"]["snapshot"])):
            origin = captured["origin"]["x"], captured["origin"]["y"]
            assert origin == tuple(observed["client_origin"]), (phase, origin, observed["client_origin"])
        assert last["frame_id"] == polls[-1]["frame_id"] and last["monotonic_ns"] >= row["resume_ns"]
        assert result["frame_id"] == last["frame_id"] and result["geometry_revision"] == last["geometry_revision"]
        assert len(frames) in (len(polls), len(polls) + 1)
    elif name == "child_error":
        err = state["error"]
        assert not frames and err["code"] == "SCRIPT_RUNTIME_ERROR" and "child_stage2_fault" in err["message"]
        assert err["details"]["script_id"] == calls[1][1] and err["details"]["line"] == 2
        assert err["details"]["call_stack"] == calls[1]

    row["step"] = "window key edges"
    evidence = row["key_check"] = dict(expected=row["expected"]["keys"], first=window["first"]["keys"],
                                       received=window["keys"], settled=window["settled"],
                                       duration_ms=window["duration_ms"], status="FAIL")
    if name == "main_chain":
        evidence["action_id"] = ids[1]
        evidence["queued"] = [[e["direction"], e["vk"]] for e in window["queue"]]
        evidence["missing"] = [edge for edge in KEY_EDGES if edge not in window["keys"]]
        evidence["missing_from_queue"] = [edge for edge in KEY_EDGES if edge not in evidence["queued"]]
        evidence["tagged_count"] = sum(e["host_tag"] for e in window["queue"])
        evidence["same_sequence"] = evidence["queued"] == window["keys"]
    assert [[e["direction"], e["vk"]] for e in window["queue"]] == row["expected"]["keys"], evidence
    assert window["keys"] == row["expected"]["keys"], evidence
    assert window["settled"] and not window["overflow"], evidence
    assert not window["snapshot"]["held"] and not window["receiver"]["queued_held"], evidence
    if name == "main_chain":
        events = [e for e in window["timeline"] if e["event"] == "key"]
        assert [[e["direction"], e["vk"]] for e in events] == KEY_EDGES
        assert all(q["message_time_ms"] == e["message_time_ms"]
                   and attempts[1]["monotonic_ns"] <= q["monotonic_ns"] <= e["monotonic_ns"]
                   for q, e in zip(window["queue"], events, strict=True)), evidence
        assert all(e["foreground"] and e["focus"] == window["snapshot"]["hwnd"] and e["repeat"] == 1
                   and e["monotonic_ns"] >= attempts[1]["monotonic_ns"] for e in events), events
    evidence["status"] = "PASS"


def attach_output_picker(host, target):
    # Same desktop ABI as text_export.py, restricted to this batch's single TXT.
    def pick(addr, length, output, capacity):
        request = json.loads(ct.string_at(addr, length))
        if request.get("op") != "pick_text_output" or request.get("mode") != "append":
            return -1
        encoded = json.dumps({"data": str(target.resolve())}).encode()
        if len(encoded) > capacity:
            return -1
        ct.memmove(output, encoded, len(encoded))
        return len(encoded)

    callback = Window(pick)
    if host.dll.st_host_attach_window(host.ptr, callback) != 0:
        raise RuntimeError("cannot attach isolated TXT picker")
    host.window = callback


def main():
    if not __debug__:
        raise RuntimeError("Assertions required")
    parser = argparse.ArgumentParser()
    parser.add_argument("library", type=Path)
    parser.add_argument("output", type=Path)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--diagnostic", action="store_true")
    mode.add_argument("--seed", type=Path, help="Isolated catalog saved and reopened by WinUI")
    parser.add_argument("--blocked-diagnostic-sha256", help="Same-batch pre-host conflict, never send the chord")
    args = parser.parse_args()
    if args.diagnostic and args.blocked_diagnostic_sha256:
        parser.error("Only an assembly run can inherit a pre-host conflict")
    folder = args.output
    folder.mkdir(parents=True, exist_ok=False)
    path = folder / "stage2_window_report.json"
    names = SCENARIOS[:1] if args.diagnostic else (*SCENARIOS, *EXTRA)
    cases = {key: dict(status="NOT_RUN", reason="等待前序场景") for key in names}
    report = dict(status="PARTIAL", scenarios=cases, cleanup={}, diagnostic=args.diagnostic)

    def persist():
        tmp = path.with_suffix(".tmp")
        tmp.write_text(json.dumps(report, ensure_ascii=False, indent=2), "utf-8")
        tmp.replace(path)

    persist()
    awareness = common.set_per_monitor_v2()
    report["environment"] = common.base_environment(awareness)
    ch, child = mp.Pipe()
    proc = mp.Process(target=stage_window_worker, args=(child, not args.diagnostic), daemon=True)
    previous = user32.GetForegroundWindow()
    previous_owner = window_owner(previous)
    cursor = wt.POINT()
    assert user32.GetCursorPos(ct.byref(cursor))
    os.environ["ST_STAGE2_TRACE"] = "isolated-window"
    host = None
    active = None
    started = False
    try:
        if args.blocked_diagnostic_sha256:
            # Never probe again or promote a blocked diagnostic into a second main-chain attempt.
            prior = folder.parents[1] / "stage2-diagnostic/stage2-window" / path.name
            raw = prior.read_bytes()
            assert hashlib.sha256(raw).hexdigest() == args.blocked_diagnostic_sha256, "diagnostic changed"
            source = json.loads(raw)
            probe = source["shortcut_before_host"]
            assert source["diagnostic"] is True and source["status"] == "BLOCKED"
            assert source["cleanup"] == {"not_started": True} and source["scenarios"]["main_chain"]["step"] == "before host"
            assert probe["status"] == "occupied" and probe["winerror"] == 1409
            report["blocked_diagnostic_sha256"] = args.blocked_diagnostic_sha256
        else:
            probe = shortcut_availability()
        report["shortcut_before_host"] = probe
        reason = unavailable_reason(probe)
        if reason:
            cases["main_chain"].update(status="BLOCKED", step="before host", reason=reason)
            if not args.diagnostic and probe["status"] == "occupied" and probe["winerror"] == 1409:
                names = (*names[:1], "child_click", *names[1:])
                cases["child_click"] = dict(status="NOT_RUN", reason="等待独立子脚本诊断")
        persist()
        if reason and args.diagnostic:
            # No window, cursor move, OCR, host or input lease needed in this case.
            report["cleanup"].update(not_started=True)
            print(path, "BLOCKED", reason)
            return 2
        proc.start()
        started = True
        assert ch.poll(8), "window startup"
        hwnd, title = ch.recv()

        def wcmd(cmd):
            ch.send(cmd)
            assert ch.poll(5), "stage worker"
            return ch.recv()

        def focus_stage(*, initial=False):
            obs = wcmd("initial_focus" if initial else "focus")
            report.setdefault("activation", []).append(obs["activation"])
            persist()
            wait(lambda: user32.GetForegroundWindow() == hwnd, "window foreground")
            live = wcmd("observe")
            assert live["receiver"]["focus"] == hwnd and not live["receiver"]["queued_held"], live["receiver"]
            info = snapshot(hwnd)
            assert info["foreground"] == hwnd and not info["held"], info
            x, y = (v + size // 4 for v, size in zip(info["client_origin"], info["size"]))
            assert user32.SetCursorPos(x, y)
            assert user32.WindowFromPoint(wt.POINT(x, y)) == hwnd
            return snapshot(hwnd)

        ui_folder = folder.parent / "window"
        if not args.diagnostic:
            ui = json.loads((ui_folder / "ui_remediation_receipt.json").read_text("utf-8-sig"))
            assert ui["scenario"] == "stage2-sources" and ui["status"] == "COMPLETED"
            assert ui["app_exit_code"] == 0 and not ui["unobserved"]
        host = Host(args.library, folder if args.diagnostic else args.seed)
        output = folder / "readonly.txt"
        if not args.diagnostic:
            attach_output_picker(host, output)
        host.session = host.call("start")["session_id"]
        focus_stage(initial=True)
        win = next(w for w in host.request("list_windows")["windows"] if w["title"] == title)
        bound = host.request("bind_window", window_id=win["window_id"])["binding"]["binding_id"]
        report.update(binding_id=bound, hwnd=hwnd)

        def terminal(eid, seconds=25):
            def read():
                state = host.state(eid)
                return state if state["status"] in TERMINAL else None
            return wait(read, "terminal", seconds)

        def logs(eid):
            page = host.request("get_execution_logs", execution_id=eid, limit=500)
            assert page["total"] == len(page["items"]), "incomplete log"
            return page["items"]

        def save(label, source, params=None):
            meta = host.request("save_script", name=str(uuid4()), parameters=params or [], source=source)["script"]
            saved = host.request("load_script", script_id=meta["id"])
            row["sources"][label] = meta
            (folder / (name + "-" + label + ".lua")).write_bytes(saved["source"].encode())
            assert source == saved["source"]
            assert hashlib.sha256(source.encode()).hexdigest() == meta["source_sha256"] == saved["script"]["source_sha256"]
            return meta["id"]

        def load_ui(part):
            proof = ui["checks"][part]
            assert proof["reopened"] is True
            saved = host.request("load_script", script_id=proof["script_id"])
            meta, source = saved["script"], saved["source"].encode()
            row["sources"][part] = meta
            (folder / f"{name}-{part}.lua").write_bytes(source)
            assert meta["id"] == proof["script_id"]
            assert meta["revision"] == proof["revision"] == (2 if part == "legacy" else 1)
            assert hashlib.sha256(source).hexdigest() == meta["source_sha256"] == proof["sha256"]
            assert source == (ui_folder / f"{part}-saved.lua").read_bytes() == (ui_folder / f"{part}.lua").read_bytes()
            if part == "parent":
                child_id = row["sources"]["child"]["id"]
                assert child_id != meta["id"] and f'call_script("{child_id}",' in saved["source"]
            if part == "legacy":
                original = json.loads((args.seed / "seed_summary.json").read_bytes())["recording"]
                row["sources"]["recording"] = original
                assert original["id"] == meta["id"] and original["revision"] == 1
                assert original["source_sha256"] == hashlib.sha256((ui_folder / "recording.lua").read_bytes()).hexdigest()
            return meta["id"]

        if os.environ.get("ST_OCR_MODELS_DIR"):
            cfg = host.request("get_config")["config"]
            host.request("update_config", expected_revision=cfg["revision"],
                         patch={"recognition": {"ocr_model_id": "PP-OCRv6_medium_rec"}})
        # Warm-up is read-only and independent of the isolated input scenarios.
        warm = host.save('return find_text_v2("加载中", "exact")')
        active = host.request("execute_script", script_id=warm, binding_id=bound)["execution_id"]
        report["warmup"] = terminal(active, 40)
        active = None
        if report["warmup"]["status"] != "completed":
            report["warmup_error"] = report["warmup"].get("error")

        unsafe = None
        for name in names:
            row = cases[name]
            if row["status"] == "BLOCKED":
                continue
            if unsafe and name in ("child_click", "miss", "legacy_recording_roundtrip", *EXTRA):
                row.update(status="BLOCKED", reason=unsafe)
                persist()
                continue
            row.clear()
            row.update(status="RUNNING", sources={}, step="prepare")
            persist()
            try:
                nested = None
                label = "加载中"
                expected = row["expected"] = dict(status="completed", clicks=0, keys=[], actions=[], samples=0)
                if name == "main_chain":
                    row["source_kind"] = "handwritten" if args.diagnostic else "assembly"
                    if args.diagnostic:
                        sid, nested = original_scripts(save)
                    else:
                        nested = load_ui("child")
                        sid = load_ui("parent")
                    expected.update(samples="polls + 3", clicks=1, actions=["click", "hotkey"],
                                    keys=KEY_EDGES)
                elif name == "child_click":
                    assert cases["main_chain"]["status"] == "BLOCKED" and "execution_id" not in cases["main_chain"]
                    row["source_kind"] = "assembly"
                    label = "确定"
                    sid = load_ui("child")
                    expected.update(samples=2, clicks=1, actions=["click"])
                elif name == "miss":
                    label = "其他画面"
                    expected.update(samples=1)
                    sid = save(name, 'local hit=click_text_v2("确定","exact")\nlocal n=0\n'
                                     'if not hit.found then n=n+1 end\nreturn {hit=hit,misses=n}')
                elif name == "timeout":
                    expected.update(samples="wait.attempts")
                    sid = save(name, 'local w=wait_until_text_disappear_v2("加载中","exact",0.4,0.1)\n'
                                     'local n=0\nif not w.condition_met then n=n+1 end\nreturn {wait=w,timeouts=n}')
                elif name == "cancel":
                    expected.update(status="cancelled", samples="polls (+0 or 1 in flight)")
                    sid = save(name, 'return wait_for_text_v2("绝对不存在","exact",0,0.1)')
                elif name == "child_error":
                    expected.update(status="failed")
                    nested = save("error", '\nerror("child_stage2_fault")')
                    sid = save(name, f'local r=call_script("{nested}", {{}})\nerror("parent unexpectedly resumed")')
                elif name in ("covered_start", "outside_start"):
                    label = "确定"
                    expected.update(status="failed" if name == "outside_start" else "cancelled",
                                    samples=1, actions=["click"])
                    sid = save(name, 'return click_text_v2("确定","exact")')
                elif name in ("lost_focus", "move_paused"):
                    expected.update(status="cancelled" if name == "lost_focus" else "completed",
                                    samples="polls (+0 or 1 in flight)")
                    # A focus failure can never target another application. The
                    # sentinel becomes reachable only if the text is changed.
                    source = 'local w=wait_for_text_v2("确定","exact",0,0.2)\n'
                    sid = save(name, source + ('if w.condition_met then return click_text_v2("确定") end'
                                               if name == "lost_focus" else 'return w'))
                else:
                    label = "确定"
                    expected.update(clicks=1, actions=["click_anchor"])
                    sid = load_ui("legacy")
                expected["calls"] = [[sid], [sid, nested]] if nested else [[sid]]
                row["step"] = "focus"
                row["before"] = focus_stage()
                row["initial"] = wcmd(("set", label))
                assert not row["initial"]["keys"] and not row["initial"]["clicks"] and not row["initial"]["ups"]
                assert row["initial"]["text"] == label and row["initial"]["bounds"]
                assert user32.GetForegroundWindow() == hwnd and not snapshot(hwnd)["held"]
                if name == "main_chain":
                    row["step"] = "shortcut preflight"
                    probe = row["shortcut_before_execution"] = shortcut_availability()
                    if reason := unavailable_reason(probe):
                        row.update(status="BLOCKED", reason=reason)
                        continue
                    assert user32.GetForegroundWindow() == hwnd and not snapshot(hwnd)["held"]
                options = {}
                if name in ("covered_start", "outside_start"):
                    row["step"] = "guard start"
                    guard = row["guard"] = wcmd(("guard", name))
                    assert guard["cursor_owner"] == guard["hwnd"] != hwnd and not guard["buttons"]
                    assert guard["stage"]["foreground"] == hwnd and not guard["stage"]["held"]
                    persist()
                if name == "timeout":
                    row["step"] = "authorize isolated TXT"
                    sentinel = "保留原文\r\nno OCR export\n".encode("utf-8")
                    with output.open("xb") as stream:
                        stream.write(sentinel)
                    row["txt"] = dict(mode="append", before_sha256=hashlib.sha256(output.read_bytes()).hexdigest())
                    picked = host.call("pick_text_output", session_id=host.session, mode="append")
                    assert picked["name"] == output.name and picked["output_token"], "missing isolated TXT grant"
                    options["output_token"] = picked["output_token"]
                    row["txt"]["authorized"] = True
                    persist()
                    assert user32.GetForegroundWindow() == hwnd and not snapshot(hwnd)["held"]
                row["step"] = "start"
                active = host.request("execute_script", script_id=sid, binding_id=bound, **options)["execution_id"]
                row["execution_id"] = active
                persist()
                if name in ("main_chain", "cancel", "lost_focus", "move_paused"):
                    row["step"] = "first poll"

                    def progress():
                        return phases(logs(active), "poll") or host.state(active)["status"] in TERMINAL

                    seen = wait(progress, "first completed poll", 20)
                    if isinstance(seen, list) and not seen[0]["met"]:
                        if name == "main_chain":
                            row["confirm"] = wcmd(("show", "确定"))
                            assert row["confirm"]["text"] == "确定"
                        elif name == "move_paused":
                            host.request("pause_script", execution_id=active)
                            row["paused"] = host.until(active, "paused")
                            row["moved"] = wcmd("move_paused")
                            assert row["moved"]["snapshot"]["foreground"] == hwnd
                            row["resume_ns"] = time.monotonic_ns()
                            host.request("resume_script", execution_id=active)
                        elif name == "lost_focus":
                            guard = row["guard"] = wcmd(("guard", "lose_focus"))
                            assert guard["stage"]["foreground"] == guard["hwnd"] != hwnd
                        else:
                            row["stop_ns"] = time.monotonic_ns()
                            host.request("stop_script", execution_id=active)
                if name in ("covered_start", "lost_focus"):
                    row["step"] = "confirm automatic pause before stop"
                    row["paused"] = host.until(active, "paused")
                    row["stop_ns"] = time.monotonic_ns()
                    host.request("stop_script", execution_id=active)
                row["step"] = "terminal"
                row["terminal"] = terminal(active)
                row["terminal_seen_ns"] = time.monotonic_ns()
                active = None
                row["step"] = "verify"
                row["logs"] = logs(row["execution_id"])
                if name in GUARDS:
                    row["guard_after"] = wcmd(("guard", "observe"))
                    row["guard_restored"] = wcmd(("guard", "restore"))
                row["window"] = wcmd(("settle", expected["clicks"], len(expected["keys"])))
                if name == "timeout":
                    after = output.read_bytes()
                    exports = sum(e.get("name") == "text_exported" and
                                  e["payload"]["execution_id"] == row["execution_id"] for e in host.events)
                    row["txt"].update(execution_id=row["execution_id"], after_sha256=hashlib.sha256(after).hexdigest(),
                                      exports=exports, unchanged=after == sentinel)
                    assert after == sentinel and exports == 0, "read-only OCR wait modified authorized TXT"
                persist()
                if name == "main_chain" and (row["window"]["keys"] != KEY_EDGES or
                        [[e["direction"], e["vk"]] for e in row["window"]["queue"]] != KEY_EDGES):
                    row["shortcut_after_execution"] = shortcut_availability()
                verify(name, row)
                row.update(status="PASS", step="complete")
                if name == "legacy_recording_roundtrip":
                    if cases["main_chain"]["status"] == "BLOCKED":
                        report["held_key_cancel"] = dict(status="BLOCKED", reason="原组合不可用，未启动持键停止")
                        continue
                    # Separate bound lease. Cancel after both downs are physically observed.
                    # Never synthesize releases in the probe or repeat an uncertain action.
                    row = held = report["held_key_cancel"] = dict(status="RUNNING", step="held-key cancellation", sources={})
                    hold = save("held", 'key_down("ctrl"); key_down("shift"); wait(10); error("stop missed")')
                    focus_stage()
                    wcmd(("set", "停止"))
                    active = host.request("execute_script", script_id=hold, binding_id=bound)["execution_id"]
                    held["execution_id"] = active
                    persist()

                    def both_down():
                        obs = wcmd("observe")
                        assert obs["snapshot"]["foreground"] == hwnd
                        return obs if obs["snapshot"]["held"] == [16, 17] and obs["keys"] == KEY_EDGES[:2] else None

                    held["before_stop"] = wait(both_down, "both modifiers held", 4)
                    held["stop_ns"] = time.monotonic_ns()
                    host.request("stop_script", execution_id=active)
                    held["terminal"] = terminal(active, 5)
                    active = None
                    held["logs"] = logs(held["execution_id"])
                    held["after"] = wcmd(("settle", 0, 4))
                    assert held["terminal"]["status"] == "cancelled"
                    assert len(phases(held["logs"], "lease_released")) == 1
                    assert [a["kind"] for a in phases(held["logs"], "attempt")] == ["key", "key"]
                    edges = held["after"]["keys"]
                    assert edges[:2] == KEY_EDGES[:2] and sorted(edges[2:]) == [["up", 16], ["up", 17]], edges
                    assert [[e["direction"], e["vk"]] for e in held["after"]["queue"]] == edges
                    assert held["after"]["settled"] and not held["after"]["overflow"]
                    assert held["after"]["snapshot"]["foreground"] == held["after"]["receiver"]["focus"] == hwnd
                    assert not held["after"]["snapshot"]["held"] and not held["after"]["receiver"]["queued_held"]
                    assert not held["after"]["clicks"] and not held["after"]["ups"]
                    held.update(status="PASS", step="complete")
            except BaseException as exc:
                row.update(status="FAIL", error=repr(exc), traceback=traceback.format_exc())
                if (active or name in GUARDS or row["step"] in ("start", "focus", "held-key cancellation")
                        or name in ("main_chain", "child_click", "miss") and "execution_id" in row
                        or phases(row.get("logs", []), "attempt")
                        or row.get("window", {}).get("snapshot", {}).get("held")):
                    unsafe = f"{name} 未确认输入安全，禁止再次派发"
                if active:
                    try:
                        if host.state(active)["status"] not in TERMINAL:
                            host.request("stop_script", execution_id=active)
                        row["terminal"] = terminal(active, 8)
                        active = None
                    except Exception as stop_error:
                        row["stop_error"] = repr(stop_error)
                if name in GUARDS and "guard_restored" not in row and active is None:
                    try:
                        row["guard_restored"] = wcmd(("guard", "restore"))
                    except Exception as restore_error:
                        row["guard_error"] = repr(restore_error)
                if "execution_id" in row and "logs" not in row:
                    try:
                        row["logs"] = logs(row["execution_id"])
                    except Exception as read_error:
                        row["logs_error"] = repr(read_error)
                if "window" not in row:
                    try:
                        row["window"] = wcmd(("settle", 0, 0))
                    except Exception as read_error:
                        row["window_error"] = repr(read_error)
                if active or not isinstance(exc, Exception):
                    raise
            finally:
                persist()
    except BaseException as exc:
        report.update(error=repr(exc), traceback=traceback.format_exc())
        for row in cases.values():
            if row["status"] == "NOT_RUN":
                row.update(status="BLOCKED", reason="环境或执行未清理，无法安全继续")
        if not isinstance(exc, Exception):
            raise
    finally:
        if not args.diagnostic:
            report.setdefault("held_key_cancel", dict(status="BLOCKED", reason="前序输入或环境未确认安全"))
        cleanup = report["cleanup"]
        if host is not None:
            try:
                host.close()
                cleanup["host_closed"] = True
            except Exception as exc:
                cleanup["error"] = repr(exc)
        if started:
            if proc.is_alive():
                try:
                    ch.send(("quit", previous, previous_owner))
                    if ch.poll(2):
                        cleanup["handoff"] = ch.recv()
                    proc.join(3)
                except (OSError, EOFError) as exc:
                    cleanup["handoff_error"] = repr(exc)
                if proc.is_alive():
                    proc.terminate()
                    proc.join(3)
            cleanup["worker_exit"] = proc.exitcode
        ch.close()
        child.close()
        if started:
            point = wt.POINT()
            cleanup["cursor_expected"] = [cursor.x, cursor.y]
            requested = bool(user32.SetCursorPos(cursor.x, cursor.y))
            cleanup["cursor_after"] = [point.x, point.y] if user32.GetCursorPos(ct.byref(point)) else None
            cleanup["cursor"] = requested and cleanup["cursor_after"] == cleanup["cursor_expected"]
            cleanup["held"] = [v for v in (1, 2, 4, 16, 17, 18, 83, 91, 92) if user32.GetAsyncKeyState(v) & 0x8000]
        if started and previous_owner and window_owner(previous) == previous_owner:
            deadline = time.monotonic() + 1
            while user32.GetForegroundWindow() != previous and time.monotonic() < deadline:
                time.sleep(.025)
            cleanup["foreground_after_exit"] = user32.GetForegroundWindow()
            cleanup["foreground"] = (cleanup["foreground_after_exit"] == previous
                                     and window_owner(previous) == previous_owner)
        elif started:
            cleanup.update(foreground=False, reason="previous window unavailable")
        report["status"] = ("FAIL" if "error" in cleanup or cleanup.get("worker_exit", 0) != 0
                            or started and (not cleanup["cursor"] or not cleanup["foreground"] or cleanup["held"])
                            or report.get("held_key_cancel", {}).get("status") == "FAIL"
                            or any(r["status"] == "FAIL" for r in cases.values())
                            else "BLOCKED" if "error" in report or cases["main_chain"]["status"] == "BLOCKED" else
                            "PASS" if all(r["status"] == "PASS" for r in cases.values()) else "PARTIAL")
        persist()
    print(path, report["status"])
    return 0 if report["status"] == "PASS" else 1


if __name__ == "__main__":
    raise SystemExit(main())
