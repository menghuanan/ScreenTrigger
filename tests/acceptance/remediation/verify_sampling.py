"""Check an isolated copy of the saved WinUI steps with deterministic pixels."""
import hashlib
import json
from pathlib import Path
import sys
from typing import Any

sys.path.insert(0, str(Path(__file__).resolve().parents[3]))
from backend.tests.test_execution_runtime import ExecutionRuntime


def verify(folder: Path, report: dict[str, Any]):
    case = ExecutionRuntime()
    try:
        case.setUp()
        raw = (folder / "sampling.lua").read_bytes()
        report["sha256"] = hashlib.sha256(raw).hexdigest()
        receipt = json.loads((folder / "ui_remediation_receipt.json").read_text(encoding="utf-8-sig"))
        case.assertEqual(report["sha256"], receipt["checks"]["sampling"]["sha256"])
        source = raw.decode("utf-8") + """
return {colorWait.condition_met, changed.status, changed.data.change_percent,
        stable.condition_met, stable.data.stable_ms, bar.data.progress_percent,
        bar.data.progress_percent >= 37, bar.count}
"""
        report["expected"] = [True, "timeout", 0, True, 200, 100, True, 0]
        state = case.await_state(case.start(case.save(source)), timeout=15)
        report["state"] = state
        case.assertEqual(state["status"], "completed", state)
        case.assertEqual(state["result"], report["expected"])
        case.assertEqual(case.input.actions, [])
        case.assertEqual(case.store.bytes_used, 0)
        report["verified"] = True
    finally:
        case.doCleanups()


if __name__ == "__main__":
    folder = Path(sys.argv[1])
    report = {"verified": False}
    try:
        verify(folder, report)
    finally:
        (folder / "sampling-run.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf8")
