# -*- coding: utf-8 -*-
"""Read-only inspection and verified staging copy for ScreenTrigger data roots."""
from __future__ import annotations

import argparse
import contextlib
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import sys

if os.name == "nt":
    import msvcrt

if not __package__:
    _PACKAGE_ROOT = Path(__file__).resolve().parents[2]
    if str(_PACKAGE_ROOT) not in sys.path:
        sys.path.insert(0, str(_PACKAGE_ROOT))

from backend.config.service import _validate_document
from backend.storage.backup import verify_contents
from backend.storage.errors import StorageError, data_corrupt
from backend.storage.generation import decode_json
from backend.storage.lock import DataRootLock, engine_session
from backend.storage.paths import DataRoot, is_remote_volume

LOCK_FILES = frozenset({"engine-session.lock", "writer.lock", ".portable-layout.lock"})
_PORTABLE_EMPTY_DIRS = frozenset({"cache", "models", "backups", "logs"})


def require_local_path(path: Path) -> Path:
    """Refuse remote volumes and every reparse/symlink component along the path."""
    path = Path(path)
    if not path.is_absolute() or str(path).startswith("\\\\") or ".." in path.parts or is_remote_volume(path):
        raise ValueError(f"须选择本机绝对路径：{path}")
    for part in (path, *path.parents):
        try:
            info = part.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise ValueError(f"路径包含符号链接或重解析点：{part}")
    return path


def _is_empty_portable_scaffold(root: Path) -> bool:
    for entry in root.iterdir():
        if entry.name in LOCK_FILES or entry.name == "portable-layout.json":
            continue
        if entry.is_dir() and entry.name in _PORTABLE_EMPTY_DIRS:
            for child in entry.rglob("*"):
                if child.is_file():
                    return False
            continue
        return False
    return True


def inspect_root(root: Path, *, allow_empty_scaffold: bool = False) -> dict:
    """Inspect a candidate ScreenTrigger data root without modifying any file."""
    raw_path = Path(root)
    require_local_path(raw_path)
    resolved = raw_path.resolve() if raw_path.exists() else raw_path
    require_local_path(resolved)

    data = DataRoot(str(resolved))
    config = Path(data.resolve("config.json"))
    catalog = Path(data.resolve("catalog/current.json"))
    generations_dir = resolved / "catalog/generations"
    if not catalog.exists() and generations_dir.is_dir() and any(generations_dir.iterdir()):
        raise data_corrupt(f"目录已有 generation，缺少 current 指针：{resolved}")

    if not config.exists() and not catalog.exists():
        if resolved.exists() and any(resolved.iterdir()):
            if not (allow_empty_scaffold and _is_empty_portable_scaffold(resolved)):
                raise ValueError(f"目录含有未识别的数据，无法确认覆盖范围：{resolved}")
        return {
            "path": str(resolved),
            "existing": False,
            "generation": None,
            "targets": 0,
            "scripts": 0,
            "has_config": False,
            "has_backups": (resolved / "backups").is_dir() and any((resolved / "backups").iterdir()),
            "has_models": (resolved / "models" / "library" / "current.json").is_file(),
            "has_history": (resolved / "history").is_dir() and any((resolved / "history").iterdir()),
        }

    if config.exists():
        _validate_document(decode_json(config.read_bytes(), what="config.json"), "DATA_CORRUPT")
    contents = verify_contents(data) if catalog.exists() else None
    return {
        "path": str(resolved),
        "existing": True,
        "generation": contents.snapshot.generation if contents else None,
        "targets": contents.counts["targets"] if contents else 0,
        "scripts": contents.counts["scripts"] if contents else 0,
        "has_config": config.exists(),
        "has_backups": (resolved / "backups").is_dir() and any((resolved / "backups").iterdir()),
        "has_models": (resolved / "models" / "library" / "current.json").is_file(),
        "has_history": (resolved / "history").is_dir() and any((resolved / "history").iterdir()),
    }


def inventory_hashes(root: Path) -> dict[Path, str]:
    """Compute SHA-256 digests of every regular file under root except volatile lock files."""
    files: dict[Path, str] = {}
    for path in root.rglob("*"):
        require_local_path(path)
        if path.is_file() and path.name not in LOCK_FILES:
            with path.open("rb") as stream:
                files[path.relative_to(root)] = hashlib.file_digest(stream, "sha256").hexdigest()
    return files


