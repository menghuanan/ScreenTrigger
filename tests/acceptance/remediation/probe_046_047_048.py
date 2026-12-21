"""TASK-046 / TASK-047 / TASK-048 comprehensive real-host & storage verification probe."""
from __future__ import annotations

import ctypes as ct
import ctypes.wintypes as wt
import hashlib
import json
import os
import shutil
import subprocess
import sys
import time
from pathlib import Path

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO))
sys.path.insert(0, str(REPO / "tests" / "acceptance"))

from backend.capture.ports import RawImage
from backend.config import default_config
from backend.image.store import SessionImageStore
from backend.main import SidecarArgs, build_catalog_services
from backend.storage.root_inspect import stage_copy
from backend.storage.errors import StorageError

DLL_PATH = REPO / "dist" / "desktop" / "bin" / "ScreenTrigger.User" / "debug_win-x64" / "screen_trigger_lib.dll"
if not __debug__ or len(sys.argv) < 3 or set(sys.argv[3:]) - {"046", "047", "048"}:
    raise SystemExit("Expected a fresh work folder and receipt file, with assertions enabled")
OUT_ROOT = Path(sys.argv[1]).resolve()
RECEIPT_PATH = Path(sys.argv[2]).resolve()
if not OUT_ROOT.is_relative_to(REPO / "dist") or not RECEIPT_PATH.is_relative_to(REPO / "reports"):
    raise ValueError("Use isolated dist and reports paths")


Receive = ct.CFUNCTYPE(None, ct.c_void_p, ct.c_size_t)

GENERIC_READ = 0x80000000
GENERIC_WRITE = 0x40000000
FILE_SHARE_READ = 0x00000001
FILE_SHARE_WRITE = 0x00000002
FILE_FLAG_BACKUP_SEMANTICS = 0x02000000
OPEN_EXISTING = 3
INVALID_HANDLE_VALUE = ct.c_void_p(-1).value

kernel32 = ct.windll.kernel32
kernel32.CreateFileW.argtypes = [wt.LPCWSTR, wt.DWORD, wt.DWORD, ct.c_void_p, wt.DWORD, wt.DWORD, ct.c_void_p]
kernel32.CreateFileW.restype = wt.HANDLE
kernel32.CloseHandle.argtypes = [wt.HANDLE]
kernel32.LockFileEx.argtypes = [wt.HANDLE, wt.DWORD, wt.DWORD, wt.DWORD, wt.DWORD, ct.c_void_p]
kernel32.LockFileEx.restype = wt.BOOL


class OVERLAPPED(ct.Structure):
    _fields_ = [("Internal", ct.c_size_t), ("InternalHigh", ct.c_size_t),
                ("Offset", wt.DWORD), ("OffsetHigh", wt.DWORD), ("hEvent", ct.c_void_p)]


def lock_migration_file(lock_path: Path):
    h = kernel32.CreateFileW(str(lock_path), GENERIC_READ | GENERIC_WRITE, 0x7, None, 4, 0, None)
    assert h and h != INVALID_HANDLE_VALUE, f"CreateFileW failed for {lock_path}"
    ov = OVERLAPPED()
    ok = kernel32.LockFileEx(h, 0x2 | 0x1, 0, 1, 0, ct.byref(ov))
    assert ok, f"LockFileEx failed for {lock_path}"
    return h


def open_handle_no_delete(path: Path, write: bool = False):
    access = GENERIC_READ | (GENERIC_WRITE if write else 0)
    h = kernel32.CreateFileW(str(path), access, FILE_SHARE_READ, None, OPEN_EXISTING, 0, None)
    assert h and h != INVALID_HANDLE_VALUE, f"CreateFileW failed for {path}: {ct.GetLastError()}"
    return h


def open_dir_handle_no_delete(path: Path):
    h = kernel32.CreateFileW(
        str(path), 0x1, FILE_SHARE_READ | FILE_SHARE_WRITE, None, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, None
    )
    assert h and h != INVALID_HANDLE_VALUE, f"CreateFileW(dir) failed for {path}: {ct.GetLastError()}"
    return h


def tree_digest(root: Path) -> dict[str, str]:
    out = {}
    for p in sorted(root.rglob("*")):
        rel = p.relative_to(root).as_posix()
        if p.is_file():
            out[rel] = hashlib.sha256(p.read_bytes()).hexdigest()
        elif p.is_dir():
            out[rel + "/"] = "dir"
    return out


def build_dir_snapshot(root: Path) -> dict:
    dirs = []
    files = []
    total_bytes = 0
    for p in sorted(root.rglob("*")):
        rel = p.relative_to(root).as_posix()
        if p.is_dir():
            dirs.append(rel)
        elif p.is_file():
            data = p.read_bytes()
            total_bytes += len(data)
            files.append({
                "path": rel,
                "bytes": len(data),
                "sha256": hashlib.sha256(data).hexdigest(),
            })
    return {"dirs": sorted(dirs), "files": sorted(files, key=lambda e: e["path"]), "total_bytes": total_bytes}


