"""Integration regressions for real Lua VMs, catalog generations and concurrent root control."""
import tempfile
import json
import time
import unittest
from typing import Any
from pathlib import Path
from unittest.mock import Mock, patch
from backend import startup_timing

from backend.capture.ports import RawImage
from backend.capture.service import CaptureService
from backend.capture.window_capture import NullWindowProvider
from backend.image.store import SessionImageStore
from backend.main import SidecarArgs, build_catalog_services
from backend.script.controller import ExecutionController, TERMINAL
from backend.storage.errors import StorageError
from backend.types.region import DisplayInfo, Rect, validate_region


class Input:
    def __init__(self):
        self.leases, self.actions, self.releases = {}, [], []
        self.faults = []

    def acquire_lease(self, execution_id, context):
        if context["region"] is not None:
            validate_region(context["region"])
        self.leases[execution_id] = context
        return "lease-" + execution_id

    def release_lease(self, execution_id):
        self.releases.append(execution_id)

    def dispatch_action(self, execution_id, lease, action_id, revision, action, *, remaining_ms=None):
        assert lease == "lease-" + execution_id
        self.actions.append((execution_id, action_id, revision, action))
        if self.faults:
            raise self.faults.pop(0)
        return True

    def query_pointer(self):
        return {"x": 120, "y": 85}


class Screen:
    name = "runtime"

    def list_displays(self):
        return [DisplayInfo("d", Rect(100, 80, 40, 30), 1, True)]

    def capture_bgr(self, x, y, width, height, cancel):
        cancel.throw_if_cancelled()
        return RawImage(width, height, bytes([7, 11, 13]) * width * height)


