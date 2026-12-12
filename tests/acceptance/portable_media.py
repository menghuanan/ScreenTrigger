"""Extract and verify the portable ZIP; attach a separate ABI driver only to a disposable test copy."""
import argparse
import ctypes
import hashlib
import json
from pathlib import Path
import shutil
import sys
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "tools/packaging"))
from portable_layout import CORE, MARKER, UI, check_ui_file, host_path, metadata_dir, verify_user_app


def marker_for_host(dll):
    root = dll.parents[2] if dll.parent.parts[-2:] == UI.parts else dll.parent
    return metadata_dir(root) / MARKER


def sha(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream,"sha256").hexdigest()


class StandardInfo(ctypes.Structure):
    _fields_=[("allocation",ctypes.c_int64),("end_of_file",ctypes.c_int64),("links",ctypes.c_uint32),
              ("delete_pending",ctypes.c_byte),("directory",ctypes.c_byte)]


def allocated(path):
    import msvcrt
    from ctypes import wintypes
    kernel=ctypes.WinDLL("kernel32",use_last_error=True)
    query=kernel.GetFileInformationByHandleEx
    query.argtypes=[wintypes.HANDLE,ctypes.c_int,ctypes.c_void_p,wintypes.DWORD]
    query.restype=wintypes.BOOL
    with path.open("rb") as stream:
        info=StandardInfo()
        if not query(msvcrt.get_osfhandle(stream.fileno()),1,ctypes.byref(info),ctypes.sizeof(info)):
            raise ctypes.WinError(ctypes.get_last_error())
        return info.allocation


def extract(archive, folder, report=None):
    folder.mkdir(parents=True,exist_ok=False)
    with zipfile.ZipFile(archive) as kit:
        seen=set()
        for item in kit.infolist():
            target=(folder/item.filename).resolve()
            if not target.is_relative_to(folder) or item.filename.casefold() in seen:
                raise ValueError(f"Unexpected or duplicate ZIP path {item.filename}")
            seen.add(item.filename.casefold())
            target.parent.mkdir(exist_ok=True,parents=True)
            with kit.open(item) as src,target.open("xb") as dst: shutil.copyfileobj(src,dst)
    metadata=metadata_dir(folder)
    marker=json.loads((metadata/MARKER).read_bytes())
    assert marker["format"] == (1 if metadata == folder else 2)
    assert marker["core_sha256"]==sha(metadata/CORE)
    core=json.loads((metadata/CORE).read_bytes())
    models=json.loads((folder/"resources/manifest/factory-models.json").read_bytes())
    checked=set()
    def verify(path,count,expected):
        assert path.is_file() and path.stat().st_size==count and sha(path)==expected,path
        checked.add(path.relative_to(folder).as_posix())
    for e in core: verify(folder/e["path"],e["bytes"],e["sha256"])
    for model in models["models"]:
        for e in model["files"]:
            verify(folder/"resources/weights"/model["model_id"]/e["name"],e["bytes"],e["sha256"])
    manifests={(metadata/file).relative_to(folder).as_posix() for file in (CORE,MARKER)}
    assert checked|manifests=={p.relative_to(folder).as_posix() for p in folder.rglob("*") if p.is_file()}
    if metadata != folder:
        assert {p.name for p in folder.iterdir()} == {"ScreenTrigger.exe", "resources", "便携版使用说明.txt"}
        assert {p.parent.name.lower() for p in (folder/UI).rglob("*.mui")} == {"zh-cn"}
        assert (folder/UI/"resources.pri").is_file()
        for name in seen:
            if name.endswith((".ps1", ".cmd", ".bat", ".csproj", ".xaml")):
                raise ValueError(f"Unexpected source or launcher in portable media: {name}")
            if name.endswith(".exe") and not name.startswith("resources/python/") and name not in {
                    "screentrigger.exe", "resources/ui/recording-desktop-return.exe"}:
                raise ValueError(f"Unexpected executable in portable media: {name}")
        verify_user_app(folder / UI)
        for path in (folder / UI).rglob("*"):
            if path.is_file():
                check_ui_file(path.relative_to(folder / UI))
    assert not (folder/"data-root.txt").exists()
    assert set(marker["factory"])=={e["recognition_model"] for e in models["engines"]}
    disk=logical=0
    for p in folder.rglob("*"):
        if p.is_file():
            disk+=allocated(p)
            logical+=p.stat().st_size
    result = dict(zip_sha256=sha(archive),zip_bytes=archive.stat().st_size,files=len(checked)+2,
        expanded=logical,on_disk=disk,source=marker["source_sha256"],core=marker["core_sha256"],
        selection=marker["factory"],languages=sorted({lang for e in models["engines"] for lang in e["languages"]}))
    if report is not None:
        if (marker["format"], marker["version"], marker["mode"], marker["data"]) != (2, "automation-v2", "portable", "data"):
            raise ValueError("Expected compact automation-v2 portable media")
        with report.open("x", encoding="utf-8") as stream:
            json.dump(result, stream, ensure_ascii=False, indent=2)
    print(json.dumps(result))


def attach(app):
    # The application and its manifest remain byte-for-byte intact in this disposable root.
    metadata = metadata_dir(app)
    marker = json.loads((metadata / MARKER).read_bytes())
    inventory = metadata / CORE
    if sha(inventory) != marker["core_sha256"]:
        raise ValueError("Portable core inventory hash mismatch")
    files = {item["path"]: item["sha256"] for item in json.loads(inventory.read_bytes())}
    host = host_path(app).relative_to(app)
    native = [host.as_posix()]
    companion = host.with_name("recording-desktop-return.exe").as_posix()
    if companion in files:
        native.append(companion)
    for name in native:
        if not (app / name).is_file() or sha(app / name) != files[name]:
            raise ValueError(f"Missing or damaged packaged native binary: {name}")
    python=app/"resources/python"
    for name,dest in (("python.exe","portable-abi-test.exe"),("python3.dll","python3.dll"),("python313.dll","python313.dll")):
        new=app/dest
        if new.exists():raise FileExistsError(new)
        shutil.copyfile(python/name,new)
    pth=app/"python313._pth"
    # Keep the fixture's separate ABI launcher on the candidate interpreter layout.
    entries = (python / "python313._pth").read_text("ascii").splitlines()
    with pth.open("x",encoding="utf8") as stream:
        for entry in entries:
            if entry == "import site":
                stream.write(entry + "\n")
            elif entry:
                resolved = (python / entry).resolve()
                stream.write(resolved.relative_to(app.resolve()).as_posix() + "\n")


if __name__=="__main__":
    p=argparse.ArgumentParser()
    sub=p.add_subparsers(dest="action",required=True)
    sub.add_parser("attach").add_argument("folder",type=Path)
    unpack=sub.add_parser("extract")
    unpack.add_argument("archive",type=Path)
    unpack.add_argument("folder",type=Path)
    unpack.add_argument("--report", type=Path)
    a=p.parse_args()
    if a.action=="extract": extract(a.archive.resolve(), a.folder.resolve(), a.report)
    else: attach(a.folder.resolve())
