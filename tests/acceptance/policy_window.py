"""Observe saved Lua and script-level defaults on a dedicated Win32 input receiver."""
import argparse
import ctypes
from ctypes import wintypes
from hashlib import sha256
import json
import multiprocessing
import os
import re
from pathlib import Path
from typing import Any
import sys
import time
from uuid import uuid4

ROOT = Path.cwd()
sys.path.insert(0, str(ROOT))
sys.path.insert(0, str(ROOT / "tools/probes/windows"))
import common
from backend.image.png_decode import decode_png_to_rgb
from verify_p1_runtime import Host, Window, expect, user, wait


KEY_MESSAGES = (0x100, 0x101, 0x104, 0x105)
IME_MESSAGES = (0x10D, 0x10E, 0x10F, 0x290, 0x291)
TEST_KEYS = (0x77, 0x41, 9, 13)
user.GetMessageExtraInfo.restype = ctypes.c_ssize_t
user.GetFocus.restype = user.GetKeyboardLayout.restype = ctypes.c_void_p


class Receiver(common.MiniWindow):
    def __init__(self, name, trace_mouse=False):
        self.events = []
        self.mouse_trace = [] if trace_mouse else None
        self.trace = []
        super().__init__(name, 100, 140, 420, 260, popup=True)

    def record(self, hwnd, stage, message, wp, lp, tick):
        if len(self.trace) < 128 and (message in KEY_MESSAGES or message in IME_MESSAGES):
            self.trace.append(dict(stage=stage, message=message, tick_ms=tick, focused=user.GetFocus() == hwnd,
                                   vk=wp if message in KEY_MESSAGES and wp in (*TEST_KEYS, 0xE5) else None,
                                   previously_down=bool(lp & (1 << 30)),
                                   host_tag=user.GetMessageExtraInfo() == 0x5354494E))

    def pump(self, ms=100):
        # Observe the queue before translation as well as the actual receiver callback.
        msg = common.MSG()
        end = time.perf_counter() + ms / 1000
        while time.perf_counter() < end:
            while user.PeekMessageW(ctypes.byref(msg), None, 0, 0, 1):
                if msg.hwnd == self.hwnd:
                    self.record(msg.hwnd, "queue", msg.message, msg.wParam, msg.lParam, msg.time)
                user.TranslateMessage(ctypes.byref(msg))
                user.DispatchMessageW(ctypes.byref(msg))
            time.sleep(.005)

    def _wndproc(self, hwnd, msg, wparam, lparam):
        message, wp, lp = msg, wparam, lparam
        self.record(hwnd, "window", message, wp, lp, user.GetMessageTime() & 0xFFFFFFFF)
        if message in (0x200, 0x201, 0x202):
            if self.mouse_trace is not None:
                self.mouse_trace.append(dict(index=len(self.events), tick_ms=user.GetMessageTime() & 0xFFFFFFFF,
                                             host_tag=user.GetMessageExtraInfo() == 0x5354494E))
            point = wintypes.POINT(ctypes.c_short(lp & 65535).value, ctypes.c_short(lp >> 16).value)
            user.ClientToScreen(hwnd, ctypes.byref(point))
            self.events.append([time.monotonic(), message, point.x, point.y])
        if message in KEY_MESSAGES:
            self.events.append([time.monotonic(), message, wp if wp in TEST_KEYS else None])
        return super()._wndproc(hwnd, message, wp, lp)


