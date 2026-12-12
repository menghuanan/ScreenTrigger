# -*- coding: utf-8 -*-
"""Unit tests for backend.storage.root_inspect (read-only check & verified stage copy)."""
from __future__ import annotations

from contextlib import redirect_stdout
import io
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from backend.config.defaults import default_config
from backend.scripts.service import ScriptService
from backend.scripts.sources import ScriptSourceStore
from backend.storage.errors import StorageError
from backend.storage.lock import DataRootLock, engine_session
from backend.storage.root_inspect import inspect_root, inventory_hashes, main as root_inspect_main, stage_copy
from backend.targets.repository import Repository


class RootInspectTests(unittest.TestCase):
    def test_empty_scaffold_and_stage_copy_verify_digests(self) -> None:
        with TemporaryDirectory() as td:
            base = Path(td)
            scaffold = base / "scaffold"
            (scaffold / "cache" / "temp").mkdir(parents=True)
            (scaffold / "models").mkdir()
            (scaffold / "portable-layout.json").write_bytes(b'{"format":1,"data":"data"}')

            with self.assertRaises(ValueError):
                inspect_root(scaffold, allow_empty_scaffold=False)
            scaffold_info = inspect_root(scaffold, allow_empty_scaffold=True)
            self.assertFalse(scaffold_info["existing"])

            src = base / "legacy"
            (src / "backups").mkdir(parents=True)
            (src / "history").mkdir()
            (src / "config.json").write_text(json.dumps(default_config()), encoding="utf-8")
            (src / "history" / "run.json").write_text("{}", encoding="utf-8")
            (src / "writer.lock").write_text("lock", encoding="utf-8")

            src_info = inspect_root(src)
            self.assertTrue(src_info["existing"])
            self.assertTrue(src_info["has_config"])
            self.assertTrue(src_info["has_history"])
            self.assertFalse(src_info["has_backups"])

            staged = base / "staged"
            copied = stage_copy(src, staged)
            self.assertTrue(copied["existing"])
            self.assertEqual(copied["targets"], 0)
            self.assertEqual(copied["scripts"], 0)
            self.assertEqual(copied["files_verified"], 2)
            self.assertFalse((staged / "writer.lock").exists())

            with self.assertRaises(ValueError):
                stage_copy(src, base / "legacy" / "nested")

    def test_cli_returns_nonzero_json_on_missing_relative_path(self) -> None:
        buf = io.StringIO()
        with redirect_stdout(buf):
            code = root_inspect_main(["--inspect", "relative\\path"])
        self.assertNotEqual(code, 0)
        payload = json.loads(buf.getvalue())
        self.assertFalse(payload["ok"])
        self.assertEqual(payload["code"], "INVALID_PARAMS")

    def test_cli_emits_data_corrupt_for_broken_config_and_storage_error_for_locked_target(self) -> None:
        with TemporaryDirectory() as td:
            base = Path(td)
            corrupt = base / "corrupt"
            corrupt.mkdir()
            (corrupt / "config.json").write_text("{not-json", encoding="utf-8")

            buf = io.StringIO()
            with redirect_stdout(buf):
                code = root_inspect_main(["--inspect", str(corrupt)])
            self.assertNotEqual(code, 0)
            payload = json.loads(buf.getvalue())
            self.assertEqual(payload["code"], "DATA_CORRUPT")

            src = base / "src"
            src.mkdir()
            (src / "config.json").write_text(json.dumps(default_config()), encoding="utf-8")
            target = base / "target"
            (target / "catalog").mkdir(parents=True)
            with DataRootLock(str(target)):
                buf2 = io.StringIO()
                with redirect_stdout(buf2):
                    code2 = root_inspect_main([
                        "--stage-copy",
                        str(src),
                        str(base / "staged"),
                        "--verify-target-free",
                        str(target),
                    ])
            self.assertNotEqual(code2, 0)
            payload2 = json.loads(buf2.getvalue())
            self.assertEqual(payload2["code"], "STORAGE_ERROR")

    def test_stage_copy_succeeds_on_readonly_source_without_mutating_source(self) -> None:
        with TemporaryDirectory() as td:
            base = Path(td)
            src = base / "ro_legacy"
            (src / "history").mkdir(parents=True)
            (src / "config.json").write_text(json.dumps(default_config()), encoding="utf-8")
            (src / "history" / "run.json").write_text('{"ok":true}', encoding="utf-8")
            repo = Repository(str(src))
            ScriptService(repo, ScriptSourceStore(repo.data_root)).save_script("ro_script", "return true", [])
            # Simulate an uncleaned idle session lock left from previous run without deleting it.
            idle_lock = src / "catalog" / "engine-session.lock"
            idle_lock.write_bytes(b"")

            before_entries = sorted(
                (p.relative_to(src).as_posix(), p.is_dir(), None if p.is_dir() else p.read_bytes())
                for p in src.rglob("*")
            )
            ro_paths: list[Path] = []
            for p in [*src.rglob("*"), src]:
                os.chmod(p, stat.S_IREAD)
                ro_paths.append(p)
            acl_applied = False
            acl_principal = None
            if os.name == "nt":
                who = subprocess.run(["whoami", "/user", "/fo", "csv", "/nh"], capture_output=True, text=True)
                if who.returncode == 0 and "," in who.stdout:
                    sid_part = who.stdout.strip().split(",")[-1].strip().strip('"')
                    if sid_part.startswith("S-"):
                        acl_principal = f"*{sid_part}"
                if acl_principal is None:
                    acl_principal = "*S-1-5-32-545"
                res = subprocess.run(
                    ["icacls", str(src), "/deny", f"{acl_principal}:(WD,AD,WEA,WA)", "/T", "/Q"],
                    capture_output=True,
                    text=True,
                )
                acl_applied = res.returncode == 0
                self.assertTrue(acl_applied, f"icacls failed: {res.stdout} {res.stderr}")
                # Confirm write/create is actually denied by OS permissions under this ACL.
                with self.assertRaises(PermissionError):
                    with (src / "_ro_probe_should_fail.tmp").open("w", encoding="utf-8") as probe:
                        probe.write("blocked")

            def _restore_perms() -> None:
                if acl_applied and acl_principal:
                    subprocess.run(["icacls", str(src), "/remove:d", acl_principal, "/T", "/Q"], capture_output=True)
                for p in reversed(ro_paths):
                    try:
                        os.chmod(p, stat.S_IWRITE | stat.S_IREAD)
                    except OSError:
                        pass

            try:
                staged = base / "staged_ro"
                copied = stage_copy(src, staged)
                self.assertEqual(copied["targets"], 0)
                self.assertEqual(copied["scripts"], 1)
                self.assertEqual(inventory_hashes(src), inventory_hashes(staged))
                self.assertEqual(copied["files_verified"], len(inventory_hashes(staged)))
                self.assertFalse((staged / "catalog" / "engine-session.lock").exists())
                # Destination copy must be writable even though source was read-only.
                self.assertTrue(bool((staged / "config.json").stat().st_mode & stat.S_IWRITE))
                (staged / "catalog" / "post-write.tmp").write_text("ok", encoding="utf-8")
            finally:
                _restore_perms()
                acl_applied = False

            after_entries = sorted(
                (p.relative_to(src).as_posix(), p.is_dir(), None if p.is_dir() else p.read_bytes())
                for p in src.rglob("*")
            )
            self.assertEqual(before_entries, after_entries)

    def test_stage_copy_rejects_locked_and_midcopy_mutated_source_and_cleans_staged(self) -> None:
        with TemporaryDirectory() as td:
            base = Path(td)
            src = base / "active_src"
            (src / "history").mkdir(parents=True)
            (src / "config.json").write_text(json.dumps(default_config()), encoding="utf-8")
            (src / "history" / "run.json").write_text('{"v":1}', encoding="utf-8")
            (src / "catalog").mkdir()

            with engine_session(src):
                with self.assertRaises(StorageError):
                    stage_copy(src, base / "staged_busy")
            self.assertFalse((base / "staged_busy").exists())

            (src / "catalog" / "writer.lock").write_text("1", encoding="utf-8")
            with self.assertRaises(StorageError):
                stage_copy(src, base / "staged_writer")
            (src / "catalog" / "writer.lock").unlink()

            real_copytree = shutil.copytree

            def _mutating_copytree(s, d, *args, **kwargs):
                out = real_copytree(s, d, *args, **kwargs)
                if Path(s) == src:
                    (src / "history" / "run.json").write_text('{"v":2}', encoding="utf-8")
                return out

            with patch("backend.storage.root_inspect.shutil.copytree", side_effect=_mutating_copytree):
                with self.assertRaises(StorageError) as ctx:
                    stage_copy(src, base / "staged_corrupt")
            self.assertEqual(ctx.exception.code, "DATA_CORRUPT")
            self.assertFalse((base / "staged_corrupt").exists())

    def test_stage_copy_partial_io_error_cleans_dst_for_same_path_retry_and_preserves_inventory_with_model_library(self) -> None:
        from backend.vision.providers.ocr_models import OcrModelCatalog, REPO_CATALOG_PATH

        with TemporaryDirectory() as td:
            base = Path(td)
            src = base / "src_partial"
            (src / "history").mkdir(parents=True)
            (src / "config.json").write_text(json.dumps(default_config()), encoding="utf-8")
            (src / "history" / "run.json").write_text('{"step":1}', encoding="utf-8")
            active = base / "active_lib"
            active.mkdir()
            (active / "keep.txt").write_text("intact", encoding="utf-8")
            src_before = inventory_hashes(src)
            active_before = inventory_hashes(active)

            staged = base / "staged_retry"
            real_copytree = shutil.copytree

            def _partial_fail_copytree(s, d, *args, **kwargs):
                d_path = Path(d)
                d_path.mkdir(parents=True, exist_ok=True)
                shutil.copy2(Path(s) / "config.json", d_path / "config.json")
                raise OSError("simulated mid-copy I/O error after copying config.json")

            # Failure during copytree (via CLI entrypoint) must clean partial dst and leave src/active intact.
            with patch("backend.storage.root_inspect.shutil.copytree", side_effect=_partial_fail_copytree):
                buf = io.StringIO()
                with redirect_stdout(buf):
                    rc = root_inspect_main(["--stage-copy", str(src), str(staged), "--verify-target-free", str(active)])
                self.assertNotEqual(rc, 0)
                payload = json.loads(buf.getvalue())
                self.assertEqual(payload["code"], "STORAGE_ERROR")
            self.assertFalse(staged.exists(), "partial staging directory must be cleaned up")
            self.assertEqual(inventory_hashes(src), src_before)
            self.assertEqual(inventory_hashes(active), active_before)

            # Retry on the EXACT same staging path must succeed cleanly.
            with patch("backend.storage.root_inspect.shutil.copytree", side_effect=real_copytree):
                buf_retry = io.StringIO()
                with redirect_stdout(buf_retry):
                    rc_retry = root_inspect_main(["--stage-copy", str(src), str(staged), "--verify-target-free", str(active)])
                self.assertEqual(rc_retry, 0, buf_retry.getvalue())
            self.assertEqual(inventory_hashes(staged), src_before)

            # ModelLibrary temporary/unreferenced files in src must NOT cause post-verify inventory mismatch.
            weights_dir = base / "weights"
            weights_dir.mkdir()
            catalog = OcrModelCatalog.load(REPO_CATALOG_PATH)
            pipelines = {m: None for m in catalog.recognition_models()}
            store = src / "models" / "library"
            (store / "objects" / "stage-orphan").mkdir(parents=True)
            (store / "objects" / "stage-orphan" / "temp.bin").write_bytes(b"orphan-temp")
            (store / "current.json").write_text(
                json.dumps({"schema_version": 1, "revision": 1, "pipelines": pipelines}),
                encoding="utf-8",
            )
            (store / "current.json.tmp").write_text("{partial", encoding="utf-8")

            staged_models = base / "staged_models"
            src_models_before = inventory_hashes(src)
            copied = stage_copy(src, staged_models, weights_dir=weights_dir)
            final_dst_hashes = inventory_hashes(staged_models)
            self.assertEqual(final_dst_hashes, src_models_before)
            self.assertEqual(copied["files_verified"], len(final_dst_hashes))

    def test_stage_copy_conflict_preserves_external_files_under_preexisting_and_raced_destination(self) -> None:
        with TemporaryDirectory() as td:
            base = Path(td)
            src = base / "src_conflict"
            src.mkdir()
            (src / "config.json").write_text(json.dumps(default_config()), encoding="utf-8")
            src_before = inventory_hashes(src)

            # Case 1: Pre-existing staging directory created by another caller must return CONFLICT and stay untouched.
            existing_dst = base / "staged_existing"
            existing_dst.mkdir()
            (existing_dst / "other.txt").write_bytes(b"external-owner-1")
            buf = io.StringIO()
            with redirect_stdout(buf):
                rc = root_inspect_main(["--stage-copy", str(src), str(existing_dst)])
            self.assertNotEqual(rc, 0)
            payload = json.loads(buf.getvalue())
            self.assertEqual(payload["code"], "CONFLICT")
            self.assertEqual((existing_dst / "other.txt").read_bytes(), b"external-owner-1")

            # Case 2: Race between initial lexists check and exclusive dst.mkdir(exist_ok=False) must return CONFLICT
            # and MUST NOT delete the external directory or its files.
            raced_dst = base / "staged_raced"
            real_inventory_hashes = inventory_hashes

            def _raced_inventory_hashes(root_path: Path):
                res = real_inventory_hashes(root_path)
                if root_path == src and not raced_dst.exists():
                    raced_dst.mkdir()
                    (raced_dst / "other.txt").write_bytes(b"external-owner-2")
                return res

            with patch("backend.storage.root_inspect.inventory_hashes", side_effect=_raced_inventory_hashes):
                buf_race = io.StringIO()
                with redirect_stdout(buf_race):
                    rc_race = root_inspect_main(["--stage-copy", str(src), str(raced_dst)])
            self.assertNotEqual(rc_race, 0)
            race_payload = json.loads(buf_race.getvalue())
            self.assertEqual(race_payload["code"], "CONFLICT")
            self.assertTrue((raced_dst / "other.txt").is_file(), "external file created during race must survive")
            self.assertEqual((raced_dst / "other.txt").read_bytes(), b"external-owner-2")
            self.assertEqual(inventory_hashes(src), src_before)


if __name__ == "__main__":
    unittest.main()
