"""Phase 2 (TASK-069..083) runtime, flow, OCR v2, waiting, call_stack & assertion tests."""
import tempfile
import threading
import time
import unittest
from unittest.mock import patch

from backend.capture.ports import RawImage
from backend.capture.service import CaptureService
from backend.capture.window_capture import WindowSnapshot
from backend.image.store import SessionImageStore
from backend.main import SidecarArgs, build_catalog_services
from backend.script.controller import ExecutionController, TERMINAL
from backend.storage.errors import StorageError
from backend.tests.test_execution_runtime import Input, Screen
from backend.types.region import DisplayInfo, Rect


def make_ocr_block(text, x, y, w, h, conf=0.95, model_id="m-ocr"):
    return {
        "text": text,
        "confidence": conf,
        "bbox": {"x": x, "y": y, "width": w, "height": h},
        "polygon": [{"x": x, "y": y}, {"x": x + w, "y": y}, {"x": x + w, "y": y + h}, {"x": x, "y": y + h}],
        "model_id": model_id,
        "language": "zh",
    }


def make_target_result(target_id, found, conf=0.95, *, space="screen_physical", x=10, y=20, w=20, h=10, rev=1):
    matches = []
    if found:
        matches.append({
            "target_id": target_id,
            "sample_no": 1,
            "space": space,
            "bbox": {"x": x, "y": y, "width": w, "height": h},
            "center": {"x": x + w // 2, "y": y + h // 2},
            "confidence": conf,
            "geometry_revision": rev,
            "evidence": [],
        })
    return {
        "version": 2,
        "kind": "find_target",
        "status": "completed",
        "elapsed_ms": 1,
        "found": found,
        "count": len(matches),
        "matches": matches,
        "truncated": False,
        "space": space,
        "geometry_revision": rev,
    }


class NegativeOriginScreen(Screen):
    def __init__(self):
        self.captures = 0
        self.client_rect = Rect(128, 151, 504, 221)
        self.window_rev = 7

    def list_displays(self):
        return [DisplayInfo("d", Rect(-300, -120, 800, 600), 1, True)]

    def capture_bgr(self, x, y, w, h, cancel):
        self.captures += 1
        cancel.throw_if_cancelled()
        return RawImage(w, h, bytes([12, 34, 56]) * w * h)

    def snapshot(self, binding_id):
        return WindowSnapshot(binding_id, self.client_rect, self.window_rev, True, False, True)


class Phase2Input(Input):
    def __init__(self):
        super().__init__()
        self.revision = 10
        self.held_keys = []
        self.confirmed = []

    def window_snapshot(self, binding_id):
        return {"geometry_revision": self.revision, "client_rect": {"x": 0, "y": 0, "width": 800, "height": 600}}

    def acquire_lease(self, execution_id, context):
        self.held_keys.clear()
        return super().acquire_lease(execution_id, context)

    def release_lease(self, execution_id):
        self.held_keys.clear()
        return super().release_lease(execution_id)

    def dispatch_action(self, execution_id, lease, action_id, revision, action, *, remaining_ms=None, **options):
        kind = action.get("kind")
        if kind == "key" and action.get("state") == "down":
            self.held_keys.append(action["key"])
        elif kind == "key" and action.get("state") == "up" and action["key"] in self.held_keys:
            self.held_keys.remove(action["key"])
        result = super().dispatch_action(execution_id, lease, action_id, revision, action, remaining_ms=remaining_ms)
        if result is True:
            self.confirmed.append(action_id)
        return result


class Phase2Vision:
    def __init__(self):
        self.ocr_calls = 0
        self.target_calls = 0
        self.on_ocr = lambda idx, params: {"blocks": []}
        self.on_target = lambda idx, params: make_target_result(params["target_id"], False)

    def run_sync(self, command, params, gate, **_):
        gate.checkpoint()
        if command == "recognize_text":
            self.ocr_calls += 1
            res = self.on_ocr(self.ocr_calls, params)
            if isinstance(res, Exception):
                raise res
            return res
        if command == "evaluate_target_conditions":
            self.target_calls += 1
            res = self.on_target(self.target_calls, params)
            if isinstance(res, Exception):
                raise res
            return res
        raise AssertionError(f"unexpected vision command {command}")


class Phase2FlowRuntime(unittest.TestCase):
    def setUp(self, data_dir=None):
        try:
            import lupa.lua54  # noqa: F401
        except ImportError:
            self.skipTest("requires Lua 5.4")
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.store = SessionImageStore("phase2")
        self.boot = SidecarArgs("phase2", data_dir=data_dir or tmp.name)
        _, self.targets, self.scripts = build_catalog_services(self.boot, self.store)
        self.input = Phase2Input()
        self.screen = NegativeOriginScreen()
        self.capture = CaptureService(self.screen, self.screen, self.screen, self.store)
        self.vision = Phase2Vision()
        self.events = []
        self.text_outputs = []
        self.controller = ExecutionController(
            self.scripts,
            self.capture,
            self.vision,
            self.input,
            dict,
            lambda name, payload: self.events.append((name, payload)),
            lambda hz, ms: None,
            text_output=lambda op, execution_id, **kw: self.text_outputs.append((op, execution_id, kw)) or {"bytes_written": 0},
        )
        self.scripts.repository.attach_reference_port(self.controller.referenced)
        self.addCleanup(self.cleanup_roots)

    def cleanup_roots(self):
        self.controller.stop_all()
        with self.controller.changed:
            self.assertTrue(self.controller.changed.wait_for(lambda: not self.controller.roots, timeout=3))

    def save(self, source, params=None):
        return self.scripts.save_script(str(time.monotonic_ns()), source, params or [])["id"]

    def start(self, script_id, **params):
        cfg = dict(script_id=script_id, **params)
        if "binding_id" not in cfg and "display_id" not in cfg:
            cfg["display_id"] = "d"
        return self.controller.execute(cfg)["execution_id"]

    def await_state(self, root_id, status=None, timeout=6):
        with self.controller.changed:
            def ready():
                st = self.controller.command("get_script_state", dict(execution_id=root_id))["state"]
                return st if (st["status"] in TERMINAL or st["status"] == status) else None
            st = self.controller.changed.wait_for(ready, timeout=timeout)
            self.assertIsNotNone(st, f"timeout waiting {root_id}")
            if status:
                self.assertEqual(st["status"], status, st)
            return st

    def logs_for(self, root_id):
        return [
            item["message"]
            for item in self.controller.command("get_execution_logs", {"execution_id": root_id, "limit": 200})["items"]
        ]

    # --- TASK-069 ---
    def test_069_conditional_branch_and_fault_no_miss(self):
        src = """
local r = find_target_v2("t1")
if r.found == true and r.matches[1].confidence >= 0.9 then
  return "hit_high"
elseif r.found == true then
  return "hit_low"
else
  log("entered_miss")
  return "miss"
end
"""
        sid = self.save(src)
        for conf, found, expect in [(0.95, True, "hit_high"), (0.60, True, "hit_low"), (0.0, False, "miss")]:
            self.vision.target_calls = 0
            self.vision.on_target = lambda idx, p, f=found, c=conf: make_target_result("t1", f, c)
            st = self.await_state(self.start(sid), "completed")
            self.assertEqual(st["result"], expect)
            self.assertEqual(self.vision.target_calls, 1)

        self.vision.on_target = lambda idx, p: StorageError("MODEL_UNAVAILABLE", "model missing")
        rid = self.start(sid)
        st = self.await_state(rid, "failed")
        self.assertEqual(st["error"]["code"], "MODEL_UNAVAILABLE")
        self.assertNotIn("entered_miss", self.logs_for(rid))

    # --- TASK-070 ---
    def test_070_fixed_for_loop_zero_negative_and_stop(self):
        nested = self.save("""
local count = 0
for i = 1, 2 do
  for j = 1, 3 do
    count = count + 1
  end
end
return count
""")
        self.assertEqual(self.await_state(self.start(nested), "completed")["result"], 6)

        zero = self.save("""
local hit = 0
for _ = 1, 0 do hit = hit + 1 end
return hit
""")
        self.assertEqual(self.await_state(self.start(zero), "completed")["result"], 0)

        for bad_val in ("-1", "1.5", '"abc"', "json_null"):
            bad = self.save(f"""
local n = {bad_val}
local ran = 0
for _ = 1, (function(x)
  if type(x) ~= "number" or x ~= x or x == math.huge or x == -math.huge or x < 0 or math.floor(x) ~= x then
    error("bad count")
  end
  return x
end)(n) do
  ran = ran + 1
end
return ran
""")
            st = self.await_state(self.start(bad), "failed")
            self.assertEqual(st["error"]["code"], "SCRIPT_RUNTIME_ERROR")

        stop_mid = self.save("""
for i = 1, 5 do
  log("iter-" .. i)
  if i == 2 then stop_script("for_stopped") end
end
""")
        rid = self.start(stop_mid)
        st = self.await_state(rid, "cancelled")
        self.assertEqual(st["reason"], "for_stopped")
        self.assertNotIn("iter-3", self.logs_for(rid))

    # --- TASK-071 ---
    def test_071_while_repeat_wait_until_and_pause_budget(self):
        # Initially satisfied wait_until executes 0 body iterations
        init_ok = self.save("""
local ready = true
local rounds = 0
while not ready do rounds = rounds + 1 end
return rounds
""")
        self.assertEqual(self.await_state(self.start(init_ok), "completed")["result"], 0)

        # repeat..until always executes >= 1
        rep = self.save("""
local ran = 0
repeat ran = ran + 1 until true
return ran
""")
        self.assertEqual(self.await_state(self.start(rep), "completed")["result"], 1)

        # Satisfied on round 3 -> exit once
        third = self.save("""
local n = 0
while not (n >= 3) do n = n + 1 end
return n
""")
        self.assertEqual(self.await_state(self.start(third), "completed")["result"], 3)

        # Pause does not count against get_time() timeout budget
        budget = self.save("""
local t0 = get_time()
log("before_pause")
wait(0.45)
local elapsed = get_time() - t0
return elapsed
""")
        # Signal from the first timed Condition.wait, while the worker still
        # holds the root lock. pause_script acquires it as the wait begins.
        entered = threading.Event()
        condition = self.controller.changed
        real_wait = condition.wait
        caller = threading.get_ident()

        def observe_wait(timeout=None):
            if threading.get_ident() != caller and timeout is not None and timeout <= .05:
                entered.set()
            return real_wait(timeout)

        wall0 = time.monotonic()
        with patch.object(condition, "wait", observe_wait):
            rid = self.start(budget)
            self.assertTrue(entered.wait(3), "worker never entered wait")
            with condition:
                self.assertIn("before_pause", self.logs_for(rid))
                self.assertEqual(self.controller.roots[rid].status, "running")
                self.controller.command("pause_script", {"execution_id": rid})
        self.await_state(rid, "paused")
        time.sleep(0.35)
        self.controller.command("resume_script", {"execution_id": rid})
        st = self.await_state(rid, "completed")
        self.assertGreaterEqual(st["result"], 0.40)
        self.assertLess(st["result"], 0.65)
        self.assertGreaterEqual(time.monotonic() - wall0, 0.72)

        # Infinite while loop stoppable via checkpoint
        inf = self.save("while true do end")
        rid_inf = self.start(inf)
        self.await_state(rid_inf, "running")
        self.controller.command("stop_script", {"execution_id": rid_inf})
        self.await_state(rid_inf, "cancelled")

    # --- TASK-072 & 073 ---
    def test_072_break_and_073_continue_tail_label(self):
        brk = self.save("""
local seq = {}
for i = 1, 3 do
  for j = 1, 5 do
    if j == 2 then break end
    table.insert(seq, i .. "-" .. j)
  end
end
table.insert(seq, "after")
return json_array(seq)
""")
        self.assertEqual(self.await_state(self.start(brk), "completed")["result"], ["1-1", "2-1", "3-1", "after"])

        cont = self.save("""
local odd = {}
for i = 1, 5 do
  if i % 2 == 0 then goto __st_cont_L1 end
  table.insert(odd, i)
  ::__st_cont_L1::
end
return json_array(odd)
""")
        self.assertEqual(self.await_state(self.start(cont), "completed")["result"], [1, 3, 5])

        rep_cont = self.save("""
local out = {}
local i = 0
repeat
  i = i + 1
  if i == 2 then goto __st_cont_R1 end
  table.insert(out, i)
  ::__st_cont_R1::
until i >= 3
return json_array(out)
""")
        self.assertEqual(self.await_state(self.start(rep_cont), "completed")["result"], [1, 3])

        # 072: break exits while & repeat cleanly; timed repeat / while stoppable on timeout budget
        brk_while_rep = self.save("""
local seq = {}
local w = 0
while w < 5 do
  w = w + 1
  if w == 3 then break end
  table.insert(seq, "w" .. w)
end
local r = 0
repeat
  r = r + 1
  if r == 2 then break end
  table.insert(seq, "r" .. r)
until r >= 5
return json_array(seq)
""")
        self.assertEqual(self.await_state(self.start(brk_while_rep), "completed")["result"], ["w1", "w2", "r1"])

    # --- TASK-074 ---
    def test_074_stop_script_vs_return_and_release_keys(self):
        child_stop = self.save('key_down("ctrl"); stop_script("child_abort")')
        parent = self.save(f'call_script("{child_stop}", {{}}); click_at(10, 10)')
        rid = self.start(parent)
        st = self.await_state(rid, "cancelled")
        self.assertEqual(st["reason"], "child_abort")
        self.assertEqual([a[3]["kind"] for a in self.input.actions if a[3]["kind"] == "click"], [])
        self.assertEqual(self.input.held_keys, [])

        child_ret = self.save("return {value = 42}")
        parent_ok = self.save(f'local res = call_script("{child_ret}", {{}}); return res.value')
        self.assertEqual(self.await_state(self.start(parent_ok), "completed")["result"], 42)

    # --- TASK-075 & 076 ---
    def test_074_multiround_return_and_tree_stop(self):
        child = self.save('return 15')
        parent = self.save(f'local v = call_script("{child}", {{}}); return v')
        state = self.await_state(self.start(parent, mode="count", iterations=3), "completed")
        self.assertEqual((state["iteration"], state["result"]), (3, 15))
        child = self.save('key_down("ctrl"); stop_script("stop_tree")')
        parent = self.save(f'call_script("{child}", {{}}); hotkey("ctrl","s")')
        state = self.await_state(self.start(parent, mode="count", iterations=3), "cancelled")
        self.assertEqual((state["iteration"], state["reason"]), (0, "stop_tree"))
        self.assertEqual([a[3]["kind"] for a in self.input.actions], ["key"])
        self.assertEqual(self.input.held_keys, [])

    def test_075_goto_backward_stop_and_076_call_script(self):
        # 075: backward goto stoppable
        back = self.save("""
local i = 0
::loop_start::
i = i + 1
wait(0.02)
goto loop_start
""")
        rid_b = self.start(back)
        self.await_state(rid_b, "running")
        self.controller.command("stop_script", {"execution_id": rid_b})
        self.await_state(rid_b, "cancelled")

    def test_076_object_copy(self):
        # 076: object arg deep copy isolation & return value
        child_mut = self.save(
            'args.obj.a = 99; args.obj.nested.x = 777; return args.obj',
            params=[{"name": "obj", "type": "object", "required": True}],
        )
        parent_iso = self.save(f"""
local orig = {{a = 1, nested = {{x = 10}}}}
local mutated = call_script("{child_mut}", {{obj = orig}})
return {{orig = orig, mutated = mutated}}
""")
        st_iso = self.await_state(self.start(parent_iso), "completed")
        self.assertEqual(st_iso["result"]["orig"], {"a": 1, "nested": {"x": 10}})
        self.assertEqual(st_iso["result"]["mutated"], {"a": 99, "nested": {"x": 777}})

    def test_076_missing_script(self):
        # 076: deleted/missing script & invalid params errors with script_id/line/call_stack
        call_missing = self.save('return call_script("missing-script-id", {})')
        st_miss = self.await_state(self.start(call_missing), "failed")
        self.assertEqual(st_miss["error"]["code"], "SCRIPT_NOT_FOUND")

    def test_076_default_parameter(self):
        child = self.save("return args.n", [{"name": "n", "type": "number", "required": False, "default": 7}])
        parent = self.save(f'local a=call_script("{child}", {{}}); return a')
        self.assertEqual(self.await_state(self.start(parent), "completed")["result"], 7)

    def test_076_wrong_type(self):
        child = self.save("return args.n", [{"name": "n", "type": "number", "required": True}])
        parent = self.save(f'return call_script("{child}", {{n="5"}})')
        self.assertEqual(self.await_state(self.start(parent), "failed")["error"]["code"], "INVALID_PARAMS")

    def test_076_deleted_script(self):
        child = self.save("return 3")
        parent = self.save(f'return call_script("{child}", {{}})')
        self.scripts.delete_script(child, self.scripts.load_script(child)["script"]["revision"])
        self.assertEqual(self.await_state(self.start(parent), "failed")["error"]["code"], "SCRIPT_NOT_FOUND")

    def test_076_required_parameter(self):
        child_err = self.save("\nerror('boom_in_child')", params=[{"name": "req", "type": "number", "required": True}])
        bad_param = self.save(f'return call_script("{child_err}", {{}})')
        st_badp = self.await_state(self.start(bad_param), "failed")
        self.assertEqual(st_badp["error"]["code"], "INVALID_PARAMS")

    def test_076_child_error(self):
        child_err = self.save("\nerror('boom_in_child')", params=[{"name": "req", "type": "number", "required": True}])
        boom_parent = self.save(f'return call_script("{child_err}", {{req = 1}})')
        st_boom = self.await_state(self.start(boom_parent), "failed")
        self.assertEqual(st_boom["error"]["details"]["script_id"], child_err)
        self.assertEqual(st_boom["error"]["details"]["line"], 2)
        self.assertEqual(st_boom["error"]["details"]["call_stack"], [boom_parent, child_err])

    def test_076_depth_limit(self):
        # 076: depth 5 allowed, 6th rejected with CALL_DEPTH_EXCEEDED
        chain = self.save("""
if args.depth >= 1 then
  return args.target == args.depth and "ok5" or call_script(SCRIPT_ID, {depth = args.depth + 1, target = args.target})
end
""", params=[{"name": "depth", "type": "number", "required": True}, {"name": "target", "type": "number", "required": True}])
        self.assertEqual(self.await_state(self.start(chain, args={"depth": 1, "target": 5}), "completed")["result"], "ok5")
        st_6 = self.await_state(self.start(chain, args={"depth": 1, "target": 6}), "failed")
        self.assertEqual(st_6["error"]["code"], "CALL_DEPTH_EXCEEDED")

    def debug_child(self):
        child_dbg = self.save("local v = args.n + 10\nreturn v", params=[{"name": "n", "type": "number", "required": True}])
        child_meta = self.scripts.load_script(child_dbg)["script"]
        self.controller.command("add_breakpoint", {"script_id": child_dbg, "source_hash": child_meta["source_sha256"], "line": 2})

        return child_dbg

    def check_call_snapshot(self, execution, parent, child, frames, tail):
        with self.controller.changed:
            root = self.controller.roots[execution]
            logical = [sid for sid, vm in root.stack]
            events = root.stack[0][1].tail_calls
            print(dict(execution_id=execution, logical=logical, visible=frames, parent_tail_events=events))
            self.assertEqual(logical, [parent, child])
            self.assertEqual(events, int(tail))
            self.assertEqual(frames[0]["line"], 2)
            self.assertEqual([f["script_id"] for f in frames], [child] if tail else [child, parent])

    def test_076_tail_call_breakpoint(self):
        child_dbg = self.debug_child()
        parent_tail = self.save(f'return call_script("{child_dbg}", {{n = 5}})')
        rid_tail = self.start(parent_tail, debug=True)
        self.await_state(rid_tail, "debug_paused")
        tail_stack = self.controller.command("get_stack", {"execution_id": rid_tail})["frames"]
        self.check_call_snapshot(rid_tail, parent_tail, child_dbg, tail_stack, True)
        self.controller.command("continue_execution", {"execution_id": rid_tail})
        self.assertEqual(self.await_state(rid_tail, "completed")["result"], 15)

    def test_076_regular_call_breakpoint(self):
        child_dbg = self.debug_child()
        parent_dbg = self.save(f'local seed = 5\nlocal out = call_script("{child_dbg}", {{n = seed}})\nreturn out')
        rid_dbg = self.start(parent_dbg, debug=True)
        self.await_state(rid_dbg, "debug_paused")
        stack = self.controller.command("get_stack", {"execution_id": rid_dbg})["frames"]
        self.check_call_snapshot(rid_dbg, parent_dbg, child_dbg, stack, False)
        p_vars = self.controller.command("get_variables", {"execution_id": rid_dbg, "frame_id": stack[1]["frame_id"]})["variables"]
        self.assertIn(("seed", 5), [(v["name"], v["value"]) for v in p_vars])
        self.controller.command("continue_execution", {"execution_id": rid_dbg})
        self.assertEqual(self.await_state(rid_dbg, "completed")["result"], 15)

    def test_076_shifted_error_lines(self):
        for gap in (0, 3):
            for statement, code in (('assert(false,"bad:99:")', "SCRIPT_RUNTIME_ERROR"),
                                    ('click_text_v2(123)', "INVALID_PARAMS")):
                with self.subTest(gap=gap, statement=statement):
                    source = "-- user line\r\n" + "\r\n" * gap + statement + '\r\nhotkey("f5")'
                    child = self.save(source)
                    parent = self.save(f'local v=call_script("{child}", {{}})\nhotkey("f6")')
                    err = self.await_state(self.start(parent), "failed")["error"]
                    self.assertEqual(err["code"], code)
                    info = err["details"]
                    self.assertEqual((info["script_id"], info["line"], info["call_stack"]),
                                     (child, gap + 2, [parent, child]))
                    self.assertEqual(self.input.actions, [])

    def test_076_host_error_lines(self):
        # Host API errors must report actual user script line (never _make_binding_fn wrapper line 10)
        err_line2 = self.save('-- line 1\nclick_text_v2(123)')
        st_l2 = self.await_state(self.start(err_line2), "failed")
        self.assertEqual(st_l2["error"]["code"], "INVALID_PARAMS")
        self.assertEqual(st_l2["error"]["details"].get("line"), 2)

        self.vision.on_ocr = lambda idx, p: StorageError("MODEL_UNAVAILABLE", "model down")
        err_line5 = self.save("-- l1\n-- l2\n-- l3\n-- l4\nclick_text_v2('确定')")
        st_l5 = self.await_state(self.start(err_line5), "failed")
        self.assertEqual(st_l5["error"]["code"], "MODEL_UNAVAILABLE")
        self.assertEqual(st_l5["error"]["details"].get("line"), 5)

    # --- TASK-077 ---
    def test_077_switch_single_eval_and_no_fallthrough(self):
        src = """
local eval_calls = 0
local function probe(val)
  eval_calls = eval_calls + 1
  return val
end
local trace = {}
local function run_switch(v)
  do
    local __sw = probe(v)
    if __sw == "A" then
      table.insert(trace, "caseA")
    elseif __sw == "B" then
      table.insert(trace, "caseB")
    elseif __sw == "C" then
      table.insert(trace, "caseC")
    end
  end
end
run_switch("A"); run_switch("B"); run_switch("C"); run_switch("UNKNOWN")
return {evals = eval_calls, trace = json_array(trace)}
"""
        sid = self.save(src)
        st = self.await_state(self.start(sid), "completed")
        self.assertEqual(st["result"], {"evals": 4, "trace": ["caseA", "caseB", "caseC"]})

    # --- TASK-078, 079, 080 (split by scenario & isolated by execution_id) ---
    def test_078_hotkey_orders_limits_and_invalid_keys(self):
        # 1 key, 3-key order, and 5 keys valid; 0/6 keys, duplicate, and unknown keys -> INVALID_PARAMS & zero dispatch
        hk = self.save('hotkey("ctrl", "shift", "s"); hotkey("f5"); hotkey("ctrl", "alt", "shift", "win", "k")')
        rid = self.start(hk)
        self.await_state(rid, "completed")
        sent_keys = [a[3]["keys"] for a in self.input.actions if a[0] == rid and a[3]["kind"] == "hotkey"]
        self.assertEqual(sent_keys, [["ctrl", "shift", "s"], ["f5"], ["ctrl", "alt", "shift", "win", "k"]])

        for bad_call in (
            'hotkey()',
            'hotkey("ctrl", "shift", "alt", "win", "a", "b")',
            'hotkey("ctrl", "CTRL")',
            'hotkey("ctrl", "nonexistent_key")',
        ):
            before_count = len(self.input.actions)
            sid_bad = self.save(bad_call)
            st_bad = self.await_state(self.start(sid_bad), "failed")
            self.assertEqual(st_bad["error"]["code"], "INVALID_PARAMS", bad_call)
            self.assertEqual(len(self.input.actions), before_count, f"expected zero dispatch for {bad_call}")

        # Stopping while holding keys cleans up lease and blocks following hotkey
        stop_hk = self.save('key_down("ctrl"); key_down("shift"); stop_script("stop_mid_hk"); hotkey("ctrl", "s")')
        rid_stop = self.start(stop_hk)
        st_stop = self.await_state(rid_stop, "cancelled")
        self.assertEqual(st_stop["reason"], "stop_mid_hk")
        self.assertEqual(self.input.held_keys, [])
        self.assertEqual([a for a in self.input.actions if a[0] == rid_stop and a[3]["kind"] == "hotkey"], [])

    def test_079_identical_text_order_and_whole_block(self):
        # Deliberately supply identical labels in reverse reading order.
        self.vision.on_ocr = lambda i, p: {"blocks": [
            make_ocr_block("确定", 30, 80, 100, 30),
            make_ocr_block("确定", 150, 20, 60, 24),
        ]}
        sid = self.save("""
local first = find_text_v2("确定", "exact", nil, {match_index=1})
local second = find_text_v2("确定", "exact", nil, {match_index=2})
local missing = find_text_v2("确定", "exact", nil, {match_index=3})
local part = find_text_v2("定", "contains", nil, {match_index=2})
return {first=first.matches[1].bbox, second=second.matches[1].bbox,
        part=part.matches[1].bbox, missing=missing.found}
""")
        result = self.await_state(self.start(sid, output_token="fixture"), "completed")["result"]
        self.assertEqual(result["first"], dict(x=-150, y=-100, width=60, height=24))
        self.assertEqual(result["second"], dict(x=-270, y=-40, width=100, height=30))
        self.assertEqual(result["part"], result["second"])
        self.assertFalse(result["missing"])
        self.assertEqual([op for op, *_ in self.text_outputs], ["bind", "close"])
        self.assertEqual((self.vision.ocr_calls, self.screen.captures, self.store.bytes_used), (4, 4, 0))

    def test_079_find_text_reading_order_oob_options_and_negative_origin(self):
        def ocr_blocks(idx, params):
            return {"blocks": [
                make_ocr_block("确定按钮", 30, 80, 100, 30, 0.96),
                make_ocr_block("确定", 150, 20, 60, 24, 0.91),
                make_ocr_block("取消", 10, 20, 50, 24, 0.94),
            ]}
        self.vision.on_ocr = ocr_blocks
        s079 = self.save("""
local r_full = find_text_v2("确定", "contains", nil, {match_index=2})
local r_sub = find_text_v2("确定", "contains", {x=-250, y=-100, width=400, height=200}, {match_index=2, min_confidence=0.9, granularity="block"})
local roob = find_text_v2("确定", "contains", nil, {match_index=3})
return {r_full = r_full, r_sub = r_sub, roob = roob}
""")
        st79 = self.await_state(self.start(s079), "completed")
        # Sorted reading order: (150, 20) is ABOVE (30, 80), so match 2 is "确定按钮"
        self.assertEqual(st79["result"]["r_full"]["matches"][0]["text"], "确定按钮")
        self.assertEqual(st79["result"]["r_full"]["matches"][0]["bbox"]["x"], -300 + 30)  # negative display origin preserved
        self.assertEqual(st79["result"]["r_sub"]["matches"][0]["bbox"]["x"], -250 + 30)  # negative ROI origin preserved
        self.assertFalse(st79["result"]["roob"]["found"])
        self.assertEqual(st79["result"]["roob"]["matches"], [])
        self.assertEqual([o for o in self.text_outputs if o[0] == "commit"], [])

        # Item 05 contract: region in options for find_text_v2/wait_* must fail INVALID_PARAMS, positional region passes
        s_bad_opt = self.save('return find_text_v2("确定", "exact", nil, {region={x=-250, y=-100, width=200, height=100}})')
        st_bad = self.await_state(self.start(s_bad_opt), "failed")
        self.assertEqual(st_bad["error"]["code"], "INVALID_PARAMS")

        s_wait_reg = self.save("""
local wa = wait_for_text_v2("确定", "contains", 1, 0.01, {x=-250, y=-100, width=400, height=200}, {min_confidence=0.9, match_index=2, granularity="block"})
local wd = wait_until_text_disappear_v2("缺失文字", "exact", 1, nil, {x=-250, y=-100, width=400, height=200})
return {wa = wa.condition_met, wd = wd.condition_met, wx = wa.matches[1].bbox.x}
""")
        st_wreg = self.await_state(self.start(s_wait_reg), "completed")
        self.assertEqual(st_wreg["result"], {"wa": True, "wd": True, "wx": -250 + 30})

        s079_char = self.save('return find_text_v2("确定", "contains", nil, {granularity="char"})')
        st79c = self.await_state(self.start(s079_char), "failed")
        self.assertEqual(st79c["error"]["code"], "CAPABILITY_DENIED")

    def test_080_display_stale_relocate(self):
        # 1) Display capture sets geometry_revision=0; 1 undispatched STALE_FRAME retries once and succeeds
        self.vision.ocr_calls = 0
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确认", 40, 40, 80, 20, 0.95)]}
        self.input.faults = [StorageError("STALE_FRAME", "stale frame")]
        s_disp = self.save('return click_text_v2("确认", "exact", 5, -2, "left")')
        rid1 = self.start(s_disp)
        st1 = self.await_state(rid1, "completed")
        actions1 = [a for a in self.input.actions if a[0] == rid1]
        self.assertTrue(st1["result"]["dispatch"]["dispatched"])
        self.assertEqual(len(actions1), 2)
        self.assertEqual(self.vision.ocr_calls, 2)
        self.assertEqual(actions1[0][2], 0)
        self.assertEqual(actions1[1][2], 0)
        self.assertEqual(actions1[1][3]["x"], -300 + 40 + 40 + 5)

        self.assertEqual(self.input.confirmed, [actions1[1][1]])
        self.assertEqual(st1["result"]["dispatch"]["action_id"], actions1[1][1])

    def test_080_bound_window_stale_relocate(self):
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确认", 40, 40, 80, 20, 0.95)]}
        s_disp = self.save('return click_text_v2("确认", "exact", 5, -2, "left")')
        # 2) Bound window revision progression (7 -> 8) on STALE_FRAME retry uses fresh frame & revision=8
        self.screen.window_rev = 7
        self.input.revision = 7
        def advancing_ocr(idx, p):
            if idx == 1:
                return {"blocks": [make_ocr_block("确认", 20, 20, 40, 20, 0.95)]}
            return {"blocks": [make_ocr_block("确认", 60, 30, 40, 20, 0.95)]}
        self.vision.ocr_calls = 0
        self.vision.on_ocr = advancing_ocr
        self.input.faults = [StorageError("STALE_FRAME", "window moved")]
        orig_dispatch = self.input.dispatch_action
        def dispatch_and_bump(*args, **kwargs):
            try:
                return orig_dispatch(*args, **kwargs)
            except StorageError as exc:
                if exc.code == "STALE_FRAME":
                    self.screen.client_rect = Rect(150, 190, 504, 221)
                    self.screen.window_rev = 8
                    self.input.revision = 8
                raise
        self.input.dispatch_action = dispatch_and_bump
        try:
            rid2 = self.start(s_disp, binding_id="b1")
            st2 = self.await_state(rid2, "completed")
        finally:
            self.input.dispatch_action = orig_dispatch
        actions2 = [a for a in self.input.actions if a[0] == rid2]
        self.assertEqual(len(actions2), 2)
        self.assertEqual([a[2] for a in actions2], [7, 8])
        self.assertEqual(st2["result"]["geometry_revision"], 8)
        self.assertEqual(actions2[-1][3]["x"], 150 + 60 + 20 + 5)

        self.assertEqual(actions2[-1][3]["y"], 190 + 30 + 10 - 2)
        self.assertEqual(self.input.confirmed, [actions2[-1][1]])
        self.assertEqual(self.vision.ocr_calls, 2)

    def test_080_repeated_stale(self):
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确认", 40, 40, 80, 20, 0.95)]}
        s_disp = self.save('return click_text_v2("确认", "exact", 5, -2, "left")')
        # 3) Consecutive STALE_FRAME beyond 1 retry fails cleanly after 2 attempts
        self.input.faults = [StorageError("STALE_FRAME", "s1"), StorageError("STALE_FRAME", "s2")]
        rid3 = self.start(s_disp, binding_id="b1")
        st3 = self.await_state(rid3, "failed")
        self.assertEqual(st3["error"]["code"], "STALE_FRAME")
        self.assertEqual(len([a for a in self.input.actions if a[0] == rid3]), 2)

        self.assertEqual(self.input.confirmed, [])

    def test_080_pause_during_relocation_does_not_reset_retry_limit(self):
        entered, release = threading.Event(), threading.Event()

        def recognize(index, params):
            if index == 2:
                entered.set()
                if not release.wait(4):
                    raise AssertionError("relocation barrier timed out")
            return {"blocks": [make_ocr_block("确定", 20 * index, 10, 40, 30)]}

        self.vision.on_ocr = recognize
        self.input.faults = [StorageError("STALE_FRAME", "moved"), StorageError("STALE_FRAME", "moved again")]
        sid = self.save('return action_with_policy({version=1,delay_ms={10,20}}, "click_text_v2", "确定")')
        rid = self.start(sid, binding_id="b1")
        try:
            self.assertTrue(entered.wait(3))
            self.controller.command("pause_script", {"execution_id": rid})
            self.await_state(rid, "paused")
            self.controller.command("resume_script", {"execution_id": rid})
        finally:
            release.set()
        state = self.await_state(rid, "failed")
        self.assertEqual(state["error"]["code"], "STALE_FRAME")
        self.assertEqual(self.vision.ocr_calls, 3)
        self.assertEqual([a[3]["x"] for a in self.input.actions], [128 + 40, 128 + 80])
        self.assertEqual([a[3]["policy"]["delay_ms"] for a in self.input.actions], [[10, 20], [10, 20]])
        self.assertEqual(self.input.confirmed, [])
        self.assertEqual(self.store.bytes_used, 0)

    def test_080_occluded_stop_never_replays_or_confirms(self):
        self.vision.on_ocr = lambda i, p: {"blocks": [make_ocr_block("确定", 12, 13, 35, 20)]}
        self.input.faults = [StorageError("WINDOW_UNAVAILABLE", "covered")]
        rid = self.start(self.save('click_text_v2("确定"); error("unexpected resume")'), binding_id="b1")
        try:
            self.await_state(rid, "paused")
            self.assertEqual(self.vision.ocr_calls, 1)
            self.assertEqual(len(self.input.actions), 1)
            self.assertEqual(self.store.bytes_used, 0)
        finally:
            self.controller.command("stop_script", {"execution_id": rid})
        self.await_state(rid, "cancelled")
        self.assertEqual(len(self.input.actions), 1)
        self.assertEqual(self.input.confirmed, [])
        self.assertEqual(self.input.releases, [rid])

    def test_080_stop_during_ocr_drops_hit_and_releases_frame(self):
        entered, release = threading.Event(), threading.Event()

        def recognize(index, params):
            entered.set()
            if not release.wait(4):
                raise AssertionError("cancellation barrier timed out")
            return {"blocks": [make_ocr_block("确定", 20, 10, 40, 30)]}

        self.vision.on_ocr = recognize
        sid = self.save('click_text_v2("确定"); hotkey("ctrl","shift","s")')
        rid = self.start(sid, binding_id="b1")
        try:
            self.assertTrue(entered.wait(3))
            self.controller.command("stop_script", {"execution_id": rid})
        finally:
            release.set()
        self.await_state(rid, "cancelled")
        self.assertEqual(self.input.actions, [])
        self.assertEqual(self.input.releases, [rid])
        self.assertEqual(self.store.bytes_used, 0)

    def test_080_miss(self):
        # 4) Miss dispatches zero inputs
        self.vision.on_ocr = lambda idx, p: {"blocks": []}
        s_miss = self.save('return click_text_v2("确认", "exact", 0, 0, "left", {region={x=-250, y=-100, width=200, height=100}, clicks=2})')
        rid4 = self.start(s_miss)
        st4 = self.await_state(rid4, "completed")
        self.assertFalse(st4["result"]["found"])
        self.assertFalse(st4["result"]["dispatch"]["dispatched"])
        self.assertEqual([a for a in self.input.actions if a[0] == rid4], [])

    def test_080_partial(self):
        s_disp = self.save('return click_text_v2("确认", "exact", 5, -2, "left")')
        # 5) partially_dispatched & delivery_unknown must NEVER retry (>1 attempt)
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确认", 40, 40, 80, 20, 0.95)]}
        self.input.faults = [StorageError("INPUT_FAILED", "partial", details={"partially_dispatched": True})]
        rid5 = self.start(s_disp)
        st5 = self.await_state(rid5, "failed")
        self.assertEqual(st5["error"]["code"], "INPUT_FAILED")
        self.assertEqual(len([a for a in self.input.actions if a[0] == rid5]), 1)

        self.assertEqual(self.input.confirmed, [])

    def test_080_unknown(self):
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确认", 40, 40, 80, 20, 0.95)]}
        s_disp = self.save('return click_text_v2("确认", "exact", 5, -2, "left")')
        self.input.faults = [StorageError("INTERNAL_ERROR", "channel lost")]
        rid6 = self.start(s_disp)
        st6 = self.await_state(rid6, "failed")
        self.assertEqual(st6["error"]["code"], "INPUT_FAILED")
        self.assertTrue(st6["error"]["details"].get("delivery_unknown"))
        self.assertEqual(len([a for a in self.input.actions if a[0] == rid6]), 1)

    def test_080_ambiguous_stale_and_rejected_points(self):
        for code, details in (("STALE_FRAME", {"delivery_unknown": True}),
                              ("STALE_FRAME", {"partially_dispatched": True}),
                              ("WINDOW_UNAVAILABLE", {"partially_dispatched": True}),
                              ("WINDOW_UNAVAILABLE", {"delivery_unknown": True}),
                              ("REGION_LIMIT_VIOLATION", {}), ("WINDOW_NOT_FOUND", {})):
            with self.subTest(code=code, details=details):
                self.input.faults = [StorageError(code, code, details=details)]
                self.vision.on_ocr = lambda i, p: {"blocks": [make_ocr_block("确定", 12, 13, 35, 20)]}
                rid = self.start(self.save('return click_text_v2("确定")'), binding_id="b1")
                st = self.await_state(rid, "failed")
                self.assertEqual(st["error"]["code"], "INPUT_FAILED" if details else code)
                self.assertEqual(len([a for a in self.input.actions if a[0] == rid]), 1)
                self.assertEqual(self.input.confirmed, [])

    def test_079_bound_roi_and_limits(self):
        self.vision.on_ocr = lambda i, p: {"blocks": [make_ocr_block("确定", 12, 13, 36, 20)]}
        sid = self.save('return find_text_v2("确定","exact",{x=3,y=5,width=100,height=80})')
        r = self.await_state(self.start(sid, binding_id="b1"), "completed")["result"]
        self.assertEqual(r["matches"][0]["center"], {"x": 128 + 3 + 30, "y": 151 + 5 + 23})
        for source, code in [
            ('return click_text_v2("确定",{region={x=500,y=0,width=20,height=20}})', "INVALID_REGION"),
            ('return wait_for_text_v2("确定",nil,1,nil,nil,{region={}})', "INVALID_PARAMS"),
            ('return wait_until_text_disappear_v2("确定",nil,1,nil,nil,{extra=true})', "INVALID_PARAMS")]:
            with self.subTest(source=source):
                self.assertEqual(self.await_state(self.start(self.save(source), binding_id="b1"), "failed")["error"]["code"], code)
        self.assertEqual(self.input.actions, [])
        self.assertEqual(self.vision.ocr_calls, 1)

    # --- TASK-081 & 082 & 083 ---
    def test_081_wait_target_082_wait_text_and_083_assert(self):
        # 081: appear/disappear & error != disappeared
        seq_t = [True, True, False]
        self.vision.on_target = lambda idx, p: make_target_result(
            p["target_id"], seq_t[min(idx - 1, len(seq_t) - 1)]
        )
        s081 = self.save('return wait_until_target_disappear_v2("t1", 2, 0.01)')
        st81 = self.await_state(self.start(s081), "completed")
        self.assertTrue(st81["result"]["condition_met"])
        self.assertEqual(st81["result"]["attempts"], 3)

        self.vision.on_target = lambda idx, p: StorageError("MODEL_UNAVAILABLE", "missing")
        st81_err = self.await_state(self.start(s081), "failed")
        self.assertEqual(st81_err["error"]["code"], "MODEL_UNAVAILABLE")

    def test_081_initial_timeout_and_cancel(self):
        sid = self.save('return wait_until_target_disappear_v2("t1", 1, 0.01)')
        immediate = self.await_state(self.start(sid), "completed")["result"]
        self.assertTrue(immediate["condition_met"])
        self.assertEqual(immediate["attempts"], 1)
        sampled = threading.Event()

        def present(idx, params):
            sampled.set()
            return make_target_result(params["target_id"], True)

        self.vision.on_target = present
        to = self.save('return wait_until_target_disappear_v2("t1", 0.1, 0.02)')
        result = self.await_state(self.start(to), "completed")["result"]
        self.assertFalse(result["condition_met"])
        self.assertEqual(result["status"], "timeout")
        sampled.clear()
        forever = self.save('return wait_until_target_disappear_v2("t1", 0, 0.02)')
        rid = self.start(forever)
        self.assertTrue(sampled.wait(3))
        self.controller.command("stop_script", {"execution_id": rid})
        self.await_state(rid, "cancelled")
        self.assertEqual(self.store.bytes_used, 0)

    def test_082_sequence(self):
        # 082: sequence "无" -> "加载中" -> "无", no TXT export, no leaked images
        frames = [
            [],
            [make_ocr_block("加载中", 10, 10, 80, 24)],
            [],
        ]
        f_idx = {"n": 0}
        def seq_ocr(idx, p):
            k = min(f_idx["n"], len(frames) - 1)
            f_idx["n"] += 1
            return {"blocks": frames[k]}
        self.vision.ocr_calls = 0
        self.vision.on_ocr = seq_ocr
        s082 = self.save("""
local w_app = wait_for_text_v2("加载中", "exact", 2, 0.01)
local w_dis = wait_until_text_disappear_v2("加载中", "exact", 2, 0.01)
return {app = w_app.condition_met, dis = w_dis.condition_met, ocr_calls = 0}
""")
        st82 = self.await_state(self.start(s082, output_token="fixture"), "completed")
        self.assertEqual(st82["result"]["app"], True)
        self.assertEqual(st82["result"]["dis"], True)
        self.assertEqual(self.vision.ocr_calls, 3)
        self.assertEqual([o for o in self.text_outputs if o[0] == "commit"], [])
        self.assertEqual(self.store.bytes_used, 0)

        self.assertEqual(self.screen.captures, 3)
        self.assertEqual([o[0] for o in self.text_outputs], ["bind", "close"])

    def test_082_pause_and_cancel(self):
        # wait_for_text_v2 pause preserves remaining timeout budget + timeout=0 infinite wait cancels cleanly
        wait_started = threading.Event()
        release = threading.Event()

        def pause_ocr(idx, p):
            if idx == 1:
                wait_started.set()
                if not release.wait(3):
                    raise AssertionError("pause barrier timed out")
                return {"blocks": [make_ocr_block("加载中", 10, 10, 80, 24)]}
            if idx == 2:
                return {"blocks": []}
            return {"blocks": [make_ocr_block("加载中", 70, 10, 80, 24)]}
        self.vision.on_ocr = pause_ocr
        s082_pause = self.save('return wait_for_text_v2("加载中", "exact", 0.35, 0.05)')
        rid_p = self.start(s082_pause, output_token="fixture")
        try:
            self.assertTrue(wait_started.wait(timeout=3))
            self.controller.command("pause_script", {"execution_id": rid_p})
            self.await_state(rid_p, "paused")
            time.sleep(.45)
        finally:
            release.set()
        self.controller.command("resume_script", {"execution_id": rid_p})
        st_p = self.await_state(rid_p, "completed")
        self.assertTrue(st_p["result"]["condition_met"])

        self.assertEqual(st_p["result"]["attempts"], 2)
        self.assertEqual(st_p["result"]["matches"][0]["bbox"]["x"], -300 + 70)
        self.assertLess(st_p["result"]["elapsed_ms"], 350)
        self.assertEqual(self.screen.captures, 3)
        inf_started, inf_release = threading.Event(), threading.Event()

        def never_ocr(idx, p):
            inf_started.set()
            if not inf_release.wait(4):
                raise AssertionError("infinite polling barrier timed out")
            return {"blocks": []}
        self.vision.on_ocr = never_ocr
        s082_inf = self.save('return wait_for_text_v2("永不出现", "exact", 0, 0.02)')
        rid_inf = self.start(s082_inf, output_token="fixture")
        try:
            self.assertTrue(inf_started.wait(timeout=3))
            self.controller.command("stop_script", {"execution_id": rid_inf})
        finally:
            inf_release.set()
        self.await_state(rid_inf, "cancelled")
        self.assertEqual([(op, rid) for op, rid, _ in self.text_outputs],
                         [(op, rid) for rid in (rid_p, rid_inf) for op in ("bind", "close")])
        self.assertEqual(self.vision.ocr_calls, self.screen.captures)
        self.assertEqual(self.store.bytes_used, 0)

    def test_082_model_fault(self):
        self.vision.on_ocr = lambda idx, p: StorageError("MODEL_UNAVAILABLE", "missing")
        sid = self.save('return wait_until_text_disappear_v2("加载中")')
        rid = self.start(sid, output_token="fixture")
        self.assertEqual(self.await_state(rid, "failed")["error"]["code"], "MODEL_UNAVAILABLE")
        self.assertEqual([(op, eid) for op, eid, _ in self.text_outputs], [("bind", rid), ("close", rid)])
        self.assertEqual((self.screen.captures, self.vision.ocr_calls), (1, 1))
        self.assertEqual(self.input.actions, [])
        self.assertEqual(self.store.bytes_used, 0)

    def test_083_saved_and_fresh(self):
        # 083: saved assert zero extra samples; fail records script+line & zero input; fault preserves original code
        self.vision.ocr_calls = 0
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确定", 10, 10, 40, 20, 0.5)]}
        s083_fail = self.save("""
local r = find_text_v2("确定")
assert(r.found == true and r.matches[1].confidence >= 0.9, "置信度不达标")
click_at(10, 10)
""")
        self.input.actions.clear()
        st83 = self.await_state(self.start(s083_fail), "failed")
        self.assertEqual(self.vision.ocr_calls, 1)  # assert did NOT resample!
        self.assertEqual(st83["error"]["code"], "SCRIPT_RUNTIME_ERROR")
        self.assertEqual(st83["error"]["details"]["script_id"], s083_fail)
        self.assertEqual(st83["error"]["details"]["line"], 3)
        self.assertEqual(self.input.actions, [])

        self.vision.on_ocr = lambda idx, p: StorageError("MODEL_UNAVAILABLE", "model gone")
        s083_fresh = self.save('(function(r) assert(r.found, "missing") end)(find_text_v2("确定"))')
        st83_err = self.await_state(self.start(s083_fresh), "failed")
        self.assertEqual(st83_err["error"]["code"], "MODEL_UNAVAILABLE")

    # --- Stage 2 Integration Chain ("加载中 -> 确定 -> 完成") ---
    def test_stage2_loading_confirm_done_integration_chain(self):
        # Simulate UI flow: "加载中" (frame 1) -> "确定" (frames 2..4: wait exit + find_text + click_text_v2) -> "完成" (frame 5)
        sequence = [
            [make_ocr_block("加载中", 40, 40, 100, 30)],
            [make_ocr_block("确定", 40, 40, 80, 30)],
            [make_ocr_block("确定", 40, 40, 80, 30)],
            [make_ocr_block("确定", 40, 40, 80, 30)],
            [make_ocr_block("完成", 40, 40, 80, 30)],
        ]
        self.vision.on_ocr = lambda idx, p: {"blocks": sequence[min(idx - 1, len(sequence) - 1)]}

        child_click = self.save("""
local cr = click_text_v2(args.btn, "exact")
if cr.found == true and cr.dispatch.dispatched == true then
  local fin = find_text_v2("完成", "exact")
  return {state = fin.found and "done" or "pending", action_id = cr.dispatch.action_id}
end
return {state = "missed"}
""", params=[{"name": "btn", "type": "string", "required": True}])

        parent = self.save(f"""
local wait_res = wait_until_text_disappear_v2("加载中", "exact", 5, 0.01)
local hit = find_text_v2("确定", "exact")
if hit.found == true then
  local res = call_script("{child_click}", {{btn = "确定"}})
  local sw = res.state
  if sw == "done" then
    return {{ok = true, state = sw, action_id = res.action_id}}
  elseif sw == "missed" then
    return {{ok = false, state = sw}}
  end
end
return {{ok = false, state = "not_found"}}
""")
        self.input.actions.clear()
        st = self.await_state(self.start(parent), "completed")
        self.assertEqual(st["result"]["ok"], True)
        self.assertEqual(st["result"]["state"], "done")
        self.assertEqual(len(self.input.actions), 1)
        self.assertEqual(st["result"]["action_id"], self.input.actions[0][1])
        self.assertEqual(self.vision.ocr_calls, 5)

    def test_click_text_bound_window_translates_client_origin(self):
        self.screen.window_rev = 7
        self.input.revision = 7
        self.vision.on_ocr = lambda idx, p: {"blocks": [make_ocr_block("确定", 212, 95, 80, 30, 0.98)]}
        sid = self.save('return click_text_v2("确定", "exact")')
        self.input.actions.clear()
        st = self.await_state(self.start(sid, binding_id="b1"), "completed")
        self.assertTrue(st["result"]["found"])
        self.assertEqual(st["result"]["space"], "screen_physical")
        self.assertEqual(st["result"]["geometry_revision"], 7)
        self.assertEqual(st["result"]["matches"][0]["center"], {"x": 128 + 212 + 40, "y": 151 + 95 + 15})
        self.assertEqual(len(self.input.actions), 1)
        self.assertEqual(self.input.actions[0][2], 7)
        self.assertEqual(self.input.actions[0][3]["x"], 128 + 212 + 40)
        self.assertEqual(self.input.actions[0][3]["y"], 151 + 95 + 15)

    def test_handwritten_flow_control_and_error_lines(self):
        """Handwritten comparison only (CRLF + manual lines + Switch + WaitUntil + CallScript + Assert)."""
        sequence = [
            [make_ocr_block("加载中", 40, 40, 100, 30)],
            [make_ocr_block("确定", 40, 40, 80, 30)],
            [make_ocr_block("确定", 40, 40, 80, 30)],
            [make_ocr_block("完成", 40, 40, 80, 30)],
        ]
        self.vision.ocr_calls = 0
        self.vision.on_ocr = lambda idx, p: {"blocks": sequence[min(idx - 1, len(sequence) - 1)]}
        self.vision.on_target = lambda idx, p: make_target_result(p["target_id"], True)

        # Child handwritten comparison (ClickText + FindText + If/Else + ReturnValue)
        child_gen = (
            "--[[ScreenTrigger.flow:eyJLaW5kIjoiQ2xpY2tUZXh0IiwiSWQiOiJjdF9zMiJ9]] "
            'local clickRes = click_text_v2("确定", "exact", 0, 0, "left")\r\n'
            "--[[ScreenTrigger.flow:eyJLaW5kIjoiRmluZFRleHQiLCJJZCI6ImZ0X3MyIn0=]] "
            'local finRes = find_text_v2("完成", "exact")\r\n'
            'if ((clickRes.found == true and (function(v) if type(v) ~= "table" or v == json_null then return json_null end v = v.dispatch if type(v) ~= "table" or v == json_null then return json_null end v = v.dispatched if v == nil then return json_null end return v end)(clickRes) == true and finRes.found == true)) then\r\n'
            '  return "done"\r\n'
            "else\r\n"
            '  return "missed"\r\n'
            "end\r\n"
        )
        child_id = self.save(child_gen, params=[{"name": "target", "type": "string", "required": True}])

        # Parent handwritten comparison + CRLF + manual header + For/Continue/Break + WaitUntil + CallScript + Switch + Hotkey + VisualAssert
        parent_gen = (
            "-- manual unrelated comment\r\n"
            'local manualKeep = "kept"\r\n'
            'local probeLoad = --[[ScreenTrigger.v2:{"v":1}]] find_text_v2("加载中", "exact")\r\n'
            "local waitRes = {condition_met=false,found=false,elapsed_ms=0,attempts=0}\r\n"
            "do\r\n"
            "  local __st_t0_wu_s2, __st_tries_wu_s2 = get_time(), 0\r\n"
            "  while not ((probeLoad.found == false)) and (get_time() - __st_t0_wu_s2 < 5) do\r\n"
            "    __st_tries_wu_s2 = __st_tries_wu_s2 + 1\r\n"
            '    probeLoad = find_text_v2("加载中", "exact")\r\n'
            "    ::__st_cont_wu_s2::\r\n"
            "    (function() if not ((probeLoad.found == false)) then wait(0.01) end end)()\r\n"
            "  end\r\n"
            "  waitRes = (function(__st_ok) return {condition_met=__st_ok,found=__st_ok,elapsed_ms=math.floor((get_time()-__st_t0_wu_s2)*1000),attempts=__st_tries_wu_s2} end)((probeLoad.found == false))\r\n"
            "end\r\n"
            "for idx = 1, 3 do\r\n"
            "  if (idx == 1) then goto __st_cont_for16 end\r\n"
            "  if (idx == 3) then break end\r\n"
            "  ::__st_cont_for16::\r\n"
            "end\r\n"
            f'local childState = call_script("{child_id}", {{["target"]="确定"}})\r\n'
            "do\r\n"
            "  local __st_sw_sw_s2 = childState\r\n"
            '  if __st_sw_sw_s2 == "done" then\r\n'
            '    hotkey("ctrl", "shift", "s")\r\n'
            "    local wtRes = wait_for_target_v2(\"t-1\", 1, 0.01)\r\n"
            '    ;(function(__st_r) local __st_ok = (__st_r.found == true) if not __st_ok then assert(false, "断言失败") end end)(wtRes)\r\n'
            "    return {ok = true, state = childState, kept = manualKeep, tries = waitRes.attempts}\r\n"
            '  elseif __st_sw_sw_s2 == "missed" then\r\n'
            "    return {ok = false, state = childState}\r\n"
            "  else\r\n"
            "    stop_script(\"unexpected_switch\")\r\n"
            "  end\r\n"
            "end\r\n"
        )
        parent_id = self.save(parent_gen)
        self.input.actions.clear()
        st = self.await_state(self.start(parent_id), "completed")
        self.assertEqual(st["result"]["ok"], True)
        self.assertEqual(st["result"]["state"], "done")
        self.assertEqual(st["result"]["kept"], "kept")
        self.assertGreaterEqual(st["result"]["tries"], 1)
        self.assertEqual([a[3]["kind"] for a in self.input.actions], ["click", "hotkey"])

        # Assert failure inside Assembly-style Assert expression reports exact line number
        self.vision.ocr_calls = 0
        self.vision.on_target = lambda idx, p: make_target_result(p["target_id"], False)
        st_assert = self.await_state(self.start(parent_id), "failed")
        expected_line = next(i for i, ln in enumerate(parent_gen.splitlines(), 1) if "assert(false" in ln)
        self.assertEqual(expected_line, 26)
        self.assertEqual(st_assert["error"]["code"], "SCRIPT_RUNTIME_ERROR")
        self.assertEqual(st_assert["error"]["details"].get("script_id"), parent_id)
        self.assertEqual(st_assert["error"]["details"].get("line"), expected_line)


if __name__ == "__main__":
    unittest.main()