def paint(hwnd):
    # The isolated popup uses physical client coordinates (origin 100,140).
    api, gdi = ctypes.WinDLL("user32"), ctypes.WinDLL("gdi32")
    api.GetDC.restype = gdi.CreateSolidBrush.restype = ctypes.c_void_p
    dc = ctypes.c_void_p(api.GetDC(ctypes.c_void_p(hwnd)))
    def fill(x,y,w,h,color):
        rect = wintypes.RECT(x,y,x+w,y+h)
        brush = ctypes.c_void_p(gdi.CreateSolidBrush(color))
        try:
            assert api.FillRect(dc, ctypes.byref(rect), brush)
        finally:
            gdi.DeleteObject(brush)
    try:
        fill(0,0,420,260,0)
        fill(90,90,20,20,0x281ee6)
        fill(290,90,20,20,0xf05a28)
        for n in range(101):
            fill(10 + n%35*11, 170 + n//35*11, 5, 5, 0x50d214)
        gdi.GdiFlush()
    finally:
        api.ReleaseDC(ctypes.c_void_p(hwnd), dc)


def receive(pipe, name, trace_mouse=False):
    common.set_per_monitor_v2()
    imm = ctypes.WinDLL("imm32")
    imm.ImmAssociateContext.argtypes = imm.ImmReleaseContext.argtypes = [wintypes.HWND, ctypes.c_void_p]
    imm.ImmGetContext.argtypes = [wintypes.HWND]
    imm.ImmAssociateContext.restype = imm.ImmGetContext.restype = ctypes.c_void_p
    window = Receiver(name, trace_mouse)
    # Only detach this isolated popup, never change the user's active keyboard layout.
    previous = imm.ImmAssociateContext(window.hwnd, None)
    try:
        attached = imm.ImmGetContext(window.hwnd)
        if attached:
            imm.ImmReleaseContext(window.hwnd, attached)
            raise RuntimeError("专窗未能隔离输入法上下文")
        user.SetWindowPos.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_int, ctypes.c_int,
                                      ctypes.c_int, ctypes.c_int, wintypes.UINT]
        assert user.SetWindowPos(window.hwnd, ctypes.c_void_p(-1), 0, 0, 0, 0, 0x0003)
        user.SetForegroundWindow(window.hwnd)
        pipe.send(window.hwnd)
        while True:
            window.pump(8)
            if pipe.poll():
                request = pipe.recv()
                if request == "quit":
                    break
                if request == "keyboard":
                    pipe.send(dict(layout=user.GetKeyboardLayout(0), focused=user.GetFocus() == window.hwnd,
                                   ime_detached=True, trace=window.trace.copy()))
                elif request == "mouse-trace" and window.mouse_trace is not None:
                    pipe.send(window.mouse_trace.copy())
                elif request == "paint":
                    paint(window.hwnd)
                    pipe.send("ready")
                else:
                    pipe.send(window.events.copy())
    finally:
        imm.ImmAssociateContext(window.hwnd, previous)
        window.destroy()


def verify_gate(row, control, trace, *, cancelled=False):
    """Keep every receiver event. Only discount untagged motion with independent gate evidence."""
    eid = row["execution"]
    control_id = control["execution"]
    marks = re.findall(r"\[gate-timing\] submitted ([\w-]+) (\d+)", trace or "")
    submitted = [int(t) for execution, t in marks if execution == eid]
    positive = sum(execution == control_id for execution, _ in marks)
    outcomes = re.findall(r"\[input\] action_id=([\w-]+) execution_id=" + re.escape(eid)
                          + r" kind=(\w+) t=\d+ms (\S+)", trace or "")
    row["gate"] = dict(submitted_ns=submitted, positive_control=control_id,
                       control_submissions=positive, outcomes=outcomes)
    events = row["events"]
    mouse = row["mouse_trace"]
    assert [item["index"] for item in mouse] == [
        i for i, e in enumerate(events) if e[1] in (0x200, 0x201, 0x202)
    ], row
    assert not any(item["host_tag"] for item in mouse), row
    expected = [[0x100, 0x77], [0x101, 0x77]] if cancelled else []
    assert [e[1:] for e in events if e[1] != 0x200] == expected, row
    if trace is None:
        # Standalone runs without a delivery log retain the strict receiver-only check.
        assert not mouse, row
        return
    assert positive > 0, ("成功点击缺少闸门提交记录，不能核实输入来源", row)
    assert len(submitted) == (1 if cancelled else 0), ("闸门提交次数与预期不符", row)
    if cancelled:
        assert [(kind, result) for _, kind, result in outcomes if result == "dispatched"] == [("key", "dispatched")], row
    else:
        assert len(outcomes) == 1 and outcomes[0][1:] == ("click", "REGION_LIMIT_VIOLATION"), row