def _verify_target_unlocked(verify_target: Path | None, src: Path, dst: Path) -> None:
    if verify_target is None:
        return
    target = require_local_path(Path(verify_target))
    target = require_local_path(target.resolve() if target.exists() else target)
    if target == src or target.is_relative_to(src) or src.is_relative_to(target):
        raise ValueError("待迁移目录与当前数据目录路径存在重叠")
    if dst.is_relative_to(target) or target.is_relative_to(dst):
        raise ValueError("暂存目录与目标数据目录路径存在重叠")
    if not target.exists():
        return
    catalog_dir = target / "catalog"
    if catalog_dir.is_dir() and (
        (catalog_dir / "engine-session.lock").exists() or (catalog_dir / "writer.lock").exists()
    ):
        with engine_session(target), DataRootLock(str(target)):
            pass


@contextlib.contextmanager
def _source_snapshot_guard(src: Path):
    """Guard snapshot consistency of src without creating, modifying, or deleting files in src."""
    catalog_dir = src / "catalog"
    writer_lock = catalog_dir / "writer.lock"
    session_lock = catalog_dir / "engine-session.lock"
    layout_lock = src / ".portable-layout.lock"

    def _assert_unlocked() -> None:
        if writer_lock.exists():
            raise StorageError("STORAGE_ERROR", f"源数据目录正在写入（存在 writer.lock）：{src}")
        if layout_lock.is_file():
            try:
                with layout_lock.open("rb"):
                    pass
            except OSError as exc:
                raise StorageError("STORAGE_ERROR", f"源数据目录正被其他实例初始化或锁定：{exc}") from exc

    _assert_unlocked()
    locked_fd: int | None = None
    stream = None
    existed_session_lock = session_lock.is_file()
    try:
        if existed_session_lock:
            stream = session_lock.open("rb")
            fd = stream.fileno()
            try:
                if os.name == "nt":
                    stream.seek(0)
                    msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)
                else:
                    import fcntl

                    fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
                locked_fd = fd
            except OSError as exc:
                raise StorageError("STORAGE_ERROR", f"源数据目录仍有运行中的实例：{exc}") from exc
        yield
        _assert_unlocked()
        if not existed_session_lock and session_lock.exists():
            raise StorageError("STORAGE_ERROR", f"迁移复制期间源数据目录被其他实例打开：{src}")
    finally:
        if locked_fd is not None and stream is not None:
            try:
                if os.name == "nt":
                    stream.seek(0)
                    msvcrt.locking(locked_fd, msvcrt.LK_UNLCK, 1)
                else:
                    import fcntl

                    fcntl.flock(locked_fd, fcntl.LOCK_UN)
            except OSError:
                pass
        if stream is not None:
            stream.close()


def _make_writable_tree(root: Path) -> None:
    """Clear read-only attributes inside staging destination without touching source."""
    for dirpath, _dirnames, filenames in os.walk(root):
        d = Path(dirpath)
        try:
            mode = d.stat().st_mode
            if not (mode & stat.S_IWRITE):
                os.chmod(d, mode | stat.S_IWRITE)
        except OSError:
            pass
        for name in filenames:
            p = d / name
            try:
                mode = p.stat().st_mode
                if not (mode & stat.S_IWRITE):
                    os.chmod(p, mode | stat.S_IWRITE)
            except OSError:
                pass


