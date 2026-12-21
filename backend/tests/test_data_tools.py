"""TASK-111/112 and TASK-115–117. Run only through human-started delivery."""
import json
import shutil
import unittest
from datetime import datetime, timezone
from pathlib import Path
from tempfile import TemporaryDirectory
from threading import Condition
from types import SimpleNamespace
from unittest.mock import Mock, patch
from uuid import uuid4

from backend.script.api.data_tools import parse_json, wall_time
from backend.script.api.vision import Resample
from backend.script.cancel import CheckpointCancelled
from backend.script.variable_service import VariableService
from backend.storage.backup import BackupService
from backend.storage.catalog import Catalog
from backend.storage.errors import StorageError
from backend.storage.root_inspect import inspect_root, inventory_hashes, stage_copy
from backend.targets.repository import CatalogChange, Repository


class DataTools(unittest.TestCase):
    def test_calendar(self):
        stamp = int(datetime(2024, 2, 29, 23, 30, tzinfo=timezone.utc).timestamp())
        with patch("backend.script.api.data_tools.time.time_ns", return_value=stamp * 10**9 + 123456789):
            self.assertEqual(wall_time("utc", "s"), stamp)
            self.assertEqual(wall_time("utc", "ms"), stamp * 1000 + 123)
            self.assertEqual(wall_time("utc", "date"), "2024-02-29")
            self.assertEqual(wall_time("local", "date"), datetime.fromtimestamp(stamp).date().isoformat())
            self.assertTrue(wall_time("utc", "between", "23:00:00", "01:00:00"))
            self.assertTrue(wall_time("utc", "between", "2024-02-29", "2024-02-29"))
            with self.assertRaises(StorageError):
                wall_time("utc", "between", "2023-02-29", "2024-02-29")

    def test_json_vectors(self):
        vectors = Path(__file__).resolve().parents[2] / "schema/variable-cases.json"
        for case in json.loads(vectors.read_bytes())["parse"]:
            with self.subTest(case=case):
                if "error" in case:
                    with self.assertRaises(StorageError) as caught:
                        parse_json(case["text"], case.get("path", "[]"))
                    self.assertEqual(caught.exception.code, case["error"])
                else:
                    result = parse_json(case["text"], case["path"])
                    self.assertEqual(json.dumps(result), json.dumps(case["result"]))
        for text in ("{", "NaN", "[" * 33 + "]" * 33, " " * 1048576 + "0", r'"\ud800"'):
            with self.assertRaises(StorageError):
                parse_json(text)
        self.assertEqual(parse_json('"9007199254740992"'), ("9007199254740992", True))


