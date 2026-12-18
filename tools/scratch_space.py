"""Release generated files owned by the current invocation. Never sweep old runs."""
from __future__ import annotations

import hashlib
import os
from pathlib import Path
import re
import shutil
import stat
import zipfile
import zlib

_BATCH = r"[0-9]{8}-[0-9]{6}-[a-f0-9]{6}"
_LOCALE = re.compile(r"[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]{2,8}){1,3}")
_CV_TEMPLATES = Path("resources/python/Lib/site-packages/cv2/data")
_KIT = re.compile(
    rf"t/{_BATCH}/(?:(?:portable-shell|desktop-soak)/app|media/app|app/versions/[a-f0-9]{{32}}|reuse/window-host)"
    rf"|automation-work/startup040-{_BATCH}-(?:startup|models)"
    r"|automation-work/recovery-[a-f0-9]{10}/(?:moved|second|upgrade|legacy-migration)"
    r"|automation-work/[\w.-]+-trace-[a-f0-9]{8}"
)


def _plain(root: Path, folder: Path) -> None:
    """Reject redirections, even junctions pointing back into the workspace."""
    relative = folder.relative_to(root)
    if ".." in relative.parts or folder.resolve(strict=True) != folder:
        raise ValueError(f"非直达目录 {folder}")
    current = root
    for part in relative.parts:
        current /= part
        if _linked(current.lstat()):
            raise ValueError(f"跳过链接 {current}")


def _linked(info: os.stat_result) -> bool:
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & 1024)


def _digest(stream) -> str:
    return hashlib.file_digest(stream, "sha256").hexdigest()


def _inventory(package: zipfile.ZipFile, prefix: str) -> dict[str, tuple[int, str]]:
    # ZIP names only serve as lookup keys. Never construct deletion paths from them.
    files = {}
    for entry in package.infolist():
        if entry.is_dir() or not entry.filename.startswith(prefix):
            continue
        name = os.path.normcase(entry.filename.removeprefix(prefix))
        if name in files:
            raise ValueError(f"重复介质条目 {name}")
        with package.open(entry) as stream:
            files[name] = (entry.file_size, _digest(stream))
    return files


def _prune(folder: Path, files: dict[str, tuple[int, str]]) -> int:
    removed = 0
    parents = set()
    for directory, children, names in folder.walk(on_error=_raise, follow_symlinks=False):
        relative = directory.relative_to(folder)
        locale = len(relative.parts) == 1 and _LOCALE.fullmatch(directory.name)
        if locale or relative == _CV_TEMPLATES:
            children.clear()
        else:
            children[:] = [name for name in children
                           if (name.casefold() not in {"data", "backups", "logs", "qa-logs", "reports", "raw"}
                               or relative / name == _CV_TEMPLATES)
                           and (directory != folder or name == "resources" or _LOCALE.fullmatch(name))
                           and not _linked((directory / name).lstat())]
        for name in names:
            if locale and not name.lower().endswith(".dll.mui"):
                continue
            if relative == _CV_TEMPLATES and not re.fullmatch(r"haarcascade_\w+\.xml", name):
                continue
            path = directory / name
            expected = files.get(os.path.normcase(path.relative_to(folder).as_posix()))
            if not expected or path.suffix.casefold() in {".log", ".jsonl"}:
                continue
            if directory == folder and path.suffix.lower() not in {".exe", ".dll", ".pri", ".winmd", ".pyd"}:
                continue
            info = path.lstat()
            if _linked(info) or not stat.S_ISREG(info.st_mode) or info.st_size != expected[0]:
                continue
            with path.open("rb") as stream:
                if _digest(stream) != expected[1]:
                    continue
            current = path.lstat()
            if (os.path.samestat(info, current) and current.st_mtime_ns == info.st_mtime_ns
                    and not _linked(current) and path.resolve(strict=True) == path):
                path.unlink()
                removed += info.st_size
                parents.add(directory)
    # Only trim emptied package subdirectories. Never remove the app root or data.
    for directory in sorted(parents, key=lambda p: len(p.parts), reverse=True):
        if directory != folder and directory.resolve(strict=True) == directory and not any(directory.iterdir()):
            directory.rmdir()
    return removed


def release_kits(root: Path, archive: Path, digest: str, copies: list[Path], *, installed=False) -> None:
    """After output is sealed, reclaim only exact reproductions of the verified package."""
    if not copies:
        return
    try:
        base = root.resolve(strict=True)
        with archive.open("rb") as source:
            if _digest(source) != digest:
                raise ValueError("候选包已变化")
            source.seek(0)
            with zipfile.ZipFile(source) as package:
                files = _inventory(package, "app/" if installed else "")
        for folder in copies:
            relative = folder.relative_to(base / "dist").as_posix()
            if not _KIT.fullmatch(relative):
                raise ValueError(f"非本次介质工作目录 {folder}")
            _plain(base, folder)
            size = _prune(folder, files)
            print(f"回收可从候选包还原的副本 {size / 2**20:.1f} MiB  {folder}", flush=True)
    except (OSError, ValueError, RuntimeError, zipfile.BadZipFile, zlib.error) as exc:
        print(f"介质副本未完全回收，保留剩余现场。{exc}", flush=True)


def release_build(root: Path, snapshot: Path) -> None:
    """Only discard generated build output in this private frozen source copy."""
    try:
        if snapshot.parent != root / "dist/auto" or not re.fullmatch("[a-f0-9]{10}", snapshot.name):
            raise ValueError(f"非打包快照 {snapshot}")
        for name in ("desktop", "native-host", "ui"):
            output = snapshot / "src/dist" / name
            if not output.exists():
                continue
            _plain(root.resolve(strict=True), output)
            for directory, children, names in output.walk(on_error=_raise):
                if any(n.casefold() in {"data", "backups", "reports"} for n in children):
                    raise ValueError(f"存在数据目录 {directory}")
                if any(_linked((directory / n).lstat()) for n in children + names):
                    raise ValueError(f"存在链接 {directory}")
            shutil.rmtree(output)
    except (OSError, ValueError, RuntimeError) as exc:
        print(f"打包中间文件未完全回收，保留剩余现场。{exc}", flush=True)


def _raise(error: OSError) -> None:
    raise error