def seed_full_library(root: Path, label: str, watermark: int, extra_files: int = 0) -> dict:
    root.mkdir(parents=True)
    cfg = default_config()
    cfg["revision"] = watermark
    cfg["recognition"]["default_frequency_hz"] = round(1.0 + (watermark % 5) * 0.5, 2)
    (root / "config.json").write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")
    images = SessionImageStore(f"seed-{label}")
    repo, targets, scripts = build_catalog_services(SidecarArgs(f"seed-{label}", data_dir=str(root)), images)
    try:
        color = bytes([(watermark * 31) % 250, (watermark * 57) % 250, (watermark * 83) % 250])
        ref = images.put(RawImage(24, 24, color * (24 * 24)), "png")
        tgt = targets.create_target({
            "name": f"Target-{label}",
            "image_id": ref.image_id,
            "anchor_condition_id": "anchor",
            "conditions": {"op": "all", "children": [{"id": "anchor", "type": "template", "params": {"threshold": 0.88}}]},
        })
        scr = scripts.save_script(f"Script-{label}", f"return {watermark}", [])
        if extra_files > 0:
            blob_dir = root / "history" / "bulk"
            blob_dir.mkdir(parents=True, exist_ok=True)
            for idx in range(extra_files):
                (blob_dir / f"f_{idx:04d}.txt").write_text(f"{label}-{idx}\n", encoding="utf-8")
        return {"target_id": tgt["id"], "script_id": scr["id"], "image_id": ref.image_id, "digest": tree_digest(root)}
    finally:
        repo.close()


