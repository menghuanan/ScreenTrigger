"""TASK-115. Human-started check through the debug host and two real engines."""
import hashlib
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[3] / "tools/probes/windows"))
from verify_p1_runtime import Host


def verify(library, folder, work, report):
    writer = (folder / "shared-writer.lua").read_bytes()
    report["writer_sha256"] = hashlib.sha256(writer).hexdigest()
    host = Host(library, work)
    try:
        def start():
            status = host.call("start")
            host.session = status["session_id"]
            root = Path(host.request("get_config")["data_root"]).resolve()
            display = next(d for d in host.request("get_display_list")["displays"] if d["primary"])
            engine = dict(session_id=host.session, pid=status["pid"], data_root=str(root), display=display)
            report["engines"].append(engine)
            assert root == (work / "data").resolve() and engine["pid"] and host.session, engine
            return display["id"]

        def execute(label, script):
            eid = host.request("execute_script", script_id=script, display_id=display)["execution_id"]
            state = host.until(eid, "completed")
            report[label] = state
            return state["result"]

        display = start()
        a = host.save(writer.decode("utf8"))
        b = host.save("""
            assert(payload == nil and obj == nil and saved == nil)
            local v = variable_v2
            local copy = v("session","订单","read")
            assert(copy.present and copy.type=="object" and copy.value.nested[1]==false)
            copy.value.nested[1] = true
            copy.value.extra = "local"
            local ok,err = pcall(v,"session","订单","set",copy.value,0)
            assert(not ok and err.code=="CONFLICT" and err.details.revision==1)
            assert(v("execution","订单","read").revision==0)
            return {copy.value,err.code,err.details.revision}
        """)
        reader = host.save('return variable_v2("session","订单","read")')
        assert len({a, b, reader}) == 3
        assert execute("writer", a) == [False, 1, "object"]
        assert execute("copy", b) == [{"nested": [True, 0, None, []], "extra": "local"}, "CONFLICT", 1]
        original = execute("before_restart", reader)
        assert original["present"] is True and original["revision"] == 1
        assert original["value"] == {"nested": [False, 0, None, []]}
        assert original["value"]["nested"][0] is False and type(original["value"]["nested"][1]) is int
        report["stopped"] = host.call("stop")
        display = start()
        first, second = report["engines"]
        assert first["session_id"] != second["session_id"] and first["pid"] != second["pid"]
        # Reuse the saved script ID to rule out switching to a fresh catalog.
        fresh = execute("after_restart", reader)
        assert fresh == dict(present=False, type="missing", revision=0, request_id=None, value=None)
        report["verified"] = True
    finally:
        host.close()


if __name__ == "__main__":
    library, folder, work = map(Path, sys.argv[1:])
    report = {"verified": False, "engines": []}
    try:
        verify(library, folder, work, report)
    finally:
        (folder / "shared-run.json").write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf8")
