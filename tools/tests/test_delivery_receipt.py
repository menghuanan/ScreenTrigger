"""Synthetic files only. No driver, desktop, application or real acceptance ledger."""
from contextlib import redirect_stderr, redirect_stdout
import hashlib
import io
import json
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import delivery_receipt as receipt
import test_delivery as delivery


def save(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(data, ensure_ascii=False), encoding="utf-8-sig")


def fixture(folder, name):
    """Minimum representative output for each existing driver."""
    folder.mkdir(parents=True)
    log = "exit=0\n"
    if name in delivery.UI:
        save(folder / "window/ui_remediation_receipt.json",
             dict(scenario=name, status="COMPLETED", steps=[dict(detail="模拟观察")], unobserved=[],
                  syntax_checks=[dict(phase=p, status="PASS", message="语法检查通过", unchanged=True)
                                 for p in ("add", "change", "remove", "variables")] if name=="assembly-ui" else []))
        if name == "variables-ui":
            source = folder / "window/variables.lua"
            source.write_bytes(b"-- synthetic")
            sha = hashlib.sha256(source.read_bytes()).hexdigest()
            save(folder / "window/ui_remediation_receipt.json",
                 dict(scenario=name, status="COMPLETED", checks={"variables": dict(id="sample", revision=1, sha256=sha)},
                      previews=[dict(matched=True, actual=text) for text in ("正则表达式无效", "空串", "AB-123")],
                      preview_cleared=True))
            save(folder / "window/variable-run.json",
                 dict(verified=True, sha256=sha, state=dict(result=[-115, ["甲", "", "乙"], "AB-123", 5, 3])))
        if name == "flow-ui":
            navigation = {
                phase: dict(row=row, matched=True, foreground=True, owned=True, in_list=True,
                            chain=["ControlType.List/AssemblySteps"], collapsed=phase == "collapse",
                            loop=phase != "home", marker=phase == "home")
                for phase, row in (("collapse", 15), ("expand", 15), ("duplicate", 22), ("home", 1))
            }
            hashes = {}
            for source in ("saved", "control", "region"):
                (folder / f"window/{source}.lua").write_bytes(source.encode())
                hashes[source] = hashlib.sha256(source.encode()).hexdigest()
            saved = dict(script_id="saved", revision=2, sha256=hashes["saved"])
            save(folder / "window/ui_remediation_receipt.json", dict(scenario=name, status="COMPLETED",
                 assembly_navigation=navigation, checks={"flow-ui-16-cards": saved},
                 syntax_cleared_after_edit=True, syntax_checks=[
                     dict(phase=p, status="PASS", message="语法检查通过", unchanged=True) for p in ("before-manual", "flow-ui")]))
            runs = {}
            for run in ("high", "low", "fault", "miss", "debug", "assert", "region", "control"):
                source = run if run in ("control", "region") else "saved"
                runs[run] = dict(status="PASS", execution_id=run, script_id=source, sha256=hashes[source])
            card = dict(status="PASS", generated=[1], returned=[2], reopened=[3], executions=list(runs))
            save(folder / "window/flow-execution.json", dict(status="PASS", runs=runs,
                 sha256=hashes["saved"], stale_save="CONFLICT", cards={f"TASK-{i:03}": card for i in range(68, 84)}))
        (folder / "window/final.png").write_bytes(b"fixture")
    elif name == "portable-shell":
        save(folder / "media.json", dict(files=1234))
        save(folder / "window/window.json", dict(status="PASS", steps=["模拟便携窗口"], ready_ms=800,
                                                update_result="模拟更新反馈"))
    elif name == "user-shell":
        save(folder / "window/window.json", dict(status="PASS", steps=["模拟用户窗口"], ready_ms=800))
    elif name in delivery.MODES:
        save(folder / name / "results.json", [dict(name="fixture", status="PASS")])
    elif name in ("engine", "storage"):
        log = "Ran 3 tests in 0.1s\n\nOK\nexit=0"
    elif name == "native":
        log = "test result: ok. 4 passed; 0 failed; 0 ignored; 0 measured\nexit=0"
    elif name == "migration":
        save(folder / "migration.json", {"task_" + n: {"sample": True} for n in delivery.MIGRATION})
    elif name == "recording":
        cases = [dict(scope=s, status="PASS") for s in ("window", "region", "display")]
        save(folder / "recording/run.json", dict(cases=cases))
        for row in cases:
            save(folder / "recording" / row["scope"] / "observed.json", row)
    elif name == "input":
        save(folder / "input/observations.json",
             dict(stop_during_input=dict(terminal_ms=21), crash_cleanup_and_restart=dict(release_ms=14)))
    elif name in ("rates", "quick-rates"):
        hz = [5] if name == "quick-rates" else [1, 5, 10, 30]
        save(folder / "rates/rates.json", dict(runs=[dict(requested_hz=h, actual_hz=h) for h in hz]))
    elif name in ("load", "soak"):
        hz = [1, 5, 10, 30] + ([1] if name == "soak" else [])
        save(folder / name / "metrics.json", dict(runs=[
            dict(hz=h, effective_hz=h, rss_growth=0.03) for h in hz]))
    elif name == "startup":
        for mode in ("cold", "warm"):
            groups = {k: dict(p95_ms=300, count=20) for k in ("lua", "zh", "ko")}
            save(folder / mode / "result.json", dict(groups=groups, passed=True))
    elif name == "desktop-soak":
        save(folder / "desktop/result.json", dict(runningSeconds=7210, growth=.01))
    elif name == "models":
        save(folder / "profiles/result.json", dict(passed=True))
    elif name == "ocr":
        for part in ("standard", "ocr"):
            save(folder / part / "metrics.json", dict(scores=dict(zh=dict(cer=.01, cer_pass=True, over_5s=0, latency_ms={"95": 80}))))
    elif name == "reuse":
        save(folder / "reuse/observations.json", dict(allocation=dict(reused=True), stale_error="WINDOW_NOT_FOUND"))
    elif name in ("stage2-window", "stage2-diagnostic"):
        steps = {k: {"ok": True} for k in ("main_chain", "miss", "timeout", "cancel", "child_error", "legacy_recording_roundtrip")}
        scenarios = {k: dict(status="PASS") for k in steps}
        if name == "stage2-window":
            path = folder / "stage2-window/readonly.txt"
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"fixture")
            digest = hashlib.sha256(path.read_bytes()).hexdigest()
            scenarios["timeout"].update(execution_id="timeout", txt=dict(
                execution_id="timeout", mode="append", authorized=True, exports=0,
                before_sha256=digest, after_sha256=digest, unchanged=True))
            ui = folder / "window"
            ui.mkdir(exist_ok=True)
            checks = {}
            original = b"wait(0.05)\r\nclick_anchor()\r\n"
            (ui / "recording.lua").write_bytes(original)
            for part, source in (("child", b"return true"), ("parent", b'call_script("child", {})'),
                                 ("legacy", "-- 手改无关行\r\nwait(0.06)\r\nclick_anchor()\r\n".encode())):
                case = "legacy_recording_roundtrip" if part == "legacy" else "main_chain"
                for file in (ui / f"{part}.lua", ui / f"{part}-saved.lua", path.parent / f"{case}-{part}.lua"):
                    file.write_bytes(source)
                (ui / f"{part}.draft.lua").write_bytes(b"draft")
                sha = hashlib.sha256(source).hexdigest()
                rev = 2 if part == "legacy" else 1
                checks[part] = dict(script_id=part, revision=rev, sha256=sha, reopened=True)
                scenarios[case].setdefault("sources", {})[part] = dict(id=part, revision=rev, source_sha256=sha)
                scenarios[case]["execution_id"] = case
            legacy = scenarios["legacy_recording_roundtrip"]
            legacy["sources"]["recording"] = dict(id="legacy", revision=1, source_sha256=hashlib.sha256(original).hexdigest())
            legacy["observed"] = dict(calls=[["legacy"]])
            save(ui / "ui_remediation_receipt.json", dict(scenario="stage2-sources", status="COMPLETED",
                                                          app_exit_code=0, unobserved=[], checks=checks))
        edges = [["down", 17], ["down", 16], ["down", 83], ["up", 83], ["up", 16], ["up", 17]]
        scenarios["main_chain"].update(
            click_check=dict(status="PASS", inside=True, action_id="mock-click", screen_received=[20, 30]),
            shortcut_before_execution=dict(status="available", released=True),
            key_check=dict(status="PASS", action_id="mock-key", received=edges, queued=edges),
            source_kind="assembly" if name == "stage2-window" else "handwritten",
            observed=dict(action_ids=["mock-click", "mock-key"], calls=[["parent"], ["parent", "child"]]),
            window=dict(first=dict(keys=edges[:2]), keys=edges, settled=True, overflow=False,
                        snapshot=dict(held=[]), receiver=dict(queued_held=[]),
                        queue=[dict(direction=d, vk=k) for d, k in edges]))
        empty = dict(keys=[], clicks=[], ups=[], queue=[], settled=True, overflow=False,
                     snapshot=dict(held=[], monotonic_ns=3), receiver=dict(queued_held=[]))
        stop_edges = edges[:2] + edges[-2:]
        held = dict(status="PASS", execution_id="held", stop_ns=2, terminal=dict(status="cancelled"),
                    before_stop=dict(keys=edges[:2], snapshot=dict(held=[16, 17], monotonic_ns=1)),
                    logs=[dict(event="stage2_trace", message=m, execution_id="held", details=dict(kind="key"))
                          for m in ("attempt", "attempt", "lease_released")],
                    after=dict(empty, keys=stop_edges, queue=[dict(direction=d, vk=v) for d, v in stop_edges]))
        for key in ("outside_start", "covered_start", "lost_focus", "move_paused"):
            outside = key == "outside_start"
            moved = key == "move_paused"
            rejected = outside or key == "covered_start"
            guard = dict(hwnd=1, cursor_owner=1, buttons=[], stage=dict(foreground=1))
            case = scenarios[key] = dict(status="PASS", execution_id=key, window=empty,
                observed=dict(samples=2 if moved else 1, releases=2 if moved else 1, clicks=0, button_ups=0,
                              key_edges=0, attempts=int(rejected), action_ids=["action"] if rejected else []),
                terminal=dict(status="completed" if moved else "failed" if outside else "cancelled"),
                paused=dict(status="paused"), guard=guard, guard_after=guard, guard_restored=guard)
            if rejected:
                case.update(bounds_checks=[dict(before=dict(cursor_inside=not outside, target_inside=True))],
                            logs=[dict(event="input_action", details=dict(action_id="action", dispatched=False,
                                error_code="REGION_LIMIT_VIOLATION" if outside else "WINDOW_UNAVAILABLE"))])
            if moved:
                case["terminal"]["result"] = dict(frame_id="3", geometry_revision=3)
                case.update(resume_ns=2, before=dict(client_origin=[1, 2]), moved=dict(snapshot=dict(client_origin=[3, 2])),
                            logs=[dict(event="stage2_trace", message="capture", details=dict(
                                geometry_revision=i, origin={"x": i, "y": 2}, monotonic_ns=i, frame_id=str(i))) for i in (1, 3)])
        save(folder / "stage2-window/stage2_window_report.json",
             dict(status="PASS", held_key_cancel=held, scenarios=scenarios,
                  cleanup=dict(host_closed=True, worker_exit=0, cursor=True, foreground=True, held=[],
                               cursor_expected=[5, 6], cursor_after=[5, 6]),
                  shortcut_before_host=dict(status="available", released=True)))
    else:
        raise AssertionError(name)
    (folder / "commands.log").write_text(log, encoding="utf8")


class ReceiptTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.base = self.root / "reports/test-delivery/20261212-120000-abcdef"
        self.base.mkdir(parents=True)

    def plan(self, items, names=None):
        return receipt.plan(self.root, self.base.name, items, names or delivery.select(items),
                            delivery.JOBS, delivery.GROUPS, delivery.LIMITS)

    def finish(self, report, row, state="DONE", reason="ok", code=0):
        row["started"] = receipt.now()
        receipt.finish_job(report, row, self.base, state, reason, 1.24, code, delivery.UI, delivery.MODES)

    def review(self, path):
        out = io.StringIO()
        with redirect_stdout(out):
            rc = receipt.review(path, self.root, delivery.select, delivery.GROUPS)
        return rc, out.getvalue()

    def test_preview_and_invalid_options_do_not_start_a_batch(self):
        save(self.root / "tools/current-tests.json", ["055", "055"])
        with (patch.object(delivery, "ROOT", self.root),
              patch.object(delivery, "Batch", side_effect=AssertionError("unexpected batch")),
              patch.object(delivery.os, "chdir", side_effect=AssertionError("unexpected chdir")),
              redirect_stdout(io.StringIO()) as output, redirect_stderr(io.StringIO())):
            with patch.object(sys, "argv", ["test_delivery.py"]):
                self.assertEqual(delivery.main(), 0)
            self.assertIn("合计 2 项，其中 1 项占用桌面", output.getvalue())
            self.assertIn("仅预览", output.getvalue())
            for args in (["--ru"], ["--open-report"], ["--review", "x", "--run"]):
                with patch.object(sys, "argv", ["test_delivery.py", *args]), self.assertRaises(SystemExit) as exc:
                    delivery.main()
                self.assertEqual(exc.exception.code, 2)

    def test_repair_card_plan_and_long_job_selection(self):
        cards = [f"{i:03d}" for i in range(46, 58)]
        rows = self.plan(cards)["jobs"]
        self.assertEqual({c for r in rows for c in r["cards"]}, set(cards))
        for row in rows:
            self.assertTrue(row["tests"], row)
            self.assertFalse(row["package"], row)
            self.assertEqual(row["cards"], [c for c in cards if row["name"] in delivery.GROUPS[c]])
        self.assertEqual(set(delivery.select(["quick-rates", "rates", "load", "soak"])), {"rates", "soak"})
        self.assertEqual(delivery.select(["055"]), ["engine", "properties"])

    def test_native_summaries_before_log_tail_are_counted(self):
        report = self.plan(["native"])
        folder = self.base / "native"
        fixture(folder, "native")
        with (folder / "commands.log").open("a", encoding="utf8") as log:
            log.write("test example ... ok\n" * 2500)
            log.write("test result: ok. 2 passed; 0 failed; 1 ignored; 0 measured\nexit=0")
        row = report["jobs"][0]
        self.finish(report, row)
        self.assertEqual(row["status"], "PARTIAL")
        self.assertIn("6 项通过，1 项忽略", row["actual"])

    def test_variable_retest_and_missing_preview(self):
        items = ["variables-retest"]
        report = self.plan(items)
        self.assertEqual([j["name"] for j in report["jobs"]], ["engine", "variables-ui"])
        engine, ui = report["jobs"]
        self.assertEqual(engine["cards"], ["086", "087"])
        self.assertEqual(ui["cards"], list(delivery.VARIABLE_CARDS))
        command, = delivery.commands("engine", self.base, self.base, items=items)
        self.assertEqual(len(command[len(delivery.PY) + 3:]), 4)
        self.assertTrue(any(c.endswith(".test_variable_counters_by_root_iteration_and_child") for c in command))
        folder = self.base / "variables-ui"
        fixture(folder, "variables-ui")
        path = folder / "window/ui_remediation_receipt.json"
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        data["previews"][0]["actual"] = ""
        save(path, data)
        self.finish(report, ui)
        self.assertEqual(ui["status"], "PARTIAL")

    def test_variable_selection_and_source_binding(self):
        report = self.plan(list(delivery.VARIABLE_CARDS))
        jobs = {row["name"]: row for row in report["jobs"]}
        self.assertEqual(set(jobs), {"engine", "native", "assembly", "variables-ui"})
        self.assertTrue(all(row["tests"] == ["TEST-027"] for row in jobs.values()))
        self.assertEqual(jobs["native"]["cards"], ["086"])
        folder = self.base / "variables-ui"
        fixture(folder, "variables-ui")
        (folder / "window/variables.lua").write_bytes(b"-- changed")
        self.finish(report, jobs["variables-ui"])
        self.assertEqual(jobs["variables-ui"]["status"], "FAILED")

    def test_driver_formats(self):
        report = self.plan(list(delivery.JOBS), list(delivery.JOBS))
        for row in report["jobs"]:
            with self.subTest(name=row["name"]):
                fixture(self.base / row["name"], row["name"])
                self.finish(report, row)
                self.assertEqual(row["status"], "DONE", row)
                self.assertNotEqual(row["actual"], "ok")

    def test_flow_navigation_cannot_be_replaced_by_execution_success(self):
        folder = self.base / "flow-ui"
        fixture(folder, "flow-ui")
        path = folder / "window/ui_remediation_receipt.json"
        original = path.read_text(encoding="utf-8-sig")
        for phase, update, expected in (
            ("duplicate", {}, "PARTIAL"), ("duplicate", {"row": 15}, "FAILED"),
            ("expand", {"collapsed": True}, "FAILED"), ("home", {"row": 22}, "FAILED"),
            ("home", {"marker": False}, "FAILED"), ("duplicate", {"in_list": False}, "FAILED"),
            ("duplicate", {"foreground": False}, "FAILED"), ("collapse", {"owned": False}, "FAILED"),
            ("duplicate", {"chain": ["ControlType.List/Other"]}, "FAILED")
        ):
            with self.subTest(phase=phase, update=update):
                data = json.loads(original)
                if update:
                    data["assembly_navigation"][phase].update(update)
                else:
                    del data["assembly_navigation"][phase]
                save(path, data)
                report = self.plan(["flow-ui"])
                row = report["jobs"][0]
                self.finish(report, row)
                self.assertEqual(row["status"], expected, row)

    def test_flow_execution_source_and_missing_control(self):
        folder = self.base / "flow-ui"
        fixture(folder, "flow-ui")
        path = folder / "window/flow-execution.json"
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        for run, key, value, status in (("control", "execution_id", None, "PARTIAL"),
                                         ("control", "script_id", "saved", "FAILED"),
                                         ("debug", "sha256", "wrong", "FAILED")):
            with self.subTest(run=run, key=key):
                original = data["runs"][run][key]
                data["runs"][run][key] = value
                save(path, data)
                data["runs"][run][key] = original
                report = self.plan(["flow-ui"])
                self.finish(report, report["jobs"][0])
                self.assertEqual(report["jobs"][0]["status"], status)

    def test_syntax_result_must_belong_to_the_current_draft(self):
        for name in ("assembly-ui", "flow-ui"):
            report = self.plan([name])
            row, = report["jobs"]
            fixture(self.base / name, name)
            path = self.base / name / "window/ui_remediation_receipt.json"
            data = json.loads(path.read_text("utf-8-sig"))
            self.finish(report, row)
            self.assertEqual(row["status"], "DONE")
            data["syntax_checks"][0]["unchanged"] = False
            save(path, data)
            self.finish(report, row)
            self.assertEqual(row["status"], "FAILED")
            del data["syntax_checks"]
            save(path, data)
            self.finish(report, row)
            self.assertEqual(row["status"], "PARTIAL")

    def test_window_requires_negative_and_stop_evidence(self):
        report = self.plan(["stage2-window"])
        row, = report["jobs"]
        folder = self.base / row["name"]
        fixture(folder, row["name"])
        path = folder / "stage2-window/stage2_window_report.json"
        data = json.loads(path.read_text("utf-8-sig"))
        cases, held = data["scenarios"], data["held_key_cancel"]
        for obj, key, value in (
                (cases["outside_start"]["logs"][0]["details"], "dispatched", True),
                (cases["covered_start"]["guard_after"], "buttons", [513]),
                (cases["lost_focus"]["observed"], "attempts", 1),
                (cases["move_paused"]["logs"][1]["details"], "geometry_revision", 1),
                (cases["move_paused"]["before"], "client_origin", [0, 2]),
                (cases["move_paused"]["moved"]["snapshot"], "client_origin", [3, 4]),
                (cases["move_paused"]["terminal"]["result"], "frame_id", "1"),
                (held["after"]["receiver"], "queued_held", [17]),
                (held["after"], "keys", held["after"]["keys"][:-1]),
                (held, "logs", held["logs"][:-1])):
            with self.subTest(key=key):
                old, obj[key] = obj[key], value
                save(path, data)
                self.finish(report, row)
                self.assertEqual(row["status"], "FAILED")
                obj[key] = old
        for obj, key in ((cases, "covered_start"), (data["cleanup"], "cursor_after")):
            old = obj.pop(key)
            save(path, data)
            self.finish(report, row)
            self.assertEqual(row["status"], "PARTIAL")
            obj[key] = old

    def test_window_binds_winui_revisions_and_calls(self):
        report = self.plan(["stage2-window"])
        row, = report["jobs"]
        folder = self.base / row["name"]
        fixture(folder, row["name"])
        path = folder / "stage2-window/stage2_window_report.json"
        data = json.loads(path.read_text("utf-8-sig"))
        main = data["scenarios"]["main_chain"]
        legacy = data["scenarios"]["legacy_recording_roundtrip"]["sources"]
        self.finish(report, row)
        self.assertEqual(row["status"], "DONE")
        for parent, key, value in ((main["sources"]["parent"], "revision", 2),
                                   (main["sources"]["child"], "id", "other"),
                                   (main["observed"], "calls", [["parent"]]),
                                   (legacy["recording"], "id", "other")):
            with self.subTest(key=key):
                old, parent[key] = parent[key], value
                save(path, data)
                self.finish(report, row)
                self.assertEqual(row["status"], "FAILED")
                parent[key] = old
        save(path, data)
        (folder / "window/child-saved.lua").write_bytes(b"modified")
        self.finish(report, row)
        self.assertEqual(row["status"], "FAILED")
        (folder / "window/ui_remediation_receipt.json").unlink()
        self.finish(report, row)
        self.assertEqual(row["status"], "MISSING")

    def test_stage2_desktop_timeout_leaves_following_inputs_unstarted(self):
        items = ["flow-ui", "stage2-diagnostic", "stage2-window"]
        with patch.object(delivery, "ROOT", self.root), redirect_stdout(io.StringIO()):
            batch = delivery.Batch(items)
            with patch.object(batch, "execute", side_effect=delivery.subprocess.TimeoutExpired(["mock"], 2)) as run:
                self.assertEqual(batch.run(delivery.select(items)), 1)
            run.assert_called_once_with("flow-ui")
            self.assertEqual([r["status"] for r in batch.report["jobs"]], ["FAILED", "NOT_RUN", "NOT_RUN"])
            self.assertIn("无法确认", batch.report["jobs"][0]["actual"])

    def test_diagnostic_failure_blocks_second_input(self):
        items = ["stage2-window", "stage2-diagnostic"]
        self.assertEqual(delivery.select(items), items[::-1])
        seed, ui, run = delivery.commands("stage2-window", self.base, self.root)
        self.assertEqual(seed[-1], "stage2-sources")
        self.assertEqual(seed[-2], ui[ui.index("-Seed") + 1])
        self.assertEqual(seed[-2], run[run.index("--seed") + 1])
        self.assertEqual(ui[ui.index("-Contract") + 1], delivery.CONTRACT)
        with patch.object(delivery, "ROOT", self.root), redirect_stdout(io.StringIO()):
            batch = delivery.Batch(items)
            with patch.object(batch, "execute", side_effect=delivery.Blocked("mock")) as run:
                self.assertEqual(batch.run(delivery.select(items)), 1)
            run.assert_called_once_with("stage2-diagnostic")
            self.assertEqual([r["status"] for r in batch.report["jobs"]], ["BLOCKED", "BLOCKED"])

    def test_only_pre_host_conflict_allows_independent_window(self):
        key = "stage2-diagnostic/stage2-window/stage2_window_report.json"
        path = self.base / key
        row = dict(status="BLOCKED", exit_code=2, evidence={})
        main = dict(status="BLOCKED", step="before host", reason="1409")
        probe = dict(status="occupied", winerror=1409)
        report = dict(status="BLOCKED", diagnostic=True, environment={}, cleanup=dict(not_started=True),
                      scenarios=dict(main_chain=main), shortcut_before_host=probe)

        def collect():
            save(path, report)
            row["evidence"][key] = hashlib.sha256(path.read_bytes()).hexdigest()
            return delivery.independent_window_input(self.base, row)

        sha = collect()
        self.assertEqual(sha, row["evidence"][key])
        seed, ui, run = delivery.commands("stage2-window", self.base, self.root, blocked_diagnostic=sha)
        self.assertEqual(run[-2:], ["--blocked-diagnostic-sha256", sha])
        self.assertNotIn("--diagnostic", run)
        path.write_bytes(b"changed")
        self.assertIsNone(delivery.independent_window_input(self.base, row))
        for obj, field, value in ((row, "exit_code", 1), (row, "status", "FAILED"),
                                  (report, "cleanup", {}), (report, "diagnostic", False),
                                  (probe, "status", "unknown"), (probe, "winerror", 5),
                                  (main, "step", "shortcut preflight"), (main, "execution_id", "ran"),
                                  (report, "hwnd", 123), (main, "window", {"clicks": [[1, 2]]})):
            with self.subTest(field=field):
                old = obj.copy()
                obj[field] = value
                self.assertIsNone(collect())
                obj.clear()
                obj.update(old)

    def test_conflict_continues_with_same_batch_evidence_only(self):
        items = ["stage2-diagnostic", "stage2-window"]
        key = "stage2-diagnostic/stage2-window/stage2_window_report.json"

        def simulate(name, *, blocked_diagnostic=None):
            if name == "stage2-diagnostic":
                save(batch.out / key, dict(
                    status="BLOCKED", diagnostic=True, cleanup=dict(not_started=True), environment={},
                    scenarios=dict(main_chain=dict(status="BLOCKED", reason="1409", step="before host")),
                    shortcut_before_host=dict(status="occupied", winerror=1409)))
                (batch.out / name / "commands.log").write_text("exit=2", encoding="utf-8")
                raise delivery.subprocess.CalledProcessError(2, ["mock"])
            self.assertEqual(blocked_diagnostic, hashlib.sha256((batch.out / key).read_bytes()).hexdigest())
            raise delivery.Blocked("mock independent stage")

        with patch.object(delivery, "ROOT", self.root), redirect_stdout(io.StringIO()):
            batch = delivery.Batch(items)
            with patch.object(batch, "execute", side_effect=simulate) as run:
                self.assertEqual(batch.run(delivery.select(items)), 1)
            self.assertEqual(run.call_count, 2)
            self.assertIn("mock independent stage", batch.report["jobs"][1]["actual"])

    def test_independent_click_never_passes_the_main_chain(self):
        folder = self.base / "stage2-window"
        fixture(folder, "stage2-window")
        path = folder / "stage2-window/stage2_window_report.json"
        data = json.loads(path.read_text("utf-8-sig"))
        data.update(status="BLOCKED", shortcut_before_host=dict(status="occupied", winerror=1409),
                    held_key_cancel=dict(status="BLOCKED"))
        cases = data["scenarios"]
        prior = cases["main_chain"]
        cases["main_chain"] = dict(status="BLOCKED", reason="1409", step="before host")
        child = cases["child_click"] = dict(status="PASS", source_kind="assembly", execution_id="child-run",
            sources={"child": prior["sources"]["child"]}, key_check={"status": "PASS"},
            observed=dict(calls=[["child"]], action_ids=["mock-click"], clicks=1, button_ups=1,
                          samples=2, releases=2, key_edges=0),
            click_check=dict(prior["click_check"], target=[20, 30]))
        (path.parent / "child_click-child.lua").write_bytes((folder / "window/child-saved.lua").read_bytes())
        report = self.plan(["stage2-window"])
        row, = report["jobs"]
        save(path, data)
        self.finish(report, row, "FAILED", "exit 1", 1)
        self.assertEqual(row["status"], "BLOCKED")
        self.assertIn("独立子脚本单击 PASS", row["actual"])
        self.assertIn("5/5", row["actual"])
        for obj, field, value in ((data, "status", "PASS"), (cases["main_chain"], "execution_id", "unsafe"),
                                  (child["observed"], "key_edges", 1), (child["observed"], "clicks", 2),
                                  (child["click_check"], "target", [20, 31]), (child, "status", "FAIL"),
                                  (child["sources"]["child"], "revision", 2)):
            with self.subTest(field=field):
                old = obj.copy()
                obj[field] = value
                save(path, data)
                self.finish(report, row, "FAILED", "exit 1", 1)
                self.assertEqual(row["status"], "FAILED")
                obj.clear()
                obj.update(old)

    def test_txt_mismatch_remains_a_failure_with_blocked_main(self):
        folder = self.base / "stage2-window"
        fixture(folder, "stage2-window")
        path = folder / "stage2-window/stage2_window_report.json"
        data = json.loads(path.read_text(encoding="utf-8-sig"))
        data["scenarios"]["timeout"]["txt"]["authorized"] = False
        save(path, data)
        report = self.plan(["stage2-window"])
        row = report["jobs"][0]
        self.finish(report, row)
        self.assertEqual(row["status"], "PARTIAL")
        data["scenarios"]["timeout"]["txt"]["authorized"] = True
        data["scenarios"]["main_chain"] = dict(status="BLOCKED")
        data["status"] = "BLOCKED"
        save(path, data)
        (path.parent / "readonly.txt").write_bytes(b"changed")
        self.finish(report, row, "FAILED", "exit 1", 1)
        self.assertEqual(row["status"], "FAILED")
        self.assertIn("TXT", row["actual"])

    def test_one_file_roundtrip_and_missing_or_changed_originals(self):
        report = self.plan(["055"])
        for row in report["jobs"]:
            fixture(self.base / row["name"], row["name"])
            self.finish(report, row)
        path = receipt.write(report, self.root, self.base, 2.48)
        upload = self.root / "reports/renamed.html"
        upload.write_bytes(path.read_bytes())
        rc, output = self.review(upload)
        self.assertEqual(rc, 0, output)
        self.assertIn("055", output)
        self.assertIn("TEST-007 TEST-025", output)
        self.assertIn("模拟观察", output)
        self.assertEqual(self.review(Path(report["batch"])), (rc, output))
        self.assertEqual(receipt.read(path), report)
        self.assertIn("window/final.png", path.read_text("utf8"))
        (self.base / "engine/commands.log").write_text("different", encoding="utf8")
        (self.base / "properties/window/final.png").unlink()
        (self.root / "source.py").write_text("# new revision")
        rc, output = self.review(upload)
        self.assertEqual(rc, 1)
        for text in ("当前源码基线", "缺件 properties/window/final.png", "文件已变化 engine/commands.log"):
            self.assertIn(text, output)

    def test_partial_failure_incomplete_and_blocked(self):
        report = self.plan(["cancel", "properties", "assembly", "input"])
        rows = {r["name"]: r for r in report["jobs"]}
        for name in ("cancel", "assembly", "properties"):
            fixture(self.base / name, name)
        save(self.base / "cancel/window/ui_remediation_receipt.json",
             dict(scenario="cancel", status="PARTIAL", unobserved=["颜色取消先到"]))
        self.finish(report, rows["cancel"], "PARTIAL", "退出码 3", 3)
        self.assertIn("颜色取消先到", rows["cancel"]["actual"])
        save(self.base / "assembly/assembly/results.json",
             [dict(name="script", status="FAIL", error="</script><img src=x>")])
        self.finish(report, rows["assembly"])
        self.assertEqual(rows["assembly"]["status"], "FAILED")
        (self.base / "properties/window/ui_remediation_receipt.json").unlink()
        self.finish(report, rows["properties"])
        self.assertEqual(rows["properties"]["status"], "MISSING")
        self.finish(report, rows["input"], "BLOCKED", "桌面锁定", None)
        path = receipt.write(report, self.root, self.base, 5)
        self.assertNotIn("<img src=x>", path.read_text("utf8"))
        rc, out = self.review(path)
        self.assertEqual(rc, 1)
        self.assertIn("桌面锁定", out)
        self.assertIn("颜色取消先到", out)

    def test_interruption_preserves_all_rows_and_never_invokes_commands(self):
        items = ["storage", "assembly", "input"]
        def simulate(name):
            if name == "assembly":
                raise KeyboardInterrupt
            fixture(batch.out / name, name)
        with patch.object(delivery, "ROOT", self.root), patch.object(
                delivery.Batch, "invoke", side_effect=AssertionError("unexpected command")), redirect_stdout(io.StringIO()):
            batch = delivery.Batch(items)
            with patch.object(batch, "execute", side_effect=simulate):
                self.assertEqual(batch.run(delivery.select(items)), 130)
        path, = batch.out.glob("*.html")
        data = receipt.read(path)
        self.assertEqual([r["status"] for r in data["jobs"]], ["DONE", "STOPPED", "NOT_RUN"])
        self.assertNotIn("文件已变化", self.review(path)[1])

    def test_absent_original_and_truncated_attachment(self):
        report = self.plan(["properties"])
        fixture(self.base / "properties", "properties")
        self.finish(report, report["jobs"][0])
        path = receipt.write(report, self.root, self.base, 1)
        upload = path.rename(self.root / "reports/upload.html")
        rc, output = self.review(upload)
        self.assertEqual(rc, 1)
        self.assertIn("本机没有同批原报告", output)
        self.assertIn("模拟观察", output)
        upload.write_text(upload.read_text("utf8").split("</script>")[0], encoding="utf8")
        with self.assertRaisesRegex(ValueError, "不完整"):
            receipt.read(upload)

    def test_cli_review_never_starts_or_submits(self):
        report = self.plan(["storage"])
        fixture(self.base / "storage", "storage")
        self.finish(report, report["jobs"][0])
        path = receipt.write(report, self.root, self.base, 1)
        before = {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file()}
        with (patch.object(delivery, "ROOT", self.root),
              patch.object(delivery.Batch, "run", side_effect=AssertionError("unexpected batch")),
              patch.object(sys, "argv", ["test_delivery.py", "--review", str(path)]),
              redirect_stdout(io.StringIO())):
            self.assertEqual(delivery.main(), 0)
        self.assertEqual(before, {p: p.read_bytes() for p in self.root.rglob("*") if p.is_file()})

    def test_batch_and_artifact_association(self):
        report = self.plan(["models"])
        fixture(self.base / "models", "models")
        self.finish(report, report["jobs"][0])
        report["artifacts"]["automation-v2"] = dict(path="dist/missing.zip", sha256="0"*64)
        (self.root / "changed").touch()
        path = receipt.write(report, self.root, self.base, 1)
        rc, output = self.review(path)
        self.assertEqual(rc, 1)
        self.assertIn("候选包缺失", output)
        self.assertIn("运行期间", output)
        path.write_text(path.read_text("utf8").replace(self.base.name, "../bad"), encoding="utf8")
        with self.assertRaises(ValueError):
            receipt.read(path)

    def test_mixed_results_and_no_false_success_on_timeout(self):
        items = ["storage", "engine", "execution", "navigation", "stop"]
        def simulate(name):
            if name == "storage":
                raise delivery.Blocked("未就绪")
            if name == "engine":
                raise delivery.subprocess.TimeoutExpired(["mock"], 2)
            fixture(batch.out / name, name)
            if name == "execution":
                raise delivery.subprocess.CalledProcessError(1, ["mock"])
            if name == "navigation":
                save(batch.out / name / "window/ui_remediation_receipt.json",
                     dict(scenario=name, status="PARTIAL", unobserved=["缺焦点观察"]))
                raise delivery.subprocess.CalledProcessError(3, ["mock"])
        with patch.object(delivery, "ROOT", self.root), redirect_stdout(io.StringIO()):
            batch = delivery.Batch(items)
            with patch.object(batch, "execute", side_effect=simulate):
                self.assertEqual(batch.run(delivery.select(items)), 1)
        path, = batch.out.glob("*.html")
        data = receipt.read(path)
        self.assertEqual([r["status"] for r in data["jobs"]], ["BLOCKED", "FAILED", "FAILED", "PARTIAL", "DONE"])
        self.assertIn("超过", data["jobs"][1]["actual"])
        self.assertIn("缺焦点观察", data["jobs"][3]["actual"])
        self.assertEqual(self.review(path)[0], 1)

    def test_independent_automation_plans(self):
        for suite, lo, hi in (("targets", 93, 101), ("actions", 102, 110)):
            items = [f"{i:03}" for i in range(lo, hi + 1)]
            with self.subTest(suite=suite):
                report = self.plan(items)
                self.assertEqual(report["suite"], delivery.SUITE_NAMES[suite])
                for row in report["jobs"]:
                    self.assertEqual(set(row["cards"]), set(items))
                commands = {name: list(delivery.commands(name, self.base, self.root, items=items))
                            for name in delivery.select(items)}
                self.assertNotIn("migration", commands)
                self.assertEqual(commands["assembly"][0][-2], "assembly-" + suite)
                self.assertEqual(commands["automation-ui"][-1][-2:], ["-Suite", suite])
                self.assertEqual(commands["input"][-1][-2:], ["--suite", suite])
                self.assertEqual(len(commands["input"]), 1 if suite == "targets" else 2)
                self.assertEqual(len(commands["engine"]), 2 if suite == "targets" else 1)
                self.assertEqual("test_drag_targets" in str(commands["engine"]), suite == "actions")
                self.assertEqual("test_png_output" in str(commands["engine"]), suite == "targets")
        with patch.object(sys, "argv", ["test_delivery.py", "093", "102"]), redirect_stderr(io.StringIO()):
            with self.assertRaises(SystemExit) as refused:
                delivery.main()
            self.assertEqual(refused.exception.code, 2)
        items = ["migration-046"]
        self.assertEqual(delivery.select(items), ["migration"])
        self.assertEqual(self.plan(items)["jobs"][0]["cards"], ["046"])
        cmd = next(delivery.commands("migration", self.base, self.root, items=items))
        self.assertEqual(cmd[-1], "046")

    def test_one_card_shortcuts_and_duplicate_selection(self):
        report = self.plan(["051", "053", "051"])
        rows = {r["name"]: r for r in report["jobs"]}
        self.assertEqual(len(report["jobs"]), len(rows))
        self.assertEqual(rows["execution"]["cards"], ["051", "053"])
        self.assertEqual(self.plan(["properties"])["jobs"][0]["cards"], ["055"])

    def test_stage2_diagnostic_requires_all_edges(self):
        report = self.plan(["stage2-diagnostic"])
        row, = report["jobs"]
        self.assertEqual(row["cards"], ["078", "080"])
        self.assertEqual(row["tests"], ["TEST-028", "TEST-029"])
        folder = self.base / row["name"]
        fixture(folder, row["name"])
        self.finish(report, row)
        self.assertEqual(row["status"], "DONE")
        path = folder / "stage2-window/stage2_window_report.json"
        data = json.loads(path.read_text("utf-8-sig"))
        scenario = data["scenarios"]["main_chain"]
        window = scenario["window"]
        for parent, key, value in (
                (scenario, "source_kind", "assembly"), (window, "overflow", True), (window["snapshot"], "held", [17]),
                (window["receiver"], "queued_held", [83]), (window["first"], "keys", [["up", 83]]),
                (scenario["observed"], "action_ids", ["other", "mock-key"]),
                (data["cleanup"], "cursor", False), (data["shortcut_before_host"], "released", False)):
            with self.subTest(key=key):
                old, parent[key] = parent[key], value
                save(path, data)
                self.finish(report, row)
                self.assertEqual(row["status"], "PARTIAL")
                parent[key] = old
        queue = scenario["window"]["queue"]
        scenario["window"]["queue"] = queue[:2] + queue[3:]
        save(path, data)
        self.finish(report, row)
        self.assertEqual(row["status"], "PARTIAL")
        scenario["window"]["queue"] = queue
        scenario["window"]["keys"] = scenario["window"]["first"]["keys"]
        save(path, data)
        self.finish(report, row)
        self.assertEqual(row["status"], "PARTIAL")
        scenario.update(status="FAIL", step="window key edges")
        save(path, data)
        self.finish(report, row, "FAILED", "exit 1", 1)
        self.assertEqual(row["status"], "FAILED")
        self.assertIn("末读 2/6", row["actual"])
        scenario["window"]["keys"] = [*scenario["window"]["first"]["keys"], ["up", 83], ["up", 16], ["up", 17]]
        save(path, data)
        self.finish(report, row, "FAILED", "exit 1", 1)
        self.assertEqual(row["status"], "FAILED")
        self.assertIn("缺 S↓", row["actual"])
        self.assertIn("队列与窗口过程键序不同", row["actual"])
        scenario["window"]["queue"] = queue[:2] + queue[3:]
        save(path, data)
        self.finish(report, row, "FAILED", "exit 1", 1)
        self.assertIn("出队时键序已不完整", row["actual"])
        save(path, dict(status="BLOCKED", shortcut_before_host=dict(status="occupied", winerror=1409),
                        scenarios=dict(main_chain=dict(status="BLOCKED", reason="未启动主链"))))
        self.finish(report, row, "FAILED", "exit 2", 2)
        self.assertEqual(row["status"], "BLOCKED")
        self.assertIn("宿主启动前 已占用", row["actual"])
        data.update(status="BLOCKED", scenarios={"main_chain": dict(
            status="BLOCKED", reason="Ctrl+Shift+S 已被注册，未启动主链",
            shortcut_before_execution=dict(status="occupied", winerror=1409))})
        save(path, data)
        self.finish(report, row, "FAILED", "exit 1", 1)
        self.assertEqual(row["status"], "BLOCKED")
        self.assertIn("1409", row["actual"])

    def test_stage2_selection_modules_and_stage2_window_observations(self):
        self.assertEqual(delivery.select(["stage2"]), ["engine", "assembly", "flow-ui", "stage2-window"])
        self.assertEqual(delivery.select(["080"]), ["engine", "assembly", "flow-ui", "stage2-window"])
        cmds = list(delivery.commands("engine", self.base / "engine", self.base / "work", items=["stage2", "076", "080"]))
        modules = cmds[0][4:]
        self.assertIn("backend.tests.test_flow_phase2", modules)
        self.assertEqual(len(modules), len(set(modules)))
        core = self.plan(["stage2-core"])
        self.assertEqual([r["name"] for r in core["jobs"]], ["engine", "assembly"])
        self.assertTrue(all(not delivery.JOBS[r["name"]].desktop for r in core["jobs"]))
        for row in core["jobs"]:
            self.assertEqual(row["cards"], [f"{n:03}" for n in range(68, 84)])
        self.assertEqual(list(delivery.commands("engine", self.base / "engine", self.base / "work",
                                                items=["stage2-core"])), cmds)
        report = self.plan(["080"])
        for row in report["jobs"]:
            self.assertEqual(row["cards"], ["080"])
            self.assertEqual(row["tests"], ["TEST-028", "TEST-029"])
        stage2_report = self.plan(["stage2"])
        stage2_rows = {r["name"]: r for r in stage2_report["jobs"]}
        for row in stage2_rows.values():
            fixture(self.base / row["name"], row["name"])
        save(self.base / "stage2-window/stage2-window/stage2_window_report.json",
             dict(status="FAIL", error="timeout", scenarios=dict(main_chain=dict(status="NOT_RUN"))))
        self.finish(stage2_report, stage2_rows["stage2-window"])
        self.assertEqual(stage2_rows["stage2-window"]["status"], "FAILED")
        save(self.base / "stage2-window/stage2-window/stage2_window_report.json",
             dict(status="PARTIAL", scenarios=dict(main_chain=dict(status="NOT_RUN"))))
        self.finish(stage2_report, stage2_rows["stage2-window"])
        self.assertEqual(stage2_rows["stage2-window"]["status"], "PARTIAL")


if __name__ == "__main__":
    unittest.main()