def stage_copy(
    source: Path,
    staging_dest: Path,
    *,
    weights_dir: Path | None = None,
    verify_target: Path | None = None,
) -> dict:
    """Copy a verified data root into a prepared empty staging directory and re-verify hashes."""
    src_raw = require_local_path(Path(source))
    src = require_local_path(src_raw.resolve())
    dst = require_local_path(Path(staging_dest))
    if os.path.lexists(dst):
        raise StorageError("CONFLICT", f"暂存目录已存在：{dst}")
    if dst.is_relative_to(src) or src.is_relative_to(dst):
        raise ValueError("源目录与暂存目录路径存在重叠")
    _verify_target_unlocked(verify_target, src, dst)
    if not inspect_root(src)["existing"]:
        raise ValueError("未找到可验证的旧库数据")

    created_dst = False
    try:
        with _source_snapshot_guard(src):
            original = inspect_root(src)
            hashes_before = inventory_hashes(src)
            dst.parent.mkdir(parents=True, exist_ok=True)
            require_local_path(dst)
            try:
                dst.mkdir(exist_ok=False)
            except FileExistsError as exc:
                raise StorageError("CONFLICT", f"暂存目录已被其他操作占用：{dst}") from exc
            created_dst = True
            shutil.copytree(
                src,
                dst,
                ignore=shutil.ignore_patterns(*LOCK_FILES),
                dirs_exist_ok=True,
            )
            _make_writable_tree(dst)
            original_after = inspect_root(src)
            hashes_after = inventory_hashes(src)
            if (
                any(original.get(k) != original_after.get(k) for k in ("generation", "scripts", "targets"))
                or hashes_before != hashes_after
            ):
                raise data_corrupt("迁移复制期间源数据目录发生变更")
            if weights_dir is not None and weights_dir.is_dir():
                from backend.vision.model_library import ModelLibrary

                config_file = dst / "config.json"
                model_directory = "models"
                if config_file.is_file():
                    cfg = json.loads(config_file.read_bytes())
                    model_directory = cfg.get("recognition", {}).get("model_directory", "models")
                model_path = Path(DataRoot(str(dst)).resolve(model_directory))
                if (model_path / "library" / "current.json").is_file():
                    # Verify library pointer and referenced weights in read-only mode so dst inventory matches src 1:1.
                    library = ModelLibrary(model_path, weights_dir, cleanup=False)
                    for model, selection in library.selection["pipelines"].items():
                        if selection is not None:
                            for component, weight_root in library.roots(model, selection).items():
                                library.catalog.verify(weight_root, (component,))
            verified = inspect_root(dst)
            dst_hashes = inventory_hashes(dst)
            if (
                any(original.get(k) != verified.get(k) for k in ("generation", "scripts", "targets"))
                or hashes_before != dst_hashes
            ):
                raise data_corrupt("复制后的记录数、配置或资产哈希不一致")
        return {**verified, "files_verified": len(dst_hashes), "source": str(src)}
    except Exception:
        if created_dst and os.path.lexists(dst):
            _make_writable_tree(dst)
            shutil.rmtree(dst, ignore_errors=True)
        raise


_KNOWN_ERROR_CODES = frozenset(
    {
        "INVALID_PARAMS",
        "DATA_CORRUPT",
        "SCHEMA_UNSUPPORTED",
        "STORAGE_ERROR",
        "RESOURCE_LIMIT",
        "CONFLICT",
        "BUSY",
        "IN_USE",
    }
)


def _error_code(exc: Exception) -> str:
    code = getattr(exc, "code", None)
    if isinstance(code, str) and code in _KNOWN_ERROR_CODES:
        return code
    if isinstance(exc, OSError):
        return "STORAGE_ERROR"
    if isinstance(exc, ValueError):
        return "INVALID_PARAMS"
    return "STORAGE_ERROR"


def _emit_json(payload: dict) -> None:
    line = json.dumps(payload, ensure_ascii=False) + "\n"
    buf = getattr(sys.stdout, "buffer", None)
    if buf is not None:
        buf.write(line.encode("utf-8"))
        buf.flush()
    else:
        sys.stdout.write(line)
        sys.stdout.flush()


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--inspect", type=Path, help="Read-only inspection of one candidate root")
    mode.add_argument("--stage-copy", nargs=2, metavar=("SOURCE", "STAGING"), type=Path)
    parser.add_argument("--allow-empty-scaffold", action="store_true")
    parser.add_argument("--weights", type=Path, default=None)
    parser.add_argument("--verify-target-free", type=Path, default=None)
    args = parser.parse_args(argv)
    try:
        if args.inspect is not None:
            result = inspect_root(args.inspect, allow_empty_scaffold=args.allow_empty_scaffold)
        else:
            result = stage_copy(
                args.stage_copy[0],
                args.stage_copy[1],
                weights_dir=args.weights,
                verify_target=args.verify_target_free,
            )
        _emit_json({"ok": True, "result": result})
        return 0
    except Exception as exc:
        _emit_json({"ok": False, "code": _error_code(exc), "error": str(exc)})
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
