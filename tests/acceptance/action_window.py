"""Additional foreground receiver checks for TASK-102–110. Run by the actions delivery only."""
import argparse
import ctypes
from ctypes import wintypes
import json
import multiprocessing
from pathlib import Path
import time
from uuid import uuid4

from policy_window import Host, common, receive, user, wait


MOVE, DOWN, UP = 0x200, 0x201, 0x202
KEY_DOWN, KEY_UP, F8 = 0x100, 0x101, 0x77


def measure(library: Path, output: Path):
    output.mkdir(parents=True, exist_ok=False)
    common.set_per_monitor_v2()
    original = user.GetForegroundWindow()
    cursor = wintypes.POINT()
    assert user.GetCursorPos(ctypes.byref(cursor))
    title = "ScreenTrigger actions " + str(uuid4())
    pipe, child = multiprocessing.Pipe()
    receiver = multiprocessing.Process(target=receive, args=(child, title), daemon=True)
    receiver.start()
    host = None
    hwnd = None
    cases = {}

    def events():
        pipe.send("events")
        assert pipe.poll(3), "专窗未返回事件"
        return pipe.recv()

    def idle():
        return not any(user.GetAsyncKeyState(vk) & 0x8000 for vk in (1, 2, 4, F8))

    def run(name, source, *, stop_on=None, pause=False):
        assert idle() and user.GetForegroundWindow() == hwnd
        script = host.save(source)
        before = len(events())
        row = cases[name] = dict(source=source, script=script)
        eid = row["execution_id"] = host.request("execute_script", script_id=script,
                                                binding_id=binding)["execution_id"]
        try:
            if stop_on:
                wait(lambda: stop_on(events()[before:]), name)
                if pause:
                    host.request("pause_script", execution_id=eid)
                    row["paused"] = host.until(eid, "paused")
                    wait(idle, "暂停后释放")
                    wait(lambda: any(e[1] == KEY_UP for e in events()[before:]), "专窗实收抬键")
                row["stop_at"] = time.monotonic()
                host.request("stop_script", execution_id=eid)
            row["state"] = host.until(eid, "cancelled" if stop_on else "completed")
            wait(idle, "无残留持有")
            assert user.GetForegroundWindow() == hwnd, "专窗意外失焦"
            time.sleep(.12)
            records = row["events"] = events()[before:]
            if stop_on:
                time.sleep(.2)
                assert records == events()[before:], "停止后仍有输入"
            return records
        finally:
            if "events" not in row:
                row["events"] = events()[before:]

    try:
        assert pipe.poll(10)
        hwnd = pipe.recv()
        for x, y in ((160, 210), (200, 240), (400, 240)):
            assert user.WindowFromPoint(wintypes.POINT(x, y)) == hwnd
        assert idle() and user.SetCursorPos(160, 210)
        if user.GetForegroundWindow() != hwnd:
            assert user.WindowFromPoint(wintypes.POINT(160, 210)) == hwnd and idle()
            user.mouse_event(2, 0, 0, 0, 0)
            user.mouse_event(4, 0, 0, 0, 0)
        wait(lambda: user.GetForegroundWindow() == hwnd, "专窗前台")
        host = Host(library, output)
        host.session = host.call("start")["session_id"]
        window = next(w for w in host.request("list_windows")["windows"] if w["title"] == title)
        assert window["pid"] == receiver.pid
        binding = host.request("bind_window", window_id=window["window_id"])["binding"]["binding_id"]
        cases["receiver"] = window
        cases["display"] = host.request("get_display_list")
        time.sleep(.1)

        read = run("pointer", """
            local x,y=get_mouse_position()
            assert(x==160 and y==210 and pointer_mode()=="foreground")
            return {x=x,y=y}
        """)
        assert not read
        assert user.WindowFromPoint(wintypes.POINT(160, 210)) == hwnd
        for name, curve in [("linear", "false"), ("curve", "{c1={0,60},c2={0,60}}")]:
            records = run(name, """
                move_to(400,240,0)
                local x,y=get_mouse_position()
                action_with_policy({version=1,curve=%s}, "move_to", x-200,y,.45)
            """ % curve)
            moves = [e[2:] for e in records if e[1] == MOVE]
            assert moves[-1] == [200, 240]
            middle = [y for x, y in moves if 230 < x < 370]
            assert middle and (max(middle) > 260 if name == "curve" else set(middle) == {240})

        held = run("key-pause", 'key_down("f8"); key_down("f8"); wait(8); key_up("f8"); press_key("tab")',
                   stop_on=lambda trace: any(e[1] == KEY_DOWN for e in trace), pause=True)
        assert [e[1:] for e in held if e[1] != MOVE] == [[KEY_DOWN, F8], [KEY_UP, F8]]

        interval = run("delay-stop", """
            if false then wait_random(8,8) end
            key_down("f8")
            wait_random(5,5)
            key_up("f8")
            press_key("tab")
        """, stop_on=lambda trace: any(e[1] == KEY_DOWN for e in trace))
        assert [e[1:] for e in interval if e[1] != MOVE] == [[KEY_DOWN, F8], [KEY_UP, F8]]

        pipe.send("paint")
        assert pipe.poll(3) and pipe.recv() == "ready"
        shot = host.request("capture_window", binding_id=binding)["image"]
        ids = []
        try:
            for rgb in ((230, 30, 40), (40, 90, 240)):
                color = dict(zip("rgb", rgb))
                leaf = dict(type="color", id="c", params=dict(color_space="rgb", color=color))
                draft = dict(name="action-" + str(uuid4()), image_id=shot["image_id"], anchor_condition_id="c",
                             conditions=dict(op="all", children=[leaf]))
                ids.append(host.request("create_target", draft=draft)["target"]["id"])
        finally:
            host.request("release_image", image_id=shot["image_id"])
        targets = "local a,b=" + ",".join(map(json.dumps, ids)) + "\n"
        rejected = run("preflight", targets + """
            local missing=drag_targets_v2(a,b,1,2,0,0,0,0,.1)
            assert(not missing.data.ready and not missing.dispatch.dispatched)
            local ok,e=pcall(action_with_policy,{version=1,curve={c1={0,550},c2={0,550}}},
                             "drag_targets_v2",a,b,1,1,0,0,0,0,.3)
            assert(not ok and e.code=="REGION_LIMIT_VIOLATION")
            assert(not pcall(click_at,200,240,"left",1,-1))
            assert(not pcall(mouse_up,"left"))
        """)
        assert not rejected
        clicks = run("hold", targets + """
            local r=click_target_v2(a,0,0,"left",150,1)
            assert(r.dispatch.dispatched)
            click_anchor({version=1,scope="window",strategy="offset",reference_width=420,
                          reference_height=260,x=100,y=100},"left",1,150)
        """)
        edges = [e for e in clicks if e[1] != MOVE]
        assert [e[1:] for e in edges] == [[DOWN, 200, 240], [UP, 200, 240]] * 2
        assert min(edges[i+1][0] - edges[i][0] for i in (0, 2)) >= .12

        for name, source in [
            ("long-click", 'click_at(200,240,"left",2,5000)'),
            ("mouse-edge", 'mouse_down("left"); wait(8); mouse_up("left")'),
            ("drag", targets + 'drag_targets_v2(a,b,1,1,0,0,0,0,4)'),
        ]:
            def started(trace):
                return any(e[1] == DOWN for e in trace) and (
                    name != "drag" or any(e[1] == MOVE and 220 <= e[2] < 400 for e in trace))
            records = run(name, source + '; press_key("tab")', stop_on=started)
            edges = [e for e in records if e[1] != MOVE]
            assert [e[1] for e in edges] == [DOWN, UP]
            assert edges[0][2:] == [200, 240] and edges[1][2] < 400
            assert 0 <= edges[1][0] - cases[name]["stop_at"] < 2
            assert not any(e[1] == MOVE for e in records[records.index(edges[1]) + 1:])
    finally:
        try:
            if host:
                host.close()
        finally:
            restore = hwnd is not None and user.GetForegroundWindow() == hwnd
            if receiver.is_alive():
                pipe.send("quit")
                receiver.join(3)
            if receiver.is_alive():
                receiver.terminate()
                receiver.join(3)
            if restore and idle():
                user.SetCursorPos(cursor.x, cursor.y)
            if restore and original and user.IsWindow(original):
                user.SetForegroundWindow(original)
            (output / "observations.json").write_text(json.dumps(cases, ensure_ascii=False, indent=2),
                                                      encoding="utf8")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("library", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    if not __debug__:
        parser.error("请开启 Python 断言")
    measure(args.library, args.output)