class VariableTests(unittest.TestCase):
    def setUp(self):
        folder = TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.base = Path(folder.name)
        self.path = self.base / "data"
        self.repo = Repository(str(self.path))
        self.repo.commit(CatalogChange(), None)
        self.backups = BackupService(self.repo)
        self.root = SimpleNamespace(changed=Condition(), gate=Mock(is_paused=lambda: False, is_cancelled=lambda: False), controller=SimpleNamespace(
            scripts=SimpleNamespace(repository=self.repo)))
        self.service = VariableService()

    def access(self, *args):
        return self.service.access(self.root, "persistent", *args)

    def test_session_vectors(self):
        vectors = Path(__file__).resolve().parents[2] / "schema/variable-cases.json"
        for case in json.loads(vectors.read_bytes())["session"]:
            with self.subTest(case=case):
                if "error" in case:
                    with self.assertRaises(StorageError) as caught:
                        self.service.access(self.root, "session", *case["args"])
                    self.assertEqual(caught.exception.code, case["error"])
                else:
                    row = self.service.access(self.root, "session", *case["args"])
                    actual = [row[k] for k in ("present", "value", "revision", "type")]
                    self.assertEqual(json.dumps(actual), json.dumps(case["result"]))

    def test_session_limits_and_interrupted_commit(self):
        def access(*args):
            return self.service.access(self.root, "session", *args)

        key = "中" * 42 + "ab"
        deep = 0
        for _ in range(31):
            deep = [deep]
        first = access(key, "set", deep, 0)
        for invalid in (key + "x", 1, None, "  ", "HWND", "lease_id", "authorization"):
            with self.assertRaises(StorageError) as error:
                access(invalid, "read")
            self.assertEqual(error.exception.code, "INVALID_PARAMS")
        for value in ([deep], "a" * (512 * 1024 - 1)):
            with self.assertRaises(StorageError) as error:
                access(key, "set", value, 1)
            self.assertEqual(error.exception.code, "RESOURCE_LIMIT")
        for flag, exception in (("is_paused", Resample), ("is_cancelled", CheckpointCancelled)):
            with patch.object(self.root.gate, flag, side_effect=[False, True]):
                with self.assertRaises(exception):
                    access(key, "delete", None, 1)
            self.assertEqual(access(key, "read"), first)
        self.assertEqual(access(key, "set", "a" * (512 * 1024 - 2), 1)["revision"], 2)

    def restore(self, ident, included):
        preview = self.backups.preview(ident)
        self.assertIs(preview["includes_variables"], included)
        return self.backups.restore(ident, preview["expected_current"], preview["expected_backup"])

    def test_legacy_read_preserve_empty_replace_and_migrate(self):
        before = inventory_hashes(self.path)
        self.assertFalse(self.access("item", "read")["present"])
        self.assertEqual(before, inventory_hashes(self.path))
        legacy = "b-" + uuid4().hex
        shutil.copytree(self.path / "catalog", self.path / "backups" / legacy / "catalog")
        empty = self.backups.create()["backup_id"]
        value = {"中文": [False, 0, [], None, "文字"]}
        first = self.access("item", "set", value, 0)
        first["value"].clear()
        self.restore(legacy, False)
        self.assertEqual(self.access("item", "read")["value"], value)
        ident = self.backups.create()["backup_id"]
        self.access("item", "delete", None, 1)
        self.assertFalse(Repository(str(self.path)).reload().variables["entries"]["item"]["present"])
        with self.assertRaises(StorageError):
            self.access("item", "set", "stale", 1)
        self.access("extra", "set", True, 0)
        self.restore(ident, True)
        target = self.base / "copy"
        stage_copy(self.path, target)
        entries = Repository(str(target)).read_snapshot().variables["entries"]
        self.assertEqual(list(entries), ["item"])
        self.assertEqual(entries["item"]["value"], value)
        self.restore(empty, True)
        self.assertFalse(self.access("item", "read")["present"])

    def test_faults_reconcile_and_corruption(self):
        self.access("n", "add", 1)
        with patch.object(Catalog, "activate", side_effect=OSError("disk full")):
            with self.assertRaises(StorageError):
                self.access("n", "add", 1)
        self.assertEqual(self.access("n", "read")["value"], 1)
        activate = Catalog.activate

        def uncertain(catalog, pointer):
            activate(catalog, pointer)
            raise OSError("confirmation lost")

        with patch.object(Catalog, "activate", uncertain):
            self.assertEqual(self.access("n", "add", 1)["value"], 2)
        self.assertEqual(self.access("n", "read")["revision"], 2)
        ident = self.backups.create()["backup_id"]
        gen = self.repo.read_snapshot().generation
        file = Path("catalog/generations") / gen / "variables.json"
        pointer = self.path / "catalog/current.json"
        original = pointer.read_bytes()
        (self.path / "backups" / ident / file).write_bytes(b"{}")
        with self.assertRaises(StorageError):
            self.backups.preview(ident)
        (self.path / file).write_bytes(b"{}")
        with self.assertRaises(StorageError):
            inspect_root(self.path)
        with self.assertRaises(StorageError):
            self.access("n", "add", 1)
        self.assertEqual(pointer.read_bytes(), original)

    def test_resources_and_session_ownership(self):
        for value in ({"ref": [{"image_id": "x"}]}, {"lease": 4}, {"hwnd": 1},
                      {"file_token": "private"}, "a" * 524288, 2**53):
            with self.assertRaises(StorageError):
                self.access("k", "set", value, 0)
        self.service.access(self.root, "session", "k", "add", 1)
        self.assertFalse(VariableService().access(self.root, "session", "k", "read")["present"])
        self.assertFalse(self.access("k", "read")["present"])