def measure(library, out, legacy_only=False, suite=None):
    out.mkdir(parents=True, exist_ok=False)
    common.set_per_monitor_v2()
    title = "ScreenTrigger policy " + str(uuid4())
    original_window = user.GetForegroundWindow()
    original_cursor = wintypes.POINT()
    user.GetCursorPos(ctypes.byref(original_cursor))
    pipe, child = multiprocessing.Pipe()
    process = multiprocessing.Process(target=receive, args=(child, title, suite == 'actions'), daemon=True)
    process.start()
    host = None
    observed: dict[str, Any] = {"suite": suite}
    try:
        assert pipe.poll(10)
        hwnd = pipe.recv()
        for p in ([160, 210], [280, 260], [300, 260], [307, 258]):
            assert user.WindowFromPoint(wintypes.POINT(*p)) == hwnd
        assert user.SetCursorPos(160, 210)
        if user.GetForegroundWindow() != hwnd:
            assert user.WindowFromPoint(wintypes.POINT(160, 210)) == hwnd and not user.GetAsyncKeyState(1) & 0x8000
            user.mouse_event(2, 0, 0, 0, 0)
            user.mouse_event(4, 0, 0, 0, 0)
            wait(lambda: user.GetForegroundWindow() == hwnd, "private receiver foreground")
        if suite == "actions":
            # The delivery runner appends native stderr directly to this batch's commands.log.
            os.environ["ST_MEASURE_TIMING"] = "1"
        host = Host(library, out)
        destination = None
        if suite == "targets":
            # Only the trusted file dialog is substituted. Bind, transfer and commit
            # go through the installed ABI and sidecar with an isolated destination.
            def picker(addr, length, buffer, capacity):
                request = json.loads(ctypes.string_at(addr, length))
                if request.get("op") != "pick_text_output" or request.get("mode") != "png":
                    return -1
                answer = json.dumps({"data": destination}).encode()
                if len(answer) > capacity:
                    return -1
                ctypes.memmove(buffer, answer, len(answer))
                return len(answer)
            host.window = Window(picker)
            assert host.dll.st_host_attach_window(host.ptr, host.window) == 0
        host.session = host.call("start")["session_id"]
        win = next(w for w in host.request("list_windows")["windows"] if w["title"] == title)
        assert win["pid"] == process.pid
        binding = host.request("bind_window", window_id=win["window_id"])["binding"]["binding_id"]
        observed["window"] = win
        observed["display"] = host.request("get_display_list")

        def events(request="events"):
            pipe.send(request)
            assert pipe.poll(3)
            return pipe.recv()

        def check_action(row, before, *, cancelled=False):
            end = before + len(row["events"])
            row["mouse_trace"] = [dict(item, index=item["index"] - before)
                                  for item in events("mouse-trace") if before <= item["index"] < end]
            log = out.parent / "commands.log"
            trace = log.read_text("utf8", errors="replace") if log.is_file() else None
            verify_gate(row, observed["next-revision"], trace, cancelled=cancelled)

        def save(source, policy=None):
            params = {} if policy is None else {"action_policy": policy}
            return host.request("save_script", name=str(uuid4()), source=source, parameters=[], **params)["script"]

        def start(script):
            assert user.GetForegroundWindow() == hwnd
            return host.request("execute_script", script_id=script["id"], binding_id=binding)["execution_id"]

        def run(label, script, expected):
            before = len(events())
            started = time.monotonic()
            eid = start(script)
            state = host.until(eid, "completed")
            time.sleep(.08)
            actual = events()[before:]
            observed[label] = dict(execution=eid, started=started, state=state, events=actual)
            if suite == "actions" and label.startswith("rejected-"):
                check_action(observed[label], before)
            assert [e[2:] for e in actual if e[1] == 0x201] == expected, observed[label]
            assert [e[2:] for e in actual if e[1] == 0x202] == expected
            return actual

        if legacy_only:
            run("legacy", save("click_at(300,260); return true"), [[300,260]])
            return
        def target_window_case():
            pipe.send("paint")
            assert pipe.poll(3) and pipe.recv() == "ready"
            shot = host.request("capture_window", binding_id=binding)["image"]
            ids = []
            try:
                for rgb in ((230,30,40), (40,90,240), (20,210,80)):
                    params = dict(color_space="rgb", color=dict(zip("rgb", rgb)))
                    draft = dict(name="stage3-" + str(uuid4()), image_id=shot["image_id"], anchor_condition_id="c",
                                 conditions={"op":"all", "children":[dict(type="color",id="c",params=params)]})
                    ids.append(host.request("create_target", draft=draft)["target"]["id"])
            finally:
                host.request("release_image", image_id=shot["image_id"])
            source = "local a,b,c=" + ",".join(map(json.dumps,ids)) + """
                local stable=wait_screen_stable_v2({duration=.15,interval=.1,timeout=4})
                assert(stable.condition_met)
            """
            if suite == "targets":
                expected = [[0x201,395,245], [0x202,395,245]]
                source += """
                local all=find_targets_v2({a,b})
                assert(#all.results==2 and all.count==2)
                assert(all.results[1].frame_id==all.frame_id and all.results[2].frame_id==all.frame_id)
                local any=wait_for_any_target_v2({a,b},2)
                assert(any.condition_met and #any.results==1 and any.data.skipped[1]==b)
                local both=wait_for_all_targets_v2({a,b},2)
                assert(both.condition_met and #both.results==2)
                local page=find_positions_v2(c,false)
                assert(page.data.complete and page.data.total==101 and page.count==100)
                local tail=next_positions_v2(page.next_page)
                assert(page.frame_id==tail.frame_id and tail.count==1 and tail.data.offset==100)
                local locations={}
                for _,p in ipairs({page,tail}) do
                    for _,m in ipairs(p.matches) do
                        local key=m.bbox.x..","..m.bbox.y
                        assert(not locations[key])
                        locations[key]=true
                    end
                end
                local pick=priority_target_v2({b,a})
                assert(pick.data.selected_id==b and #pick.results==1)
                assert(priority_target_v2({a,b}).data.selected_id==a)
                local relative=find_relative_v2(a,b,1,"center",180,-20,40,40)
                assert(relative.found and relative.frame_id==relative.data.anchor.frame_id)
                local ok,err=pcall(click_target_v2,a,-500,0)
                assert(not ok and err.code=="REGION_LIMIT_VIOLATION")
                local hit=click_target_v2(b,-5,5,"left",70,1)
                assert(hit.dispatch.dispatched)
                return {batch=all, any=any, both=both, selected=pick, relative=relative,
                        total=page.data.total, first=page, last=tail, hit=hit}
                """
            else:
                expected = [[0x201,200,240], [0x202,400,240]]
                source += """
                local drag=drag_targets_v2(a,b,1,1,0,0,0,0,.18)
                assert(drag.dispatch.dispatched)
                return {drag=drag}
                """
            before = len(events())
            eid = start(save(source))
            state = host.until(eid, "completed")
            time.sleep(.12)
            label = "targets" if suite == "targets" else "drag"
            observed[label] = dict(events=events()[before:], state=state, source=source, ids=ids)
            assert [e[1:] for e in observed[label]["events"] if e[1] in (0x201,0x202)] == expected

        if suite == "targets":
            target_window_case()
            def pick_png():
                return host.call("pick_text_output", session_id=host.session, mode="png")["output_token"]
            assert pick_png() is None
            path = (out / "capture.png").resolve()
            destination = str(path)
            token = pick_png()
            assert token and not path.exists()
            script = save("""
                local r=capture_screen_v2()
                local image=r.data.image
                local bytes=save_png(image)
                release_image(image)
                return {width=image.width,height=image.height,sha256=image.sha256,bytes=bytes}
            """)
            eid = host.request("execute_script", script_id=script["id"], binding_id=binding,
                               output_token=token)["execution_id"]
            saved_image = host.until(eid,"completed")["result"]
            png = path.read_bytes()
            width, height, rgb = decode_png_to_rgb(png)
            bgr = bytearray(rgb)
            bgr[0::3], bgr[2::3] = rgb[2::3], rgb[0::3]
            assert saved_image == dict(width=width, height=height, sha256=sha256(bgr).hexdigest(), bytes=len(png))
            expect("CONFLICT", pick_png)
            assert path.read_bytes() == png
            observed["png"] = dict(image=saved_image, sha256=sha256(png).hexdigest(),
                                   cancelled=True, conflict=True, picker="fixture")
            return
        policy = dict(version=1, curve={"c1":[0,50], "c2":[0,50]},
                      offset={"x":[7,7], "y":[-2,-2]}, delay_ms=[35,35])
        two = save("action_with_policy({version=1,curve=false,offset={x={0,0},y={0,0}}},'click_at',280,260); "
                   "click_at(300,260); return true", policy)
        actual = run("override-and-inherit", two, [[280,260], [307,258]])
        first_click = next(e for e in actual if e[1] == 0x201)
        assert first_click[0] - observed["override-and-inherit"]["started"] >= .030
        assert any(e[1] == 0x200 and e[0] > first_click[0] and e[3] > 270 for e in actual)
        run("legacy", save("click_at(300,260); return true"), [[300,260]])
        if suite == "actions":
            held = run("timed-click", save("click_at(300,260,'left',2,90)"), [[300,260],[300,260]])
            edges = [e for e in held if e[1] in (0x201, 0x202)]
            assert [e[1] for e in edges] == [0x201,0x202]*2
            assert all(edges[i+1][0]-edges[i][0] >= .075 for i in (0,2))
            before = len(events())
            eid = start(save("move_to(300,260,0); local x,y=get_mouse_position(); "
                             "mouse_down('left'); move_to(x-20,y-10,.12); mouse_up('left'); "
                             "press_key('a'); wait(.08); press_key('tab'); wait(.08); press_key('enter'); "
                             "return pointer_mode()"))
            state = host.until(eid,"completed")
            time.sleep(.1)
            records = events()[before:]
            keyboard = events("keyboard")
            observed["edges"] = dict(state=state, events=records, keyboard=keyboard)
            assert state["result"] == "foreground" and keyboard["focused"]
            actual = [e[1:] for e in records if e[1] != 0x200]
            assert actual == [
                [0x201,300,260],[0x202,280,250],[0x100,65],[0x101,65],[0x100,9],[0x101,9],[0x100,13],[0x101,13]
            ], actual
            # Use OS message times so delayed pumping cannot compress the measured interval.
            ticks = [e["tick_ms"] for e in keyboard["trace"] if e["stage"] == "window" and e["message"] == 0x100]
            gaps = [(right - left) & 0xFFFFFFFF for left, right in zip(ticks, ticks[1:])]
            keyboard["intervals_ms"] = gaps
            assert len(gaps) == 2 and min(gaps) >= 60, gaps
            target_window_case()
        saved = save("wait(.5); click_at(300,260); return true", policy)
        before = len(events())
        eid = start(saved)
        changed = host.request("save_script", name=saved["name"], script_id=saved["id"], expected_revision=saved["revision"],
                               parameters=[], source="wait(.5); click_at(300,260); return true", action_policy={"version":1})["script"]
        state = host.until(eid,"completed")
        time.sleep(.08)
        observed["snapshot"] = dict(state=state, old_revision=saved["revision"], new_revision=changed["revision"], events=events()[before:])
        assert [e[2:] for e in observed["snapshot"]["events"] if e[1] == 0x201] == [[307,258]]
        run("next-revision", changed, [[300,260]])
        for label, overrides in (("offset", "offset={x={450,450},y={0,0}}"),
                                 ("curve", "curve={c1={0,500},c2={0,500}}")):
            script = save("local ok,e=pcall(action_with_policy,{version=1,"+overrides+"},'click_at',300,260); return e.code")
            records = run("rejected-"+label, script, [])
            row = observed["rejected-"+label]
            assert row["state"]["result"] == "REGION_LIMIT_VIOLATION", row
            if suite != "actions":
                assert not records, row
        sequence = ("key_down('F8'); action_with_policy({version=1,delay_ms={4500,4500}},'click_at',300,260); "
                    "key_up('F8'); press_key('tab')")
        wait_script = save(sequence)
        before = len(events())
        assert not user.GetAsyncKeyState(0x77) & 0x8000
        eid = start(wait_script)
        wait(lambda:any(e[1] == 0x100 for e in events()[before:]), "owned F8 down")
        stopped = time.monotonic()
        host.request("stop_script", execution_id=eid)
        state = host.until(eid,"cancelled")
        time.sleep(.15)
        records = events()[before:]
        observed["cancel"] = dict(state=state, stop_at=stopped, elapsed=time.monotonic()-stopped,
                                  events=records, source=sequence, keyboard=events("keyboard"))
        assert [e[1:] for e in records if e[1]!=0x200] == [[0x100,0x77],[0x101,0x77]]
        assert not user.GetAsyncKeyState(0x77) & 0x8000
        if suite == "actions":
            observed["cancel"]["execution"] = eid
            time.sleep(.1)
            observed["cancel"]["events"] = events()[before:]
            check_action(observed["cancel"], before, cancelled=True)
        else:
            assert len(events()) == before+len(records)
    finally:
        if host:
            host.close()
        if process.is_alive():
            pipe.send("quit")
            process.join(3)
        if process.is_alive():
            process.terminate()
            process.join(3)
        user.SetCursorPos(original_cursor.x, original_cursor.y)
        if original_window and user.IsWindow(original_window):
            user.SetForegroundWindow(original_window)
        (out/"observations.json").write_text(json.dumps(observed, ensure_ascii=False, indent=2), encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("library", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--legacy-only", action="store_true")
    parser.add_argument("--suite", choices=("targets", "actions"))
    args = parser.parse_args()
    measure(args.library, args.output, args.legacy_only, args.suite)
