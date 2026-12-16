"""Run the exact WinUI-saved revision against isolated vision/input ports after the app exits."""
import hashlib
import json
from pathlib import Path
import subprocess
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[3]))
from backend.tests.test_flow_phase2 import Phase2FlowRuntime, StorageError, make_ocr_block, make_target_result


def verify(seed, folder, contract, report):
    ui = json.loads((folder / "ui_remediation_receipt.json").read_text("utf-8-sig"))
    row = ui["checks"]["flow-ui-16-cards"]
    source = (folder / "saved.lua").read_bytes()
    sid = row["script_id"]
    case = Phase2FlowRuntime()
    try:
        case.setUp(str((seed / "data").resolve()))
        data = case.scripts.load_script(sid)
        meta = data["script"]
        case.assertEqual((meta["revision"], data["source"].encode()), (2, source))
        report["sha256"] = hashlib.sha256(source).hexdigest()
        case.assertEqual(report["sha256"], row["sha256"])
        case.assertEqual(meta["source_sha256"], row["sha256"])
        with case.assertRaises(StorageError) as conflict:
            case.scripts.save_script(meta["name"], data["source"] + "\n-- stale", meta["parameters"],
                                     script_id=sid, expected_revision=1)
        case.assertEqual(conflict.exception.code, "CONFLICT")
        case.assertEqual(case.scripts.load_script(sid), data)
        report["stale_save"] = conflict.exception.code
        subprocess.run(["dotnet", contract, "flow-read", folder], check=True, timeout=45)
        cards = json.loads((folder / "flow-structure.json").read_text("utf-8"))
        report["cards"] = cards
        point = cards["TASK-080"]["reopened"][0]["line"]
        loop_tests = [r["line"] for r in cards["TASK-069"]["reopened"]
                      if r["kind"] == "If" and r["Depth"] == 1]
        case.assertEqual(len(loop_tests), 2)
        case.assertIn("click_text_v2(", data["source"].splitlines()[point - 1])
        case.vision.on_target = lambda i, p: make_target_result(p["target_id"], True)
        runs = report["runs"]
        for name, score, status in (("high", .89, "cancelled"), ("low", .8, "completed"),
                                    ("fault", None, "failed"), ("miss", None, "completed"),
                                    ("debug", None, "completed"), ("assert", None, "failed"),
                                    ("region", None, "completed"), ("control", None, "completed")):
            def recognize(i, params):
                if name == "fault":
                    return StorageError("MODEL_UNAVAILABLE", "fixture")
                if name == "control":
                    text = "确定"
                elif name == "region":
                    text = "" if i in (3, 5) else "确定"
                elif i == 1:
                    text = "确认修改" if score else ""
                else:
                    text = "" if name == "assert" and i == 2 else ("确认点击" if i == 2 else "完成修改")
                return {"blocks": [make_ocr_block(text, 30, 40, 80, 30, score or .95)] if text else []}

            case.vision.on_ocr = recognize
            case.vision.ocr_calls = case.vision.target_calls = case.screen.captures = 0
            case.input.actions.clear()
            case.text_outputs.clear()
            if name == "debug":
                for line in [*loop_tests, point]:
                    case.controller.command("add_breakpoint", dict(script_id=sid, source_hash=row["sha256"], line=line))
            script, digest = sid, report["sha256"]
            if name in ("region", "control"):
                generated = (folder / f"{name}.lua").read_bytes()
                script = case.save(generated.decode("utf-8"))
                loaded = case.scripts.load_script(script)
                digest = hashlib.sha256(generated).hexdigest()
                case.assertEqual(loaded["source"].encode(), generated)
                case.assertEqual(loaded["script"]["source_sha256"], digest)
            eid = case.start(script, debug=name == "debug", output_token="fixture")
            entry = runs[name] = dict(execution_id=eid, script_id=script, sha256=digest)
            if name == "debug":
                entry["stops"] = []
                # A one-line generated predicate calls its own Lua function. Keep
                # every stop but measure the loop variable on its owning frame.
                observed = []
                for _ in range(32):
                    case.await_state(eid, "debug_paused")
                    stack = case.controller.command("get_stack", dict(execution_id=eid))["frames"]
                    frame = stack[-1]
                    line = frame["line"]
                    entry["stops"].append(dict(stack=stack))
                    case.assertEqual(frame["script_id"], sid)
                    if line != point:
                        case.assertIn(line, loop_tests)
                        local = case.controller.command("get_variables", dict(execution_id=eid, frame_id=frame["frame_id"]))
                        values = {var["name"]: var.get("value") for var in local["variables"]}
                        stop = (line, values.get("idx"))
                        entry["stops"][-1]["observed_idx"] = stop[1]
                        if not observed or observed[-1] != stop:
                            observed.append(stop)
                    case.controller.command("continue_execution", dict(execution_id=eid))
                    if line == point:
                        break
                else:
                    case.fail("click breakpoint was never reached")
                case.assertEqual(observed, [(n, i) for n in loop_tests for i in (1, 2)])
            state = case.await_state(eid, timeout=12)
            actions = [a[3] for a in case.input.actions]
            entry.update(state=state, actions=actions, ocr=case.vision.ocr_calls, target=case.vision.target_calls,
                         captures=case.screen.captures, retained_bytes=case.store.bytes_used,
                         export=[o[0] for o in case.text_outputs])
            case.assertEqual(state["status"], status, state)
            case.assertEqual(entry["retained_bytes"], 0)
            case.assertEqual(entry["export"], ["bind", "close"])
            if name == "control":
                case.assertEqual((entry["ocr"], entry["captures"], entry["target"], actions), (1, 1, 0, []))
                result = state["result"]
                case.assertEqual((result["iterations"], result["rounds"], result["waited"]["attempts"]), (6, 3, 3))
                case.assertTrue(result["waited"]["condition_met"])
                case.assertFalse(result["timed"]["condition_met"])
                case.assertGreaterEqual(result["timed"]["elapsed_ms"], 80)
                case.assertEqual(result["trace"], [11, 13, 1, 21, 23, 2, "after_wait", "after_timeout", "A", "B", "C",
                                                   "default", "after_unmatched", "true"])
            elif name == "region":
                case.assertEqual((entry["ocr"], entry["captures"], entry["target"]), (7, 7, 0))
                r = state["result"]
                case.assertEqual(r["hit"]["matches"][0]["bbox"]["x"], -220)
                case.assertTrue(r["seen"]["condition_met"] and r["gone"]["condition_met"])
                case.assertTrue(r["clicked"]["dispatch"]["dispatched"])
                case.assertEqual([a["kind"] for a in actions], ["click"])
            elif name in ("high", "low", "fault"):
                case.assertEqual((entry["ocr"], entry["captures"], entry["target"], actions), (1, 1, 0, []))
                if name == "fault":
                    case.assertEqual(state["error"]["code"], "MODEL_UNAVAILABLE")
                elif name == "high":
                    case.assertEqual(state["reason"], "high")
                else:
                    case.assertEqual(state["result"], "low")
            else:
                case.assertEqual((entry["ocr"], entry["captures"], entry["target"]), (3, 4, 1))
                case.assertEqual(actions[0]["keys"], ["ctrl", "b", "a"])
                if name == "assert":
                    case.assertEqual([a["kind"] for a in actions], ["hotkey"])
                    error = state["error"]
                    case.assertIn("edited_assert", error["message"])
                    case.assertEqual(error["code"], "SCRIPT_RUNTIME_ERROR")
                    case.assertEqual(error["details"]["script_id"], sid)
                    case.assertEqual(error["details"]["line"], cards["TASK-083"]["reopened"][0]["line"])
                else:
                    case.assertEqual([a["kind"] for a in actions], ["hotkey", "click"])
                    case.assertEqual(state["result"], {"ok": True, "label": "btn_edited"})
            entry["status"] = "PASS"
        for task, card in cards.items():
            card["executions"] = ["miss", "debug"]
            if task in ("TASK-070", "TASK-071", "TASK-073", "TASK-077"):
                card["executions"].append("control")
            if task in ("TASK-069", "TASK-074", "TASK-079"):
                card["executions"].extend(["high", "low", "fault"])
            if task in ("TASK-079", "TASK-080", "TASK-082", "TASK-083"):
                card["executions"].extend(["assert", "region"])
            card["status"] = "PASS"
    finally:
        if not case.doCleanups():
            raise RuntimeError("fixture cleanup failed")


if __name__ == "__main__":
    seed, folder, contract = map(Path, sys.argv[1:])
    report = {"status": "FAIL", "runs": {}, "cards": {}}
    try:
        verify(seed, folder, contract, report)
        report["status"] = "PASS"
    except Exception as exc:
        report["error"] = repr(exc)
        raise
    finally:
        (folder / "flow-execution.json").write_text(json.dumps(report, indent=2, ensure_ascii=False), "utf-8")
