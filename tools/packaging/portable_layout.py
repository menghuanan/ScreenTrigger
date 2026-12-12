"""Paths shared by compact portable media, migration, and the archive verification tools."""
import json
from pathlib import Path

UI = Path("resources/ui")
METADATA = Path("resources/manifest")
MARKER = "ScreenTrigger.portable.json"
CORE = "portable-core.json"
ENTRY = "ScreenTrigger.exe"
NATIVE_HOST = "screen_trigger_lib.dll"


def metadata_dir(app):
    """Also locate original flat portable kits when inspecting or migrating old media."""
    return app / METADATA if (app / METADATA / MARKER).is_file() or (app / UI).is_dir() else app


def host_path(app):
    return (app / UI if metadata_dir(app) != app else app) / NATIVE_HOST


def verify_user_app(directory):
    """Check the WinUI entry in both the publish tree and the extracted kit."""
    assembly = (directory / "ScreenTrigger.dll").read_bytes()
    if b"ScreenTrigger.User.ShellWindow" not in assembly:
        raise ValueError("Expected ScreenTrigger.User.ShellWindow in ScreenTrigger.dll")
    for name in ("ScreenTrigger.Client.dll", "ScreenTrigger.deps.json", "ScreenTrigger.runtimeconfig.json"):
        if not (directory / name).is_file():
            raise ValueError(f"Incomplete user application: {name}")
    dependencies = json.loads((directory / "ScreenTrigger.deps.json").read_bytes())
    projects = {name.partition("/")[0] for name, info in dependencies["libraries"].items()
                if info["type"] == "project"}
    if projects != {"ScreenTrigger", "ScreenTrigger.Client"}:
        raise ValueError(f"Unexpected application projects: {sorted(projects)}")


def check_ui_file(relative, *, publish=False):
    key = relative.as_posix().casefold()
    allowed = {"screentrigger.dll", "screentrigger.client.dll", "screentrigger.deps.json",
               "screentrigger.runtimeconfig.json", "recording-desktop-return.exe"}
    if publish:
        allowed.update({"screentrigger.exe", "portable/screentrigger.exe", "screentrigger.pri",
                        "createdump.exe", "restartagent.exe"})
    if key in allowed:
        return
    if (relative.name.casefold().startswith("screentrigger.") or
            (not publish and relative.suffix.casefold() == ".xbf") or
            relative.suffix.casefold() not in {".dll", ".pri", ".mui", ".png", ".winmd", ".html", ".xbf"}):
        raise ValueError(f"Unexpected file in user application: {relative}")