def spawn_host_probe(dll: Path, data_dir: Path, start_engine: bool = False, *, check_conflict=False) -> dict:
    code = """
import ctypes as ct, json, os, sys
dll_path, data_dir, start_eng = sys.argv[1], sys.argv[2], sys.argv[3] == "1"
os.environ["SCREENTRIGGER_DATA_DIR"] = data_dir
os.environ["SIDECAR_DATA_DIR"] = data_dir
os.environ["SIDECAR_PYTHON"] = sys.executable
Receive = ct.CFUNCTYPE(None, ct.c_void_p, ct.c_size_t)
dll = ct.CDLL(dll_path)
dll.st_host_open.argtypes = [ct.c_uint32, Receive]
dll.st_host_open.restype = ct.c_void_p
dll.st_host_open_error.argtypes = [Receive]
dll.st_host_open_error.restype = None
dll.st_host_call.argtypes = [ct.c_void_p, ct.c_char_p, ct.c_size_t, Receive]
dll.st_host_call.restype = ct.c_int
dll.st_host_begin_close.argtypes = [ct.c_void_p]
dll.st_host_close.argtypes = [ct.c_void_p]
events = []
recv = Receive(lambda p, n: events.append(json.loads(ct.string_at(p, n))))
ptr = dll.st_host_open(1, recv)
out = {"opened": bool(ptr), "error": None, "hello": None, "scripts": None, "targets": None, "config": None}
if not ptr:
    errs = []
    err_cb = Receive(lambda p, n: errs.append(ct.string_at(p, n).decode("utf-8", "replace")))
    dll.st_host_open_error(err_cb)
    out["error"] = errs[0] if errs else "unknown"
else:
    try:
        def call(op, *, raw=False, **kw):
            payload = json.dumps({"op": op, **kw}, ensure_ascii=False).encode("utf-8")
            rec = []
            cb = Receive(lambda p, n: rec.append(json.loads(ct.string_at(p, n))))
            rc = dll.st_host_call(ptr, payload, len(payload), cb)
            assert rc == 0 and rec, f"rc={rc} op={op}"
            if raw:
                return rec[0]
            if not rec[0]["success"]:
                raise RuntimeError(json.dumps(rec[0]["error"], ensure_ascii=False))
            return rec[0]["data"]
        if sys.argv[3] == "conflict":
            out["start"] = call("start", raw=True)
            out["diagnostics"] = call("diagnostics")
        elif start_eng:
            st = call("start")
            sid = st["session_id"]
            out["hello"] = call("request", session_id=sid, id="1", command="hello", params={})
            out["config"] = call("request", session_id=sid, id="2", command="get_config", params={})
            out["scripts"] = call("request", session_id=sid, id="3", command="list_scripts", params={})
            out["targets"] = call("request", session_id=sid, id="4", command="list_targets", params={})
    finally:
        dll.st_host_begin_close(ptr)
        dll.st_host_close(ptr)
print(json.dumps(out, ensure_ascii=False))
"""
    env = dict(os.environ, PYTHONIOENCODING="utf-8")
    env.setdefault("ST_OCR_MODELS_DIR", str(REPO / ".venv" / "probe-toolchain" / "models"))
    env["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
    res = subprocess.run([sys.executable, "-c", code, str(dll), str(data_dir), "conflict" if check_conflict else "1" if start_engine else "0"],
                         capture_output=True, text=True, encoding="utf-8", env=env, timeout=60)
    assert res.returncode == 0, f"probe failed rc={res.returncode}: stdout={res.stdout} stderr={res.stderr}"
    return json.loads(res.stdout.strip().splitlines()[-1])


def call_host_op(dll, ptr, op: str, **kw):
    payload = json.dumps({"op": op, **kw}, ensure_ascii=False).encode("utf-8")
    rec = []
    cb = Receive(lambda p, n: rec.append(json.loads(ct.string_at(p, n))))
    rc = dll.st_host_call(ptr, payload, len(payload), cb)
    assert rc == 0 and rec
    return rec[0]


def load_dll():
    dll = ct.CDLL(str(DLL_PATH))
    dll.st_host_open.argtypes = [ct.c_uint32, Receive]
    dll.st_host_open.restype = ct.c_void_p
    dll.st_host_open_error.argtypes = [Receive]
    dll.st_host_confirm_migration_recovery.argtypes = [ct.c_int, Receive]
    dll.st_host_confirm_migration_recovery.restype = ct.c_int
    dll.st_host_call.argtypes = [ct.c_void_p, ct.c_char_p, ct.c_size_t, Receive]
    dll.st_host_call.restype = ct.c_int
    dll.st_host_begin_close.argtypes = [ct.c_void_p]
    dll.st_host_close.argtypes = [ct.c_void_p]
    return dll


def require_migrated_library(probe: dict, folder: Path, label: str) -> None:
    assert probe["opened"], probe["error"]
    scripts = [item["name"] for item in probe["scripts"]["items"]]
    targets = [item["name"] for item in probe["targets"]["items"]]
    if scripts != [f"Script-{label}"] or targets != [f"Target-{label}"]:
        notice = folder / ".data.migration-notice.json"
        detail = json.loads(notice.read_bytes()) if notice.is_file() else {}
        raise AssertionError(f"Expected {label}, got {scripts}, {targets}. {detail.get('error', detail)}")


def run_task_046(dll):
    base = OUT_ROOT / "t046"
    base.mkdir(parents=True, exist_ok=True)
    results = {}

    timings = {}
    for label, setup_fn in [
        ("after_backup_rename", lambda p, d: (
            seed_full_library(p / "data.migrated-backup-1", "bak", 1),
            (p / ".data.migration-recovery.json").write_text(json.dumps({
                "version": 2, "state": "migration_in_progress",
                "target_data_dir": str(d), "backup_path": str(p / "data.migrated-backup-1"),
                "source_path": str(p / "src"),
                "swap_result": {"ok": False, "error": None},
                "rollback_result": {"attempted": False, "ok": False, "verified": False, "error": None},
                "pre_migration_inventory": build_dir_snapshot(p / "data.migrated-backup-1"),
                "created_at": "2026-12-12T00:00:00Z",
            }), encoding="utf-8")
        )),
        ("before_stage_swap", lambda p, d: (
            seed_full_library(d, "cur", 1),
            seed_full_library(p / ".data.stage-2", "stg", 2),
            (p / ".data.pending-migration.json").write_text(json.dumps({
                "source_path": str(p / "src"), "scheduled_at": "2026-12-12T00:00:00Z",
            }), encoding="utf-8")
        )),
        ("during_rollback", lambda p, d: (
            seed_full_library(p / "data.migrated-backup-3", "bak3", 1),
            (p / ".data.migration-recovery.json").write_text(json.dumps({
                "version": 2, "state": "swap_failed_empty_target",
                "target_data_dir": str(d), "target_parent_dir": str(p.resolve()), "backup_path": str(p / "data.migrated-backup-3"),
                "source_path": str(p / "src"),
                "swap_result": {"ok": False, "error": "simulated"},
                "rollback_result": {"attempted": False, "ok": False, "verified": False, "error": None},
                "pre_migration_inventory": build_dir_snapshot(p / "data.migrated-backup-3"),
                "created_at": "2026-12-12T00:00:00Z",
            }), encoding="utf-8")
        )),
    ]:
        case_dir = base / label
        case_dir.mkdir()
        target = case_dir / "data"
        setup_fn(case_dir, target)
        existed_before = target.exists()
        lock_h = lock_migration_file(case_dir / ".data.migration.lock")
        try:
            res = spawn_host_probe(DLL_PATH, target, start_engine=False)
            assert not res["opened"], f"{label}: expected blocked, got {res}"
            target_created = (not existed_before) and target.exists()
            assert not target_created, f"{label}: empty target created during lock contention!"
            timings[label] = {"opened": res["opened"], "error": res["error"], "target_created_count": 0}
        finally:
            kernel32.CloseHandle(lock_h)
    results["three_timings"] = timings

    # 2. Unlock -> reopen full manifest cleanly
    unlock_dir = base / "unlock_reopen"
    unlock_dir.mkdir()
    src = unlock_dir / "src"
    target = unlock_dir / "data"
    seed_full_library(src, "unlock_new", 42)
    seed_full_library(target, "unlock_old", 1)
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(target)
    os.environ["SIDECAR_DATA_DIR"] = str(target)
    os.environ["SIDECAR_PYTHON"] = sys.executable
    ev = []
    cb = Receive(lambda p, n: ev.append(json.loads(ct.string_at(p, n))))
    ptr = dll.st_host_open(1, cb)
    assert ptr
    r = call_host_op(dll, ptr, "schedule_data_migration", source_path=str(src))
    assert r["success"], r
    dll.st_host_begin_close(ptr)
    dll.st_host_close(ptr)
    lh = lock_migration_file(unlock_dir / ".data.migration.lock")
    contender = spawn_host_probe(DLL_PATH, target, start_engine=False)
    assert not contender["opened"]
    kernel32.CloseHandle(lh)
    reopened = spawn_host_probe(DLL_PATH, target, start_engine=True)
    require_migrated_library(reopened, unlock_dir, "unlock_new")
    results["unlock_reopen"] = {
        "contender_error": contender["error"],
        "scripts": len(reopened["scripts"]["items"]),
        "targets": len(reopened["targets"]["items"]),
    }

    # 3. Normal single-instance engine lock contention while instance 1 runs engine (`engine-session.lock`)
    si_dir = base / "single_instance"
    si_dir.mkdir()
    t3 = si_dir / "data"
    seed_full_library(t3, "single", 7)
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t3)
    os.environ["SIDECAR_DATA_DIR"] = str(t3)
    ptr1 = dll.st_host_open(1, cb)
    assert ptr1
    st1 = call_host_op(dll, ptr1, "start")
    assert st1["success"], st1
    try:
        # While instance 1 runs engine, a second process attempting start fails cleanly with engine-session lock error
        second = spawn_host_probe(DLL_PATH, t3, check_conflict=True)
        assert second["opened"] and not second["start"]["success"], second
        error = second["start"]["error"]
        diagnostics = second["diagnostics"]
        assert error["code"] == "ENGINE_UNAVAILABLE" and error["retryable"], second
        assert diagnostics["exit_code"] == 2, second
        assert any("数据目录正在使用" in line for line in diagnostics["stderr_tail"]), second
        # The original owner must still serve the same catalog.
        first = call_host_op(dll, ptr1, "request", session_id=st1["data"]["session_id"],
                             id="owner", command="list_scripts", params={})
        assert first["success"] and first["data"]["items"][0]["name"] == "Script-single", first
    finally:
        dll.st_host_begin_close(ptr1)
        dll.st_host_close(ptr1)
    p2_after = spawn_host_probe(DLL_PATH, t3, start_engine=True)
    assert p2_after["opened"] and p2_after["scripts"]["items"][0]["name"] == "Script-single"
    results["single_instance"] = {"while_engine_running_error": error, "diagnostics": diagnostics,
                                  "first_owner_readable": True, "after_close_opened": p2_after["opened"]}
    return results


