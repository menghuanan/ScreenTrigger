"""Execute the actual form or contract output with a real VM and an isolated input port."""
import hashlib
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[3]))
from backend.tests.test_execution_runtime import ExecutionRuntime


def verify(folder, ui, report):
    case = ExecutionRuntime()
    try:
        case.setUp()
        raw = (folder / "variables.lua").read_bytes()
        report["sha256"] = hashlib.sha256(raw).hexdigest()
        source = raw.decode("utf-8")
        if ui:
            receipt = json.loads((folder / "ui_remediation_receipt.json").read_text(encoding="utf-8-sig"))
            case.assertEqual(receipt["checks"]["variables"]["sha256"], report["sha256"])
            case.assertIn("for i, item in ipairs(", source)
            source += "\nreturn {pixel,parts,orderNo,runCount,size}"
            expected = [-115, ["甲", "", "乙"], "AB-123", 5, 3]
        else:
            expected = [-223, -230, 6, 2, "中%1🙂%%1", ["a", "", "中", ""], "🙂", "", "中🙂",
                        "AB-123", ["45.60"], 5, 2, 3, ["甲", None, "乙"], [None, "乙"], "乙", 2, [], ["甲", "乙", "丙"]]
        script = case.save(source)
        state = case.await_state(case.start(script, mode="count", iterations=5), timeout=35)
        report.update(state=state, expected=expected)
        case.assertEqual(state["status"], "completed", state)
        case.assertEqual(state["result"], expected)
        if not ui:
            errors = ["除数不能为零", "有限数值", "下标越界", "坐标空间不符"]
            report["rejections"] = []
            for i, reason in enumerate(errors):
                bad = case.save((folder / f"reject-{i}.lua").read_text(encoding="utf-8"))
                rejected = case.await_state(case.start(bad))
                report["rejections"].append(rejected)
                case.assertEqual(rejected["status"], "failed", rejected)
                case.assertIn(reason, rejected["error"]["message"])
            child = case.save(source)
            parent = case.save(f'local values=call_script("{child}"); return {{values[19],values[15]}}')
            result = case.await_state(case.start(parent), "completed", timeout=10)
            case.assertEqual(result["result"], [[], ["甲", None, "乙"]])
            report["child"] = result
        case.assertEqual(case.input.actions, [])
        report["verified"] = True
    finally:
        case.doCleanups()


if __name__ == "__main__":
    folder = Path(sys.argv[1])
    report = {"verified": False}
    try:
        verify(folder, "--ui" in sys.argv, report)
    finally:
        (folder / "variable-run.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
