"""Synthetic files only. No driver, desktop, application or real acceptance ledger."""
from contextlib import redirect_stderr, redirect_stdout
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
             dict(scenario=name, status="COMPLETED", steps=[dict(detail="模拟观察")], unobserved=[]))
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

    def test_driver_formats(self):
        report = self.plan(list(delivery.JOBS), list(delivery.JOBS))
        for row in report["jobs"]:
            with self.subTest(name=row["name"]):
                fixture(self.base / row["name"], row["name"])
                self.finish(report, row)
                self.assertEqual(row["status"], "DONE", row)
                self.assertNotEqual(row["actual"], "ok")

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

    def test_one_card_shortcuts_and_duplicate_selection(self):
        report = self.plan(["051", "053", "051"])
        rows = {r["name"]: r for r in report["jobs"]}
        self.assertEqual(len(report["jobs"]), len(rows))
        self.assertEqual(rows["execution"]["cards"], ["051", "053"])
        self.assertEqual(self.plan(["properties"])["jobs"][0]["cards"], ["055"])


if __name__ == "__main__":
    unittest.main()