def run_task_047(dll):
    base = OUT_ROOT / "t047"
    base.mkdir(parents=True, exist_ok=True)
    ev = []
    cb = Receive(lambda p, n: ev.append(json.loads(ct.string_at(p, n))))
    res = {}

    # 1. Full library swap success + backup matches baseline
    c1 = base / "swap_success"
    c1.mkdir()
    t1, s1 = c1 / "data", c1 / "src"
    base_meta = seed_full_library(t1, "baseline1", 11)
    seed_full_library(s1, "migrated1", 99)
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t1)
    os.environ["SIDECAR_DATA_DIR"] = str(t1)
    ptr = dll.st_host_open(1, cb); assert ptr
    assert call_host_op(dll, ptr, "schedule_data_migration", source_path=str(s1))["success"]
    dll.st_host_begin_close(ptr); dll.st_host_close(ptr)
    opened = spawn_host_probe(DLL_PATH, t1, start_engine=True)
    require_migrated_library(opened, c1, "migrated1")
    baks = list(c1.glob("data.migrated-backup-*"))
    assert len(baks) == 1
    assert tree_digest(baks[0]) == base_meta["digest"], "Backup does not match baseline!"
    assert not (c1 / ".data.pending-migration.json").exists()
    assert not (c1 / ".data.migration-recovery.json").exists()
    res["swap_success"] = {"backup_matches_baseline": True, "backup": str(baks[0]),
                           "backup_digest": base_meta["digest"], "active_script": opened["scripts"]["items"][0]["name"]}

    # 2. Swap fail + verified rollback via holding non-share-delete handle on stage file during rename_dir(stage -> target)
    c2 = base / "swap_fail_rollback"
    c2.mkdir()
    t2, s2 = c2 / "data", c2 / "src"
    base2 = seed_full_library(t2, "baseline2", 22, extra_files=400)
    seed_full_library(s2, "migrated2", 88, extra_files=2500)
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t2)
    os.environ["SIDECAR_DATA_DIR"] = str(t2)
    ptr = dll.st_host_open(1, cb); assert ptr
    sched = call_host_op(dll, ptr, "schedule_data_migration", source_path=str(s2))
    assert sched["success"]
    dll.st_host_begin_close(ptr); dll.st_host_close(ptr)

    # Launch child open, wait for .data.stage-*/data/config.json to appear and lock it before rename(stage -> target)
    child_code = """
import ctypes as ct, json, os, sys
Receive = ct.CFUNCTYPE(None, ct.c_void_p, ct.c_size_t)
os.environ["SCREENTRIGGER_DATA_DIR"] = sys.argv[2]
os.environ["SIDECAR_DATA_DIR"] = sys.argv[2]
os.environ["SIDECAR_PYTHON"] = sys.executable
dll = ct.CDLL(sys.argv[1])
dll.st_host_open.argtypes = [ct.c_uint32, Receive]
dll.st_host_open.restype = ct.c_void_p
dll.st_host_open_error.argtypes = [Receive]
dll.st_host_begin_close.argtypes = [ct.c_void_p]
dll.st_host_close.argtypes = [ct.c_void_p]
receive = Receive(lambda p, n: None)
ptr = dll.st_host_open(1, receive)
err = None
if not ptr:
    errs = []
    dll.st_host_open_error(Receive(lambda p, n: errs.append(ct.string_at(p, n).decode("utf-8", "replace"))))
    err = errs[0] if errs else "err"
else:
    dll.st_host_begin_close(ptr); dll.st_host_close(ptr)
print(json.dumps({"opened": bool(ptr), "error": err}, ensure_ascii=False))
"""
    env = dict(os.environ, PYTHONIOENCODING="utf-8")
    env.setdefault("ST_OCR_MODELS_DIR", str(REPO / ".venv" / "probe-toolchain" / "models"))
    env["PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK"] = "True"
    proc2 = subprocess.Popen([sys.executable, "-c", child_code, str(DLL_PATH), str(t2)],
                             stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding="utf-8", env=env)
    locked_stage_h = None
    deadline = time.monotonic() + 20.0
    while time.monotonic() < deadline and proc2.poll() is None:
        stages = list(c2.glob(".data.migration-stage-*")) + list(c2.glob(".data.stage-*"))
        for stg in stages:
            cat = stg / "data" / "catalog"
            if cat.is_dir():
                try:
                    locked_stage_h = open_dir_handle_no_delete(cat)
                    break
                except AssertionError:
                    pass
        if locked_stage_h:
            break
    out2, err2 = proc2.communicate(timeout=30)
    if locked_stage_h:
        kernel32.CloseHandle(locked_stage_h)
    r2 = json.loads(out2.strip().splitlines()[-1])
    notice2 = json.loads((c2 / ".data.migration-notice.json").read_text(encoding="utf-8"))
    assert locked_stage_h and r2["opened"] and notice2.get("rolled_back") is True and notice2.get("verified_rollback") is True, (
        f"Expected verified rollback after stage lock, got lock={bool(locked_stage_h)} r2={r2} notice={notice2}"
    )
    assert tree_digest(t2) == base2["digest"], "Target after verified rollback does not match baseline!"
    assert not (c2 / ".data.pending-migration.json").exists()
    assert not (c2 / ".data.migration-recovery.json").exists()
    r2_next = spawn_host_probe(DLL_PATH, t2, start_engine=True)
    assert r2_next["opened"] and r2_next["scripts"]["items"][0]["name"] == "Script-baseline2"
    res["swap_fail_verified_rollback"] = {
        "captured_stage_lock": True,
        "notice": notice2,
        "restored_matches_baseline": True,
    }

    # 3. Rollback failed recovery (restore=1, restore=0 blocked-until-target-verified, and clean no-prior-library restore=0)
    for mode_name, restore_flag in [("confirm_restore_1", 1), ("confirm_abandon_0", 0)]:
        c3 = base / mode_name
        c3.mkdir()
        t3, bak3 = c3 / "data", c3 / "data.migrated-backup-fail"
        base3 = seed_full_library(bak3, f"bak_{mode_name}", 33)
        rec = {
            "version": 2, "migration_id": f"mig-{mode_name}", "state": "rollback_failed",
            "target_data_dir": str(t3), "target_parent_dir": str(c3.resolve()), "backup_path": str(bak3), "source_path": str(c3 / "src"),
            "swap_result": {"ok": False, "error": "injected"},
            "rollback_result": {"attempted": True, "ok": False, "verified": False, "error": "injected"},
            "pre_migration_inventory": build_dir_snapshot(bak3),
            "created_at": "2026-12-12T00:00:00Z",
        }
        (c3 / ".data.migration-recovery.json").write_text(json.dumps(rec, ensure_ascii=False), encoding="utf-8")
        (c3 / ".data.pending-migration.json").write_text(json.dumps({
            "source_path": str(c3 / "src"), "scheduled_at": "2026-12-12T00:00:00Z",
            "migration_id": f"mig-{mode_name}", "target_data_dir": str(t3), "backup_path": str(bak3),
        }), encoding="utf-8")
        os.environ["SCREENTRIGGER_DATA_DIR"] = str(t3)
        os.environ["SIDECAR_DATA_DIR"] = str(t3)
        blocked = spawn_host_probe(DLL_PATH, t3, start_engine=False)
        assert not blocked["opened"] and "[MIGRATION_RECOVERY_REQUIRED]" in blocked["error"], blocked
        assert not t3.exists(), "Blocked restart must NOT create empty target root!"
        replies = []
        rcb = Receive(lambda p, n: replies.append(json.loads(ct.string_at(p, n))))
        if restore_flag == 1:
            rc = dll.st_host_confirm_migration_recovery(1, rcb)
            assert rc == 0 and replies and replies[0]["success"], f"{mode_name}: {replies}"
            assert tree_digest(t3) == base3["digest"]
        else:
            # With backup+inventory present and missing target, confirm(0) refuses to abandon recovery first
            rc0 = dll.st_host_confirm_migration_recovery(0, rcb)
            assert rc0 == 0 and replies and not replies[0]["success"]
            assert (c3 / ".data.migration-recovery.json").exists()
            # After target is manually restored to match pre_migration_inventory, confirm(0) verifies & unlocks
            shutil.copytree(bak3, t3)
            replies.clear()
            rc = dll.st_host_confirm_migration_recovery(0, rcb)
            assert rc == 0 and replies and replies[0]["success"], f"{mode_name}: {replies}"
            assert bak3.exists() and tree_digest(t3) == base3["digest"]
        assert not (c3 / ".data.pending-migration.json").exists()
        assert not (c3 / ".data.migration-recovery.json").exists()
        after = spawn_host_probe(DLL_PATH, t3, start_engine=True)
        assert after["opened"] and after["scripts"]["items"][0]["name"] == f"Script-bak_{mode_name}"
        res[mode_name] = {"blocked": True, "confirm_reply": replies[0]["data"], "reopened": after["opened"]}

    # 3a2. Legitimate no-prior-library case (backup=None, inventory=None, state=migration_in_progress) still unlocks with confirm(0)
    c_np = base / "no_prior_clean"
    c_np.mkdir()
    t_np = c_np / "data"
    (c_np / ".data.migration-recovery.json").write_text(json.dumps({
        "version": 2, "migration_id": "mig-noprior", "state": "migration_in_progress",
        "target_data_dir": str(t_np), "target_parent_dir": str(c_np.resolve()),
        "backup_path": None, "source_path": str(c_np / "src"),
        "swap_result": {"ok": False, "error": None},
        "rollback_result": {"attempted": False, "ok": False, "verified": False, "error": None},
        "pre_migration_inventory": None, "created_at": "2026-12-12T00:00:00Z",
    }), encoding="utf-8")
    (c_np / ".data.pending-migration.json").write_text(json.dumps({
        "source_path": str(c_np / "src"), "scheduled_at": "2026-12-12T00:00:00Z", "migration_id": "mig-noprior",
    }), encoding="utf-8")
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t_np)
    os.environ["SIDECAR_DATA_DIR"] = str(t_np)
    rep_np = []
    assert dll.st_host_confirm_migration_recovery(0, Receive(lambda p, n: rep_np.append(json.loads(ct.string_at(p, n))))) == 0
    assert rep_np and rep_np[0]["success"], rep_np
    res["no_prior_clean_unlock"] = rep_np[0]["data"]

    # 3b. Missing pre_migration_inventory blocks BOTH confirm(1) & confirm(0) & preserves files
    c_inv = base / "missing_inventory_block"
    c_inv.mkdir()
    t_inv, bak_inv = c_inv / "data", c_inv / "data.migrated-backup-inv"
    seed_full_library(bak_inv, "bak_inv", 39)
    (c_inv / ".data.migration-recovery.json").write_text(json.dumps({
        "version": 2, "migration_id": "mig-inv", "state": "rollback_failed",
        "target_data_dir": str(t_inv), "target_parent_dir": str(c_inv.resolve()), "backup_path": str(bak_inv), "source_path": str(c_inv / "src"),
        "swap_result": {"ok": False, "error": "injected"},
        "rollback_result": {"attempted": True, "ok": False, "verified": False, "error": "injected"},
        "pre_migration_inventory": None,
        "created_at": "2026-12-12T00:00:00Z",
    }, ensure_ascii=False), encoding="utf-8")
    (c_inv / ".data.pending-migration.json").write_text(json.dumps({
        "source_path": str(c_inv / "src"), "scheduled_at": "2026-12-12T00:00:00Z",
        "migration_id": "mig-inv", "target_data_dir": str(t_inv), "backup_path": str(bak_inv),
    }), encoding="utf-8")
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t_inv)
    os.environ["SIDECAR_DATA_DIR"] = str(t_inv)
    inv_blocks = {}
    for flag in (1, 0):
        rep = []
        rc = dll.st_host_confirm_migration_recovery(flag, Receive(lambda p, n: rep.append(json.loads(ct.string_at(p, n)))))
        assert rc == 0 and rep and not rep[0]["success"]
        assert (c_inv / ".data.migration-recovery.json").exists() and (c_inv / ".data.pending-migration.json").exists()
        assert not t_inv.exists() and bak_inv.exists()
        inv_blocks[f"restore_{flag}"] = rep[0]["error"]["message"]
    res["missing_inventory_block"] = inv_blocks

    # 3c. Locked pending file blocks confirm(1) and keeps BOTH control files
    c_hdl = base / "locked_pending_block"
    c_hdl.mkdir()
    t_hdl, bak_hdl = c_hdl / "data", c_hdl / "data.migrated-backup-hdl"
    seed_full_library(bak_hdl, "bak_hdl", 41)
    (c_hdl / ".data.migration-recovery.json").write_text(json.dumps({
        "version": 2, "migration_id": "mig-hdl", "state": "rollback_failed",
        "target_data_dir": str(t_hdl), "target_parent_dir": str(c_hdl.resolve()), "backup_path": str(bak_hdl), "source_path": str(c_hdl / "src"),
        "swap_result": {"ok": False, "error": "injected"},
        "rollback_result": {"attempted": True, "ok": False, "verified": False, "error": "injected"},
        "pre_migration_inventory": build_dir_snapshot(bak_hdl),
        "created_at": "2026-12-12T00:00:00Z",
    }, ensure_ascii=False), encoding="utf-8")
    pend_hdl = c_hdl / ".data.pending-migration.json"
    pend_hdl.write_text(json.dumps({
        "source_path": str(c_hdl / "src"), "scheduled_at": "2026-12-12T00:00:00Z",
        "migration_id": "mig-hdl", "target_data_dir": str(t_hdl), "backup_path": str(bak_hdl),
    }), encoding="utf-8")
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t_hdl)
    os.environ["SIDECAR_DATA_DIR"] = str(t_hdl)
    h_pend = open_handle_no_delete(pend_hdl, write=True)
    try:
        rep_l = []
        rc = dll.st_host_confirm_migration_recovery(1, Receive(lambda p, n: rep_l.append(json.loads(ct.string_at(p, n)))))
        assert rc == 0 and rep_l and not rep_l[0]["success"]
        assert pend_hdl.exists() and (c_hdl / ".data.migration-recovery.json").exists()
    finally:
        kernel32.CloseHandle(h_pend)
    rep_u = []
    rc = dll.st_host_confirm_migration_recovery(1, Receive(lambda p, n: rep_u.append(json.loads(ct.string_at(p, n)))))
    assert rc == 0 and rep_u and rep_u[0]["success"]
    assert not pend_hdl.exists() and not (c_hdl / ".data.migration-recovery.json").exists()
    res["locked_pending_block"] = {"blocked_err": rep_l[0]["error"]["message"], "unlocked_ok": True}

    # 4. Real external TerminateProcess mid-swap kill & recovery
    c4 = base / "terminate_process"
    c4.mkdir()
    t4, s4 = c4 / "data", c4 / "src"
    seed_full_library(t4, "base_kill", 55, extra_files=2500)
    seed_full_library(s4, "new_kill", 66, extra_files=2500)
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t4)
    os.environ["SIDECAR_DATA_DIR"] = str(t4)
    ptr = dll.st_host_open(1, cb); assert ptr
    assert call_host_op(dll, ptr, "schedule_data_migration", source_path=str(s4))["success"]
    dll.st_host_begin_close(ptr); dll.st_host_close(ptr)

    kill_code = """
import ctypes as ct, os, sys
Receive = ct.CFUNCTYPE(None, ct.c_void_p, ct.c_size_t)
os.environ["SCREENTRIGGER_DATA_DIR"] = sys.argv[2]
os.environ["SIDECAR_DATA_DIR"] = sys.argv[2]
os.environ["SIDECAR_PYTHON"] = sys.executable
dll = ct.CDLL(sys.argv[1])
dll.st_host_open.argtypes = [ct.c_uint32, Receive]
dll.st_host_open.restype = ct.c_void_p
receive = Receive(lambda p, n: None)
dll.st_host_open(1, receive)
"""
    proc = subprocess.Popen([sys.executable, "-c", kill_code, str(DLL_PATH), str(t4)], env=env)
    rec_file = c4 / ".data.migration-recovery.json"
    t_end = time.monotonic() + 20.0
    killed_on_rec = False
    while time.monotonic() < t_end and proc.poll() is None:
        if rec_file.exists():
            proc.kill()
            proc.wait(timeout=5)
            killed_on_rec = True
            break
    if proc.poll() is None:
        proc.kill(); proc.wait(timeout=5)
    after_kill_rec = rec_file.exists()
    recheck = spawn_host_probe(DLL_PATH, t4, start_engine=False)
    if after_kill_rec:
        assert not recheck["opened"] and "[MIGRATION_RECOVERY_REQUIRED]" in recheck["error"], recheck
        rep_k = []
        assert dll.st_host_confirm_migration_recovery(1, Receive(lambda p, n: rep_k.append(json.loads(ct.string_at(p, n))))) == 0
        assert rep_k and rep_k[0]["success"], rep_k
        recheck2 = spawn_host_probe(DLL_PATH, t4, start_engine=True)
        assert recheck2["opened"]
        res["terminate_process"] = {"killed_on_recovery": killed_on_rec, "blocked_after_kill": True, "recovered": True}
    else:
        assert recheck["opened"], recheck
        res["terminate_process"] = {"killed_on_recovery": killed_on_rec, "completed_atomically_before_kill": True}
    return res


