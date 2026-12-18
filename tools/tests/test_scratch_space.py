"""Synthetic ZIPs and fake receipt rows only. Never invoke any application or test driver."""
from contextlib import redirect_stdout
import hashlib
import io
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import scratch_space
import test_delivery as delivery


class ScratchSpaceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.dist = self.root / "dist"
        self.batch = self.dist / "t/20261218-122233-1234ab"
        self.app = self.batch / "portable-shell/app"
        self.archive = self.root / "fake.zip"
        self.log = io.StringIO()
        self.file = "resources/python/lib/sample.py"

    def fixture(self, folder, prefix=""):
        payload = {self.file: b"runtime", "resources/weights/model": b"model", "data/db": b"user",
                   "resources/logs/raw.log": b"diagnosis", "data-root.txt": b"keep", "ScreenTrigger.exe": b"fake",
                   "zh-CN/test.dll.mui": b"resource", "zh-CN/notes.txt": b"keep",
                   "resources/python/Lib/site-packages/cv2/data/haarcascade_eye.xml": b"template",
                   "resources/python/Lib/site-packages/cv2/data/other.xml": b"keep"}
        with zipfile.ZipFile(self.archive, "w") as z:
            for name, data in payload.items():
                path = folder / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(data)
                z.writestr(prefix + name, data)
            z.writestr(prefix + "../outside.dll", b"other")
        return hashlib.sha256(self.archive.read_bytes()).hexdigest()

    def release(self, folder, digest, installed=False):
        with redirect_stdout(self.log):
            scratch_space.release_kits(self.root, self.archive, digest, [folder], installed=installed)

    def test_only_matching_owned_files_and_no_traversal(self):
        digest = self.fixture(self.app)
        outside = self.app.parent / "outside.dll"
        outside.write_bytes(b"other")
        (self.app / "resources/weights/model").write_bytes(b"other")
        (self.app / "resources/extra").write_bytes(b"new")
        self.release(self.app, digest)
        self.assertFalse((self.app / self.file).exists())
        self.assertFalse((self.app / "ScreenTrigger.exe").exists())
        self.assertFalse((self.app / "zh-CN/test.dll.mui").exists())
        templates = self.app / "resources/python/Lib/site-packages/cv2/data"
        self.assertFalse((templates / "haarcascade_eye.xml").exists())
        self.assertTrue((templates / "other.xml").exists())
        self.assertTrue((self.app / "zh-CN/notes.txt").exists())
        self.assertEqual((self.app / "resources/weights/model").read_bytes(), b"other")
        for name in ("resources/extra", "data/db", "resources/logs/raw.log", "data-root.txt"):
            self.assertTrue((self.app / name).is_file())
        self.assertEqual(outside.read_bytes(), b"other")
        self.assertEqual(hashlib.sha256(self.archive.read_bytes()).hexdigest(), digest)
        self.release(self.app, digest)

    def test_reject_wrong_hash_or_unowned_folder(self):
        digest = self.fixture(self.app)
        self.release(self.app, "0" * 64)
        self.assertTrue((self.app / self.file).exists())
        for folder in (self.root / "reports/raw", self.dist / "desktop", self.dist / "automation-work/media07"):
            self.fixture(folder)
            self.release(folder, hashlib.sha256(self.archive.read_bytes()).hexdigest())
            self.assertTrue((folder / self.file).exists())
        self.assertIn("已变化", self.log.getvalue())
        self.assertIn("非本次", self.log.getvalue())

    def test_installed_layout_and_recovery_clones(self):
        for suffix in ("media/app", "app/versions/" + "a" * 32, "reuse/window-host"):
            folder = self.batch / suffix
            self.release(folder, self.fixture(folder, "app/"), True)
            self.assertFalse((folder / self.file).exists())
        for suffix in ("recovery-abcdef1234/second", "trial-trace-aabbccdd",
                       "startup040-20261218-122233-1234ab-models"):
            folder = self.dist / "automation-work" / suffix
            self.release(folder, self.fixture(folder))
            self.assertFalse((folder / self.file).exists())

    def test_links_are_excluded(self):
        digest = self.fixture(self.app)
        original = scratch_space._linked
        info = (self.app / "resources/python").stat()
        with patch.object(scratch_space, "_linked", side_effect=lambda st: st.st_ino == info.st_ino or original(st)):
            self.release(self.app, digest)
        self.assertTrue((self.app / self.file).is_file())

    def test_only_snapshot_builds(self):
        snapshot = self.dist / "auto/1234abcdef"
        src = snapshot / "src"
        for path in ("dist/native-host/output", "dist/ui/data/user", "code.py", "dist/automation-v2/archive.zip"):
            (src / path).parent.mkdir(parents=True, exist_ok=True)
            (src / path).touch()
        with redirect_stdout(self.log):
            scratch_space.release_build(self.root, snapshot)
        self.assertFalse((src / "dist/native-host").exists())
        self.assertTrue((src / "dist/ui/data/user").exists())
        self.assertTrue((src / "dist/automation-v2/archive.zip").exists())
        self.assertTrue((src / "code.py").exists())

    def test_cleanup_follows_receipt_and_preserves_incomplete_batches(self):
        for state, issues in [("DONE", []), ("BLOCKED", []), ("FAILED", []), ("DONE", ["changed"])]:
            events = []
            with patch.object(delivery, "ROOT", self.root), redirect_stdout(self.log):
                batch = delivery.Batch(["portable-shell"])
                def simulate(name):
                    batch.copies[delivery.AUTOMATION].append(batch.work / name / "app")
                    batch.report["artifacts"][delivery.AUTOMATION] = {"path": "fake.zip", "sha256": "0" * 64}
                def finish(report, row, *args):
                    row["status"] = state
                    report["issues"].extend(issues)
                with (patch.object(batch, "execute", side_effect=simulate),
                      patch.object(delivery.receipt, "finish_job", side_effect=finish),
                      patch.object(delivery.receipt, "write", side_effect=lambda *args: events.append("sealed")),
                      patch.object(delivery, "release_kits", side_effect=lambda *args, **kwargs: events.append("release"))):
                    batch.run(["portable-shell"])
            self.assertEqual(events, ["sealed", "release"] if state == "DONE" and not issues else ["sealed"])


if __name__ == "__main__":
    unittest.main()
