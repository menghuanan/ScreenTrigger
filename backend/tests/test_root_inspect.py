# -*- coding: utf-8 -*-
"""Unit tests for backend.storage.root_inspect (read-only check & verified stage copy)."""
from __future__ import annotations

from contextlib import redirect_stdout
import io
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

from backend.config.defaults import default_config
from backend.storage.lock import DataRootLock
from backend.storage.root_inspect import inspect_root, main as root_inspect_main, stage_copy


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


if __name__ == "__main__":
    unittest.main()
