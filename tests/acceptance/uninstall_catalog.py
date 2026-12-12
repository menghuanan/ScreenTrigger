"""Populate a new data directory for the installer retention and purge checks."""
import random
import sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parents[2]))
from backend.capture.ports import RawImage
from backend.image.store import SessionImageStore
from backend.main import SidecarArgs, build_catalog_services


def populate(root):
    root.mkdir(exist_ok=False)
    images = SessionImageStore("uninstall")
    repo, targets, scripts = build_catalog_services(SidecarArgs("uninstall", data_dir=str(root)), images)
    try:
        image = images.put(RawImage(24, 24, random.Random(349).randbytes(24 * 24 * 3)), "png")
        targets.create_target(dict(
            name="保留目标", image_id=image.image_id, anchor_condition_id="anchor",
            conditions=dict(op="all", children=[dict(id="anchor", type="template", params=dict(threshold=1))]),
        ))
        scripts.save_script("保留脚本", "return 2", [])
    finally:
        repo.close()


if __name__ == "__main__":
    populate(Path(sys.argv[1]))