def change_acl(path: Path, *options: str) -> None:
    # The system utility emits localized bytes, independent of PYTHONUTF8.
    result = subprocess.run(["icacls", str(path), *options], capture_output=True)
    if result.returncode:
        detail = (result.stderr or result.stdout).decode("oem", errors="replace").strip()
        raise RuntimeError(f"icacls {options[0]} {path} (exit {result.returncode}): {detail}")


def migrate_readonly(base: Path, full: bool) -> dict:
    src, dst = base / "legacy", base / "data"
    seed_full_library(dst, "previous", 17)
    if full:
        seed_full_library(src, "read-only", 23)
    else:
        src.mkdir()
        (src / "config.json").write_text(json.dumps(dict(default_config(), revision=23)), "utf8")
    before = tree_digest(src)
    sid = subprocess.check_output(["whoami", "/user", "/fo", "csv", "/nh"]).decode(
        "mbcs", errors="replace").strip().split(",")[-1].strip('"')
    assert sid.startswith("S-"), sid
    principal = "*" + sid
    try:
        # Only the disposable source is denied writes. No change to the user's data directory.
        change_acl(src, "/deny", principal + ":(WD,AD,WEA,WA)", "/T", "/Q")
        try:
            with (src / "must-not-exist").open("xb"):
                raise AssertionError("Source is writable")
        except PermissionError:
            pass
        dll = load_dll()
        os.environ["SIDECAR_DATA_DIR"] = os.environ["SCREENTRIGGER_DATA_DIR"] = str(dst)
        receive = Receive(lambda p, n: None)
        ptr = dll.st_host_open(1, receive)
        assert ptr
        try:
            scheduled = call_host_op(dll, ptr, "schedule_data_migration", source_path=str(src))
            assert scheduled["success"], scheduled
        finally:
            dll.st_host_begin_close(ptr)
            dll.st_host_close(ptr)
        result = spawn_host_probe(DLL_PATH, dst, start_engine=True)
        assert result["opened"] and tree_digest(src) == before, result
        assert json.loads((dst / "config.json").read_bytes())["revision"] == 23
        assert len(result["scripts"]["items"]) == len(result["targets"]["items"]) == int(full)
        if full:
            copied = tree_digest(dst)
            for path, digest in before.items():
                if path.startswith(("images/", "scripts/", "catalog/generations/")) or path == "catalog/current.json":
                    assert copied.get(path) == digest, path
        return {"source_unchanged": True, "before": before, "after": tree_digest(src),
                "scripts": result["scripts"], "targets": result["targets"]}
    finally:
        change_acl(src, "/remove:d", principal, "/T", "/Q")