class ExecutionRuntime(unittest.TestCase):
    def setUp(self):
        try:
            import lupa.lua54
        except ImportError:
            self.skipTest("requires Lua 5.4")
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.store = SessionImageStore("runtime")
        self.boot = SidecarArgs("runtime", data_dir=tmp.name)
        _, self.targets, self.scripts = build_catalog_services(self.boot, self.store)
        self.input, self.events = Input(), []
        self.capture = CaptureService(Screen(), Screen(), NullWindowProvider(), self.store)
        self.vision = Mock()
        self.controller = ExecutionController(self.scripts, self.capture, self.vision, self.input,
            dict, lambda n, p: self.events.append((n, p)), lambda hz, ms: None)
        self.scripts.repository.attach_reference_port(self.controller.referenced)
        self.addCleanup(self.cleanup_roots)

    def cleanup_roots(self):
        self.controller.stop_all()
        with self.controller.changed:
            self.assertTrue(self.controller.changed.wait_for(lambda: not self.controller.roots, timeout=3))

    def save(self, source, params=None):
        return self.scripts.save_script(str(time.monotonic_ns()), source, params or [])["id"]

    def start(self, script, **params):
        return self.controller.execute(dict(script_id=script, display_id="d", **params))["execution_id"]

    def await_state(self, root_id, status=None, timeout=5):
        with self.controller.changed:
            def wait():
                state = self.controller.command("get_script_state", dict(execution_id=root_id))["state"]
                return state if (state["status"] in TERMINAL or state["status"] == status) else None
            state = self.controller.changed.wait_for(wait, timeout=timeout)
            if state is None:
                self.fail(f"执行未返回状态 {root_id}")
            if status:
                self.assertEqual(state["status"], status, state)
            return state

    def test_opted_in_first_statement_records_the_real_session_and_scalar_result(self):
        assert self.boot.data_dir is not None
        folder = Path(self.boot.data_dir) / "diagnostics"
        folder.mkdir()
        log = folder / "startup-timing.jsonl"
        with startup_timing.session(self.boot.data_dir, "runtime"):
            self.assertFalse(startup_timing.enabled())
        self.assertFalse(log.exists())
        (folder / "startup-timing.enabled").touch()
        script = self.save("log('ST-040/first'); return 40")
        with startup_timing.session(self.boot.data_dir, "runtime"):
            execution = self.controller.command("execute_script", dict(script_id=script, display_id="d"))["execution_id"]
            self.assertEqual(self.await_state(execution, "completed")["result"], 40)
        raw = log.read_bytes()
        rows = [json.loads(line) for line in raw.splitlines()]
        self.assertEqual([r["event"] for r in rows], ["execute_accepted", "lua_first_statement", "script_finished"])
        self.assertEqual([r["qpc_ns"] for r in rows], sorted(r["qpc_ns"] for r in rows))
        self.assertTrue(all((r["session_id"], r["script_id"], r["execution_id"]) == ("runtime", script, execution) for r in rows))
        self.assertEqual((rows[-1]["status"], rows[-1]["result"]), ("completed", 40))
        with startup_timing.session(self.boot.data_dir, "runtime"):
            self.assertFalse(startup_timing.enabled())
        self.assertEqual(log.read_bytes(), raw)

    def test_ocr_timing_joins_lua_request_and_return_to_the_submitted_work(self):
        assert self.boot.data_dir is not None
        folder = Path(self.boot.data_dir) / "diagnostics"
        folder.mkdir()
        (folder / "startup-timing.enabled").touch()
        self.vision.run_sync.return_value = {"blocks": [{"text":"开始", "polygon":[{"x":0,"y":0}]}]}
        script = self.save("local b=ocr(nil,nil,'test'); local t=b[1].text; log('ST-040/ocr:'..t); return t")
        with startup_timing.session(self.boot.data_dir, "runtime"):
            execution = self.controller.command("execute_script", dict(script_id=script, display_id="d"))["execution_id"]
            self.assertEqual(self.await_state(execution, "completed")["result"], "开始")
        rows = [json.loads(line) for line in (folder / "startup-timing.jsonl").read_bytes().splitlines()]
        samples = [row for row in rows if row.get("operation_id")]
        self.assertEqual([r["event"] for r in samples], ["lua_ocr_request", "ocr_submitted", "ocr_result", "lua_ocr_return"])
        self.assertEqual(len({r["operation_id"] for r in samples}), 1)
        self.assertTrue(all(r["execution_id"] == execution for r in samples))
        self.assertEqual(samples[-1]["actual_text"], "开始")
        self.assertEqual([r["qpc_ns"] for r in samples], sorted(r["qpc_ns"] for r in samples))

    def test_explicit_region_reaches_the_lease_with_only_its_own_anchor(self):
        region = dict(space="screen_physical", display_id="d", x=105, y=85, width=20, height=12)
        script = self.save("return 42")
        for allow_exit in (False, True):
            with self.subTest(allow_exit=allow_exit):
                execution = self.start(script, region=region, allow_exit=allow_exit)
                result = self.await_state(execution, "completed")
                self.assertEqual(result["result"], 42)
                self.assertEqual(self.input.leases[execution]["region"], region)
                self.assertEqual(self.input.leases[execution]["allow_exit"], allow_exit)

    def test_data_tools_in_isolated_vms(self):
        writer = self.save("""
            local item,found=parse_json_v2('{"中":[false,0,null,[]]}','["中"]')
            assert(found and item[3]==json_null and os==nil)
            variable_v2("session","shared","set",item,0)
            item[1]=true
            return variable_v2("persistent","shared","set","saved",0).revision
        """)
        self.assertEqual(self.await_state(self.start(writer), "completed")["result"], 1)
        worker = self.save("""
            local v = variable_v2
            local copy=v("session","shared","read").value
            copy[1]=true
            for i=1,100 do v("session","count","add",1) end
            return v("execution","count","add",1).value
        """)
        with self.controller.changed:
            a, b = self.start(worker), self.start(worker)
            self.assertNotEqual(a, b)
            self.assertEqual(set(self.controller.roots), {a, b})
        for execution in (a, b):
            self.assertEqual(self.await_state(execution, "completed")["result"], 1)
        reader = self.save("""
            local v=variable_v2
            local ok,err=pcall(v,"session","shared","set",false,0)
            assert(not ok and err.code=="CONFLICT" and err.details.revision==1)
            local n=7
            local parsed=pcall(function() n=parse_json_v2('{"k":0,"k":1}') end)
            return {v("session","count","read").value,v("session","shared","read").value,
                    v("persistent","shared","read").value,ok,parsed,n}
        """)
        self.assertEqual(self.await_state(self.start(reader), "completed")["result"],
                         [200, [False, 0, None, []], "saved", False, False, 7])

    def test_shared_variables_child_vm_and_execution_boundary(self):
        child = self.save("""
            assert(parentOnly == nil and privateValue == nil)
            local state = variable_v2("execution","record","read")
            assert(state.value.nested[1] == false)
            state.value.nested[1] = true
            local ok,err = pcall(variable_v2,"session","resource","set",{ref={lease_id="x"}},0)
            assert(not ok and err.code == "INVALID_PARAMS")
            return variable_v2("execution","count","add",1).value
        """)
        parent = self.save("""
            local privateValue = 7
            parentOnly = "parent"
            local v = variable_v2
            local item = {nested={false,0,json_null}}
            local saved = v("execution","record","set",item,0)
            item.nested[1] = true
            saved.value.nested[1] = true
            assert(call_script("%s") == 1)
            assert(v("execution","record","read").value.nested[1] == false)
            assert(not v("session","resource","read").present)
            return {privateValue,v("execution","count","add",1).value,
                    execution_counter_v2("count","add",1,false)}
        """ % child)
        for _ in range(2):
            self.assertEqual(self.await_state(self.start(parent), "completed")["result"], [7, 2, 1])

    def test_wall_clock_changes_do_not_drive_wait(self):
        script = self.save("""
            local t=get_time()
            local a=wall_time_v2("utc","s")
            wait(0.05)
            return {wall_time_v2("utc","s")-a,get_time()-t}
        """)
        with patch("backend.script.api.data_tools.time", time_ns=Mock(side_effect=[10**12, 0])):
            delta, elapsed = self.await_state(self.start(script), "completed")["result"]
        self.assertEqual(delta, -1000)
        self.assertGreaterEqual(elapsed, .04)
        self.assertLess(elapsed, 2)

    def test_variable_counters_by_root_iteration_and_child(self):
        child = self.save('return {execution_counter_v2("runs","add",1,false),'
                          'execution_counter_v2("children","add",1,true)}')
        parent = self.save(f'''
            local c = execution_counter_v2
            c("runs","init",0,false)
            local runs = c("runs","add",1,false)
            if runs%2 == 0 then c("fail","add",1,false) end
            wait(0.02)
            return {{runs,c("fail","read",0,false),call_script({json.dumps(child)})}}
        ''')
        # Hold the start gate until both distinct roots and the duplicate request are registered.
        with self.controller.changed:
            first = self.start(parent, mode="count", iterations=5, client_run_id="count-1")
            self.assertEqual(first, self.start(parent, mode="count", iterations=5, client_run_id="count-1"))
            second = self.start(parent, mode="count", iterations=3)
            self.assertNotEqual(first, second)
            self.assertEqual(set(self.controller.roots), {first, second})
        for root, n in [(first, 5), (second, 3)]:
            self.assertEqual(self.await_state(root, "completed")["result"], [n, n//2, [n, n]])
        self.assertEqual(self.await_state(self.start(parent), "completed")["result"], [1, 0, [1, 1]])

    def test_variable_regex_stop_reaps_worker_and_clears_counters(self):
        import multiprocessing
        from unittest.mock import patch
        from backend.script.api import variables

        started = []
        def track(**kwargs):
            worker = original(**kwargs)
            started.append(worker)
            return worker

        original = variables.WorkerProcess
        script = self.save('execution_counter_v2("runs","add",1,false); '
                           'regex_extract_v2(string.rep("a",2000).."!","(a+)+$",0,"first"); click()')
        with patch.object(variables, "WorkerProcess", track):
            root = self.start(script)
            deadline = time.monotonic() + 3
            while not (started and started[0].pid) and time.monotonic() < deadline:
                time.sleep(.01)
            self.assertTrue(started and started[0].pid)
            self.controller.stop_all()
            self.await_state(root, "cancelled")
        self.assertNotIn(started[0], multiprocessing.active_children())
        self.assertEqual(self.input.actions, [])
        next_script = self.save('return {execution_counter_v2("runs","read",0,false),'
                                'regex_extract_v2("ok","ok",0,"first")}')
        self.assertEqual(self.await_state(self.start(next_script), "completed")["result"], [0, "ok"])

    def test_variable_regex_groups_limits_and_recovery(self):
        source = r'''
            local r = regex_extract_v2
            local t = "订单 AB-123，金额 45.60"
            local function rejected(s,p,g,code)
                local ok,e = pcall(r,s,p,g,"all")
                assert(not ok and e.code==code)
            end
            rejected(t,"(",0,"INVALID_PARAMS")
            rejected(t,"abc",1,"INVALID_PARAMS")
            rejected(string.rep("a",257),"a",0,"RESOURCE_LIMIT")
            rejected(string.rep("a",32769),"a",0,"INVALID_PARAMS")
            rejected(string.rep("a",2000).."!","(a+)+$",0,"WAIT_TIMEOUT")
            return {r(t,"([A-Z]+-\\d+)",1,"first"),r(t,"\\d+\\.\\d+",0,"all"),
                    r(t,"xyz",0,"first"),r(t,"xyz",0,"all"),r("a","(b)?a",1,"all"),
                    r("ab","(?=b)",0,"first")}
        '''
        state = self.await_state(self.start(self.save(source)), "completed", timeout=30)
        self.assertEqual(state["result"], ["AB-123", ["45.60"], None, [], [None], ""])

    def test_modes_calls_copy_logs_and_one_lease(self):
        child = self.save('args.a[1]=9; print("child", args.a[1]); return json_array({args.a[1],json_null})',
                          [dict(name="a", type="array", required=True, default=None, description="")])
        parent = self.save('local a={1}; local v=call_script("%s", {a=a}); return {child=v,original=a[1]}' % child)
        execution = self.start(parent, mode="count", iterations=3, client_run_id="dedup")
        self.assertEqual(self.start(parent, mode="count", iterations=3, client_run_id="dedup"), execution)
        state = self.await_state(execution, "completed")
        self.assertEqual((state["result"], state["iteration"]), ({"child": [9, None], "original": 1}, 3))
        self.assertEqual(self.input.releases, [execution])
        logs = self.controller.command("get_execution_logs", dict(execution_id=execution))
        self.assertEqual([l["message"] for l in logs["items"] if l["event"] == "script_log"], ["child\t9"] * 3)

    def test_child_vm_preserves_json_containers_in_arguments_and_returns(self):
        child = self.save(
            'local incoming=args.payload; incoming.items[1]="child"; incoming.drained[1]=nil; '
            'return {incoming=incoming, made={empty=json_array({}), obj={}, '
            'items={2,json_null}, named={flag=true}, null=json_null}}',
            [dict(name="payload", type="object", required=True, default=None, description="")],
        )
        parent = self.save(
            'local payload={empty=json_array({}), obj={}, items={"parent",json_null}, '
            'drained={1}, named={flag=true}, null=json_null}; '
            'return {parent=payload, child=call_script("%s",{payload=payload})}' % child
        )
        result = self.await_state(self.start(parent), "completed")["result"]
        original = dict(empty=[], obj={}, items=["parent", None], drained=[1], named={"flag": True}, null=None)
        self.assertEqual(result, dict(
            parent=original,
            child=dict(
                incoming=dict(original, items=["child", None], drained=[]),
                made=dict(empty=[], obj={}, items=[2, None], named={"flag": True}, null=None),
            ),
        ))

    def test_target_and_group_commits_preserve_scripts_across_restart(self):
        script = self.save("return 42")
        ref = self.store.put(RawImage(12, 12, bytes(432)), "png")
        condition = {"op":"all", "children":[{"id":"c1","type":"template","params":{"threshold":.85}}]}
        target = self.targets.create_target(dict(name="sample", image_id=ref.image_id,
                                            anchor_condition_id="c1", conditions=condition))
        group = self.targets.create_group("fixtures", None)
        self.targets.update_target(target["id"], {"name": "renamed", "group_id": group["id"]}, expected_revision=1)
        _, targets, scripts = build_catalog_services(self.boot, self.store)
        self.assertEqual(scripts.load_script(script)["source"], "return 42")
        self.assertEqual(targets.get_target(target["id"])["group_id"], group["id"])
        scripts.delete_script(script, 1)
        _, _, final = build_catalog_services(self.boot, self.store)
        self.assertEqual(final.list_scripts()["total"], 0)

    def test_three_roots_pause_selected_stop_all_and_fourth_busy(self):
        script = self.save('local x=0; while true do x=x+1 end')
        ids = [self.start(script, mode="forever") for _ in range(3)]
        for root in ids:
            self.await_state(root, "running")
        with self.assertRaisesRegex(StorageError, "三个"):
            self.start(script)
        self.controller.command("pause_script", {"execution_id": ids[1]})
        self.assertEqual([self.await_state(r, status)["status"] for r, status in zip(ids, ("running", "paused", "running"))],
                         ["running", "paused", "running"])
        self.controller.command("resume_script", {"execution_id": ids[1]})
        self.controller.stop_all()
        for root in ids:
            self.await_state(root, "cancelled")
        self.assertCountEqual(ids, self.input.releases)
        self.assertEqual(len([1 for n, p in self.events if n=="script_state_changed" and p["status"]=="cancelled"]), 3)

    def test_active_time_pauses_and_root_deadline(self):
        script = self.save("while true do end")
        root = self.start(script, total_timeout_ms=180)
        self.await_state(root, "running")
        self.controller.command("pause_script", {"execution_id": root})
        time.sleep(.23)
        self.await_state(root, "paused")
        self.controller.command("resume_script", {"execution_id": root})
        state = self.await_state(root, "failed")
        self.assertEqual(state["error"]["code"], "SCRIPT_TIMEOUT")

    def test_snapshot_and_depth_and_child_error(self):
        child = self.save("return 1")
        parent = self.save('wait(.12); return call_script("%s")' % child)
        root = self.start(parent)
        self.await_state(root, "running")
        self.scripts.save_script("updated", "return 2", [], script_id=child, expected_revision=1)
        self.assertEqual(self.await_state(root, "completed")["result"], 1)
        self.assertEqual(self.await_state(self.start(child), "completed")["result"], 2)
        recurse = self.save("return call_script(SCRIPT_ID)")
        err = self.await_state(self.start(recurse), "failed")["error"]
        self.assertEqual(err["code"], "CALL_DEPTH_EXCEEDED")
        self.assertEqual(len(err["details"]["call_stack"]), 5)
        catch = self.save('local ok,e=pcall(call_script,"missing"); return {ok=ok, code=e.code}')
        self.assertEqual(self.await_state(self.start(catch), "completed")["result"],
                         {"ok": False, "code": "SCRIPT_NOT_FOUND"})

    def configure_target_matches(self):
        from backend.tests.test_flow_phase2 import make_target_result
        seen = []
        def infer(command, params, cancel, catalog):
            meta = self.store.get_frame(params["image_id"])
            assert meta is not None
            target = params["target_id"]
            seen.append((target, meta.frame_id))
            if target == "unavailable":
                raise StorageError("MODEL_UNAVAILABLE", "缺少模型")
            row: dict[str, Any] = make_target_result(
                target, target not in ("absent", "also_absent"), x=meta.origin.x + 4,
                y=meta.origin.y + 4, w=6, h=6, rev=meta.geometry_revision)
            if target == "many":
                row["matches"] *= 100
                row["count"] = 100
            if "_scan" in params:
                scan = params["_scan"]
                scan.algorithm = "color"
                if target == "single":
                    scan.algorithm, scan.reason = "feature_match", "single_instance"
                else:
                    row["matches"] = [dict(row["matches"][0], sample_no=i+1)
                                      for i in range(101)] if row["found"] else []
                    if target == "large":
                        for hit in row["matches"]:
                            hit["evidence"] = [dict(condition_id="e", matched=True, skipped=False,
                                                    confidence=None, text="x" * 12000)]
            return dict(row, target_id=target, frame_id=meta.frame_id)
        self.vision.run_sync.side_effect = infer
        return seen

    def test_same_frame_priority_relative_and_page(self):
        seen = self.configure_target_matches()
        script = self.save("""
            local all=find_targets_v2({"absent","b","c"})
            assert(#all.results==3 and not all.results[1].found)
            local one=priority_target_v2({"absent","b","c"})
            assert(one.data.selected_index==2 and one.data.skipped[1]=="c")
            assert(not pcall(find_targets_v2,{"b","b"}))
            local r=find_relative_v2("b","c",1,"center",-2,-3,10,10)
            assert(r.data.anchor.frame_id==r.frame_id and r.matches[1].bbox.x==109)
            assert(not pcall(find_relative_v2,"b","c",1,"center",-20,0,10,10))
            local p=find_positions_v2("b",false)
            local q=next_positions_v2(p.next_page)
            assert(p.count==100 and q.count==1 and q.data.total==101 and p.frame_id==q.frame_id)
            assert(not pcall(next_positions_v2,p.next_page))
            return true
        """)
        self.assertTrue(self.await_state(self.start(script), "completed")["result"])
        self.assertEqual(len(set(frame for _, frame in seen[:3])), 1)
        self.assertEqual([name for name, _ in seen[3:5]], ["absent","b"])
        self.assertEqual(self.store.bytes_used, 0)

    def test_target_order_errors_and_limits(self):
        seen = self.configure_target_matches()
        script = self.save("""
            local r=find_targets_v2({"absent","b","also_absent"})
            assert(r.count==1 and #r.results==3 and r.results[2].found)
            for _,row in ipairs(r.results) do assert(row.frame_id==r.frame_id) end
            local any=wait_for_any_target_v2({"absent","b","unavailable"},1)
            assert(any.condition_met and #any.results==2 and any.data.skipped[1]=="unavailable")
            assert(priority_target_v2({"b","c"}).data.selected_id=="b")
            assert(priority_target_v2({"c","b"}).data.selected_id=="c")
            local missing=priority_target_v2({"absent","also_absent"})
            assert(not missing.found and missing.data.selected_id==nil and #missing.data.skipped==0)
            local ok,e=pcall(priority_target_v2,{"unavailable","b"})
            assert(not ok and e.code=="MODEL_UNAVAILABLE")
            local ok,e=pcall(find_targets_v2,{"many","b"})
            assert(not ok and e.code=="INVALID_PARAMS")
            local miss=find_relative_v2("absent","unavailable",1,"top_left",0,0,8,8)
            assert(miss.data.skipped and miss.geometry_revision==miss.data.anchor.geometry_revision)
            return true
        """)
        self.assertTrue(self.await_state(self.start(script), "completed")["result"])
        self.assertEqual([name for name, _ in seen], ["absent","b","also_absent","absent","b",
            "b","c","absent","also_absent","unavailable","many","b","absent"])
        self.assertEqual(self.store.bytes_used, 0)

    def test_positions_capacity_and_invalidation(self):
        seen = self.configure_target_matches()
        script = self.save("""
            local p=find_positions_v2("b")
            local q=find_positions_v2("single")
            assert(not q.data.complete and q.data.reason=="single_instance" and q.data.total==nil)
            local ok,e=pcall(next_positions_v2,p.next_page)
            assert(not ok and e.code=="IMAGE_EXPIRED")
            local empty=find_positions_v2("absent")
            assert(empty.data.total==0 and not empty.found and not empty.next_page)
            local page=find_positions_v2("large")
            assert(page.count<100 and page.next_page)
            local n,frame=0,page.frame_id
            while true do
                assert(page.data.total==101 and page.data.offset==n and page.frame_id==frame)
                for _,hit in ipairs(page.matches) do n=n+1 assert(hit.sample_no==n) end
                if not page.next_page then break end
                page=next_positions_v2(page.next_page)
            end
            return n
        """)
        self.assertEqual(self.await_state(self.start(script), "completed")["result"], 101)
        self.assertEqual(len(seen), 4)
        self.assertEqual(self.store.bytes_used, 0)

    def test_target_expiry_negative_origin_and_stale_click(self):
        seen = self.configure_target_matches()
        screen = Screen()
        with patch.object(screen, "list_displays", return_value=[DisplayInfo("d", Rect(-80,-40,40,30), 1, True)]):
            self.controller.capture = CaptureService(screen, screen, NullWindowProvider(), self.store)
            script = self.save("""
                local r=find_relative_v2("b","c",1,"top_left",-4,-4,16,16)
                return {r.matches[1].bbox.x,r.matches[1].bbox.y,r.data.anchor.frame_id==r.frame_id}
            """)
            self.assertEqual(self.await_state(self.start(script), "completed")["result"], [-76,-36,True])
        self.controller.capture = self.capture
        with patch("backend.script.api.targets.time") as clock:
            clock.monotonic.side_effect = [0,30]
            script = self.save("""
                local r=find_positions_v2("b")
                local ok,e=pcall(next_positions_v2,r.next_page)
                assert(not ok)
                return e.code
            """)
            self.assertEqual(self.await_state(self.start(script), "completed")["result"], "IMAGE_EXPIRED")
        self.assertEqual(len(seen), 3)
        self.input.faults = [StorageError("STALE_FRAME", "窗口移动")]
        from backend.tests.test_flow_phase2 import make_target_result
        self.vision.run_sync.side_effect = [make_target_result("b", True, x=102, y=81),
                                            make_target_result("b", False)]
        script = self.save('return click_target_v2("b",-1,2,"right").dispatch.dispatched')
        self.assertFalse(self.await_state(self.start(script), "completed")["result"])
        self.assertEqual(len(self.input.actions), 1)
        self.assertEqual(self.input.actions[0][-1]["button"], "right")
        self.assertEqual(self.store.bytes_used, 0)

    def test_image_child_ownership_and_cleanup(self):
        from backend.tests.test_flow_phase2 import make_ocr_block
        self.vision.run_sync.return_value = {"blocks": [make_ocr_block("OK", 2, 3, 8, 6)]}
        child = self.save("local r=ocr_v2(args.image); return {r.space,r.matches[1].center.x}",
                          [dict(name="image", type="object", required=True, default=None, description="")])
        source = """
            local s=capture_screen_v2({x=103,y=84,width=20,height=15})
            for _,scope in ipairs({"execution","session"}) do
                local stored,err=pcall(variable_v2,scope,"image","set",{nested={s.data.image}},0)
                assert(not stored and err.code=="INVALID_PARAMS")
                assert(variable_v2(scope,"image","read").revision==0)
            end
            local result=call_script("%s",{image=s.data.image})
            release_image(s.data.image)
            release_image(s.data.image)
            local ok,e=pcall(ocr_v2,s.data.image)
            assert(not ok and e.code=="IMAGE_EXPIRED")
            return result
        """ % child
        self.assertEqual(self.await_state(self.start(self.save(source)), "completed")["result"], ["image_pixel",6])
        self.assertEqual(self.vision.run_sync.call_count, 1)
        other = self.save("local s=capture_screen_v2(); return s.data.image")
        ref = self.await_state(self.start(other), "completed")["result"]
        state = self.await_state(self.start(child, args={"image": ref}), "failed")
        self.assertEqual(state["error"]["code"], "IMAGE_EXPIRED")
        self.await_state(self.start(self.save('local s=capture_screen_v2(); error("abort")')), "failed")
        self.assertEqual(self.store.bytes_used, 0)

    def test_drag_targets(self):
        self.configure_target_matches()
        script = self.save("""
            assert(not drag_targets_v2("b","absent",1,1,0,0,0,0,0).dispatch.dispatched)
            return drag_targets_v2("b","c",1,1,-1,1,4,3,0.2).dispatch.dispatched
        """)
        self.assertTrue(self.await_state(self.start(script), "completed")["result"])
        self.assertEqual(len(self.input.actions), 1)
        self.assertEqual(self.input.actions[0][-1]["from"], dict(x=106,y=88))
        self.assertEqual(self.store.bytes_used, 0)

    def test_png_output(self):
        from backend.image.png_decode import decode_png_to_rgb
        png = bytearray()
        attempts = []
        def write(op, execution, **fields):
            if op == "bind":
                return {"png": True}
            if op == "png":
                attempts.append(fields["action_id"])
                if len(attempts) == 1:
                    raise StorageError("INTERNAL_ERROR", "回执超时", details={"timeout_ms": 1})
                self.assertEqual(fields["offset"], len(png))
                png.extend(bytes.fromhex(fields["hex"]))
                return {"bytes_written": len(png)}
        self.controller.text_output = write
        source = """
            local s=capture_screen_v2()
            save_png(s.data.image)
            release_image(s.data.image)
            assert(not pcall(save_png,s.data.image))
            return true
        """
        state = self.await_state(self.start(self.save(source), output_token="grant"), "completed")
        self.assertTrue(state["result"])
        self.assertEqual(decode_png_to_rgb(bytes(png)), (40,30,bytes([13,11,7])*1200))
        self.assertEqual(len(attempts), 2)
        self.assertEqual(attempts[0], attempts[1])
        denied = self.await_state(self.start(self.save(source)), "failed")
        self.assertEqual(denied["error"]["code"], "CAPABILITY_DENIED")
        self.assertEqual(self.store.bytes_used, 0)

    def test_input_properties(self):
        source = """
            assert(not pcall(click_at,120,85,"left",1,-1))
            wait_random(step_delay_v2())
            click_at(120,85,"left",2,60)
            mouse_down("left")
            mouse_up("left")
            return pointer_mode()
        """
        state = self.await_state(self.start(self.save(source)), "completed")
        self.assertEqual(state["result"], "foreground")
        self.assertEqual([a[-1]["kind"] for a in self.input.actions], ["click","mouse_down","mouse_up"])
        self.assertEqual(self.input.actions[0][-1]["hold_ms"], 60)

    def test_image_ownership_coordinates_pointer_and_cleanup(self):
        script = self.save('local i=capture_screen(); local x,y=get_mouse_position(); local r=get_pixel_color(x,y); '
                           'local w,h=get_screen_size(); release_image(i); release_image(i); '
                           'local ok,e=pcall(get_pixel_color,99,80); return {color=r, size={w,h}, err=e.code}')
        state = self.await_state(self.start(script), "completed")
        self.assertEqual(state["result"], dict(color={"r":13,"g":11,"b":7}, size=[40,30], err="INVALID_REGION"))
        self.assertEqual(self.store.bytes_used, 0)

    def test_target_fresh_retry_and_partial_error_cannot_be_swallowed(self):
        frames = []
        def infer(command, params, cancel, catalog):
            frames.append(params["image_id"])
            return dict(found=True, matches=[dict(center=dict(x=124,y=91), geometry_revision=len(frames))])
        self.vision.run_sync.side_effect = infer
        self.input.faults = [StorageError("STALE_FRAME", "moved")]
        result = self.await_state(self.start(self.save('return click_target("t")')), "completed")
        self.assertTrue(result["result"])
        self.assertEqual(len(set(frames)), 2)
        self.assertEqual([a[2] for a in self.input.actions], [1, 2])
        self.input.faults = [StorageError("INPUT_FAILED", "partial", details={"partially_dispatched":True})]
        root = self.start(self.save('pcall(press_key,"a"); press_key("b"); return true'))
        state = self.await_state(root, "failed")
        self.assertEqual(state["error"]["code"], "INPUT_FAILED")
        self.assertEqual(len([a for a in self.input.actions if a[0]==root]), 1)

    def test_waits_same_frame_timeout_nil_and_disappear(self):
        calls = []
        def infer(command, params, cancel, catalog):
            name = params["target_id"]
            calls.append((params["image_id"], name))
            return dict(found=name != "missing", matches=[] if name == "missing" else [{"sample_no":7}])
        self.vision.run_sync.side_effect = infer
        src = ('local a,m=wait_for_all_targets({"a","b"}); local id,hit=wait_for_any_target({"missing","b"}); '
               'local f,v=wait_for_target("missing",.01,.005); return {a,m.a.sample_no,id,hit.sample_no,f,v==nil,'
               'wait_until_target_disappear("missing",.01)}')
        self.assertEqual(self.await_state(self.start(self.save(src)), "completed")["result"], [True,7,"b",7,False,True,True])
        self.assertEqual(calls[0][0], calls[1][0])
        self.assertEqual(calls[2][0], calls[3][0])

    def test_structured_read_copy_and_missing(self):
        block = dict(text="确定", model_id="fixture", language=None, confidence=.96,
                     polygon=[dict(x=x,y=y) for x,y in ((0,0),(10,0),(10,4),(0,4))])
        self.vision.run_sync.side_effect = [{"blocks":[block]}, {"blocks":[]}]
        src = ('local r=find_text_v2("确定"); local m=r.matches[1]; local empty=ocr_v2(); '
               'local img=capture_screen_v2(); local p=get_pixel_color_v2(120,85); '
               'release_image(img.data.image); local ok,e=pcall(ocr_v2,img.data.image); '
               'return {m.text,m.center.x,m.center.y,m.language==json_null,empty.matches,empty.found,'
               'img.count,p.data.rgb.r,e.code}')
        result = self.await_state(self.start(self.save(src)), "completed")
        self.assertEqual(result["result"], ["确定",105,82,True,[],False,0,13,"IMAGE_EXPIRED"])
        self.assertEqual(self.vision.run_sync.call_count, 2)
        self.assertFalse(self.input.actions)
        self.assertEqual(self.store.bytes_used, 0)

    def test_structured_wait_terminal_frame_and_receipt(self):
        frames = []
        def infer(command, params, cancel, catalog):
            image = params["image_id"]
            if image not in frames:
                frames.append(image)
            target = params["target_id"]
            found = target == "hit" or target == ("a" if len(frames)%2 else "b")
            match = dict(space="screen_physical", center=dict(x=120,y=85), geometry_revision=0,
                         bbox=dict(x=119,y=84,width=2,height=2),confidence=.9)
            frame = self.store.get_frame(image)
            if frame is None:
                self.fail("等待轮次丢失帧")
            return dict(version=2, kind=command, status="completed", found=found, elapsed_ms=2, truncated=False,
                        target_id=target, count=int(found), frame_id=frame.frame_id,
                        matches=[match] if found else [])
        self.vision.run_sync.side_effect = infer
        src = ('local gone=wait_until_target_disappear_v2("absent"); '
               'local endFrame=wait_until_target_disappear_v2("hit",.01); '
               'local both=wait_for_all_targets_v2({"a","b"},.01); '
               'local no=move_to_target_v2("absent"); local click=click_target_v2("hit"); '
               'return {gone.condition_met,gone.attempts,gone.found,endFrame.status,endFrame.found,'
               'endFrame.condition_met,both.condition_met,both.count,no.dispatch.dispatched,click.dispatch.action_id}')
        result = self.await_state(self.start(self.save(src)), "completed")["result"]
        self.assertEqual(len(self.input.actions), 1)
        self.assertEqual(result, [True,1,False,"timeout",True,False,False,1,False,self.input.actions[0][1]])
        self.assertEqual(self.store.bytes_used, 0)
