"""Execute only the generated contract artifact in a temporary root with a fake input port."""
import hashlib
import json
from pathlib import Path
import sys
from unittest.mock import Mock

sys.path.insert(0, str(Path(__file__).resolve().parents[3]))
from backend.tests.test_execution_runtime import ExecutionRuntime


def verify(folder, report):
    case = ExecutionRuntime()
    try:
        case.setUp()
        source = (folder / "data-tools.lua").read_bytes()
        report["sha256"] = hashlib.sha256(source).hexdigest()
        case.input.query_pointer = Mock(side_effect=[dict(x=-20, y=25), dict(x=120, y=90), dict(x=100, y=80)])
        state = case.await_state(case.start(case.save(source.decode("utf8"))))
        actions = [row[-1] for row in case.input.actions]
        report.update(state=state, actions=actions)
        case.assertEqual(state["status"], "completed", state)
        case.assertEqual(state["result"], [True, False, False, 1, 1])
        case.assertEqual([(a["kind"], a["x"], a["y"], a["duration_ms"]) for a in actions],
                         [("move", 400, -320, 2000), ("move", 120, 90, 0), ("move", -20, 25, 0)])
        restore = (folder / "reject-point.lua").read_text(encoding="utf8")
        report["rejections"] = []
        for value in ("nil", '{data={mode="background",point={x=0,y=0}}}'):
            script = case.save("local missingPoint=" + value + "\n" + restore)
            rejected = case.await_state(case.start(script))
            report["rejections"].append(rejected)
            case.assertEqual(rejected["status"], "failed", rejected)
            case.assertEqual(len(case.input.actions), 3)
        report["verified"] = True
    finally:
        case.doCleanups()


if __name__ == "__main__":
    folder = Path(sys.argv[1])
    report = {"verified": False}
    try:
        verify(folder, report)
    finally:
        (folder / "data-tools-run.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf8")