def run_task_048():
    base = OUT_ROOT / "t048"
    base.mkdir(parents=True, exist_ok=True)
    res = {}

    c1 = base / "acl_and_retry"
    c1.mkdir()
    src = c1 / "src"
    stage = c1 / ".data.stage-acl"
    seed_meta = seed_full_library(src, "acl_src", 77)
    locked_file = src / "config.json"
    user_id = f"{os.environ.get('USERDOMAIN', '')}\\{os.environ.get('USERNAME', '')}".lstrip("\\")
    change_acl(locked_file, "/deny", f"{user_id}:(R)")
    try:
        try:
            stage_copy(src, stage)
            raise AssertionError("Expected read failure on denied ACL file")
        except (StorageError, OSError) as exc:
            assert not stage.exists(), "Failed stage_copy must clean its own created stage dir"
            acl_err = str(exc)
        cli = subprocess.run(
            [sys.executable, "-m", "backend.storage.root_inspect", "--stage-copy", str(src), str(stage)],
            cwd=str(REPO), capture_output=True, text=True
        )
        assert cli.returncode == 2
        cli_json = json.loads(cli.stdout.strip().splitlines()[-1])
        assert cli_json["ok"] is False and cli_json["code"] == "STORAGE_ERROR"
        assert not stage.exists()
    finally:
        change_acl(locked_file, "/remove:d", user_id)
    stage_copy(src, stage)
    assert tree_digest(stage) == seed_meta["digest"]
    res["acl_fail_then_same_path_retry"] = {"acl_error": acl_err, "cli_error": cli_json, "retried_same_path_ok": True}

    c2 = base / "race"
    c2.mkdir()
    src2 = c2 / "src"
    stage2 = c2 / ".data.stage-race"
    seed_full_library(src2, "race_src", 88)
    stage2.mkdir()
    (stage2 / "other.txt").write_text("KEEP-ME", encoding="utf-8")
    try:
        stage_copy(src2, stage2)
        raise AssertionError("Expected CONFLICT")
    except StorageError as exc:
        assert exc.code == "CONFLICT"
        assert (stage2 / "other.txt").read_text(encoding="utf-8") == "KEEP-ME"
        res["race_preserves_other"] = True

    c3 = base / "source_mutated"
    c3.mkdir()
    src3 = c3 / "src"
    stage3 = c3 / ".data.stage-mut"
    seed_full_library(src3, "mut_src", 99)
    import backend.storage.root_inspect as ri
    orig_copytree = ri.shutil.copytree
    mutated_once = False
    def mutating_copytree(s, d, *args, **kw):
        nonlocal mutated_once
        if not mutated_once:
            mutated_once = True
            (Path(s) / "mutated.txt").write_text("changed mid copy", encoding="utf-8")
        return orig_copytree(s, d, *args, **kw)
    ri.shutil.copytree = mutating_copytree
    try:
        try:
            stage_copy(src3, stage3)
            raise AssertionError("Expected source mutation conflict/error")
        except StorageError as exc:
            assert not stage3.exists()
            res["mid_copy_source_mutation_blocked"] = exc.code
    finally:
        ri.shutil.copytree = orig_copytree
    # Also test host schedule + cancel leaving target active library untouched
    c4 = base / "schedule_cancel"
    c4.mkdir()
    t4, s4 = c4 / "data", c4 / "src"
    base4 = seed_full_library(t4, "sched_keep", 101)
    seed_full_library(s4, "sched_new", 102)
    dll = load_dll()
    os.environ["SCREENTRIGGER_DATA_DIR"] = str(t4)
    os.environ["SIDECAR_DATA_DIR"] = str(t4)
    receive = Receive(lambda p, n: None)
    ptr = dll.st_host_open(1, receive); assert ptr
    assert call_host_op(dll, ptr, "schedule_data_migration", source_path=str(s4))["success"]
    assert (c4 / ".data.pending-migration.json").exists()
    assert call_host_op(dll, ptr, "schedule_data_migration", source_path=None)["success"]
    assert not (c4 / ".data.pending-migration.json").exists()
    dll.st_host_begin_close(ptr); dll.st_host_close(ptr)
    assert tree_digest(t4) == base4["digest"]
    res["schedule_and_cancel_leaves_target_unchanged"] = True
    res["readonly_config"] = migrate_readonly(base / "config", False)
    res["readonly_full"] = migrate_readonly(base / "full", True)
    return res


def main():
    OUT_ROOT.mkdir(parents=True)
    dll = load_dll()
    report = {"dll_path": str(DLL_PATH), "dll_sha256": hashlib.sha256(DLL_PATH.read_bytes()).hexdigest()}
    failures = []
    for key, check in [("046", lambda: run_task_046(dll)), ("047", lambda: run_task_047(dll)),
                       ("048", run_task_048)]:
        if sys.argv[3:] and key not in sys.argv[3:]:
            continue
        try:
            report["task_" + key] = check()
        except Exception as exc:
            import traceback
            traceback.print_exc()
            report["task_" + key] = {"error": repr(exc)}
            failures.append(key)
        with RECEIPT_PATH.with_name(key + ".json").open("x", encoding="utf8") as stream:
            json.dump(report["task_" + key], stream, ensure_ascii=False, indent=2)
    with RECEIPT_PATH.open("x", encoding="utf8") as stream:
        json.dump(report, stream, ensure_ascii=False, indent=2)
    if failures:
        raise SystemExit("Failed migration scenarios: " + ", ".join(failures))
    print(json.dumps(report, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
