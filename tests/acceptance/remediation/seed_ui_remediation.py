"""Seed isolated data directory and synthetic images for UI remediation verification (TASK-050/054/055/056)."""
from __future__ import annotations

import json
import random
import sys
from pathlib import Path
from PIL import Image, ImageDraw, ImageFont

REPO = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(REPO))

from backend.capture.ports import RawImage
from backend.config import default_config
from backend.image.store import SessionImageStore
from backend.main import SidecarArgs, build_catalog_services


def make_ocr_sample(path: Path) -> None:
    img = Image.new("RGB", (640, 360), (245, 245, 245))
    draw = ImageDraw.Draw(img)
    try:
        font = ImageFont.truetype(r"C:\Windows\Fonts\consola.ttf", 44)
    except Exception:
        font = ImageFont.load_default()
    draw.text((40, 60), "HELLO OCR 9527", fill=(15, 15, 15), font=font)
    draw.text((40, 150), "ScreenTrigger Test", fill=(20, 20, 20), font=font)
    # Distinct solid red rectangle for color detection/backfill
    draw.rectangle([420, 180, 540, 280], fill=(220, 40, 40))
    img.save(path)


def make_large_noise(path: Path) -> None:
    rng = random.Random(20261212)
    w, h = 1920, 1080
    raw = rng.randbytes(w * h * 3)
    img = Image.frombytes("RGB", (w, h), raw)
    draw = ImageDraw.Draw(img)
    try:
        font = ImageFont.truetype(r"C:\Windows\Fonts\consola.ttf", 48)
    except Exception:
        font = ImageFont.load_default()
    for y in range(60, 1000, 110):
        draw.text((80, y), f"VERIFY OCR CANCEL JOB LINE {y} 1234567890", fill=(255, 255, 255), font=font)
        draw.text((980, y + 40), f"BLOCK ALPHA BETA GAMMA {y}", fill=(10, 10, 10), font=font)
    img.save(path)


def make_bgr_patch(w: int, h: int, bgr: tuple[int, int, int]) -> RawImage:
    px = bytes(bgr)
    return RawImage(w, h, px * (w * h))


def main() -> None:
    out_dir = Path(sys.argv[1]).resolve()
    out_dir.mkdir(parents=True)
    data_dir = out_dir / "data"
    assets_dir = out_dir / "assets"
    data_dir.mkdir(parents=True, exist_ok=True)
    assets_dir.mkdir(parents=True, exist_ok=True)

    ocr_img = assets_dir / "ocr_sample.png"
    large_img = assets_dir / "large_noise.png"
    case = sys.argv[2]
    if case in {"navigation", "stop", "cancel"}:
        make_ocr_sample(ocr_img)
    if case in {"stop", "cancel"}:
        make_large_noise(large_img)
        with Image.open(large_img) as scene:
            scene.crop((30, 30, 180, 130)).save(assets_dir / "patch.png")

    cfg = default_config()
    cfg["recognition"]["ocr_model_id"] = "PP-OCRv6_medium_rec"
    (data_dir / "config.json").write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")

    images = SessionImageStore("seed-ui-rem")
    repo, targets, scripts = build_catalog_services(SidecarArgs("seed-ui-rem", data_dir=str(data_dir)), images)
    try:
        if case == "stage2-sources":
            source = ('wait(0.05)\r\nclick_anchor({version=1,scope="window",strategy="relative",'
                      'reference_width=520,reference_height=260,x=260,y=130},"left",1,20)\r\n')
            row = scripts.save_script("Phase2Recording", source, [])
            (out_dir / "seed_summary.json").write_text(json.dumps({"recording": row}), encoding="utf-8")
            return

        ref_t56 = images.put(make_bgr_patch(48, 36, (40, 40, 220)), "png")
        t056 = targets.create_target({
            "name": "T056-MultiLeaf",
            "image_id": ref_t56.image_id,
            "anchor_condition_id": "leaf_tpl",
            "conditions": {
                "op": "all",
                "children": [
                    {
                        "id": "leaf_cnt",
                        "type": "contour",
                        "params": {"threshold": 0.8, "min_area": 16, "canny_low": 50, "canny_high": 150},
                    },
                    {
                        "id": "leaf_tpl",
                        "type": "template",
                        "params": {
                            "threshold": 0.88,
                            "allow_scale": True,
                            "scale_range": [0.05, 1.0],
                            "step": 0.005,
                        },
                    },
                    {
                        "id": "leaf_tpl_default",
                        "type": "template",
                        "params": {"threshold": 0.9, "allow_scale": False},
                    },
                    {
                        "id": "leaf_clr",
                        "type": "color",
                        "params": {
                            "color_space": "rgb",
                            "color": {"r": 220, "g": 40, "b": 40},
                            "tolerance": {"r": 15, "g": 15, "b": 15},
                            "min_pixel_count": 50,
                        },
                    },
                ],
            },
        })

        # TM_CCOEFF_NORMED rejects constant templates before the cancellable scale loop.
        # Keep contrast even at the smallest scale, and use a repeatable texture.
        texture = random.Random(54).randbytes(160 * 120 * 3)
        ref_slow = images.put(RawImage(160, 120, texture), "png")
        t054 = targets.create_target({
            "name": "T054-SlowScale",
            "image_id": ref_slow.image_id,
            "anchor_condition_id": "slow_tpl",
            "conditions": {
                "op": "all",
                "children": [
                    {
                        "id": "slow_tpl",
                        "type": "template",
                        "params": {
                            "threshold": 0.95,
                            "allow_scale": True,
                            "scale_range": [0.05, 1.0],
                            "step": 0.001,
                        },
                    }
                ],
            },
        })

        s055 = scripts.save_script(
            "S055-Preservation",
            "log('s055-base')\nwait(1)",
            [
                {"name": "p_empty", "type": "string", "required": False, "default": "", "description": "empty"},
                {"name": "p_spaces", "type": "string", "required": False, "default": "   ", "description": "spaces"},
                {"name": "p_null", "type": "string", "required": False, "default": None, "description": "nullval"},
                {"name": "p_bigint", "type": "number", "required": False, "default": 9007199254740993, "description": "bigint"},
                {"name": "p_obj", "type": "object", "required": False, "default": {"k": [1, 2], "flag": True}, "description": "obj"},
                {"name": "p_arr", "type": "array", "required": False, "default": ["a", None, 3], "description": "arr"},
                {"name": "p_edit", "type": "string", "required": False, "default": "before", "description": "single-edit"},
            ],
            action_policy={
                "version": 1,
                "delay_ms": [20, 60],
                "curve": {"c1": [10, 20], "c2": [-10, -20]},
                "offset": {"x": [-3, 3], "y": [-3, 3]},
            },
        )
        s055 = scripts.set_hotkey(s055["id"], s055["revision"], "F8")

        s054 = scripts.save_script("LongWork054", "log('bg-start')\nwait(180)\nlog('bg-end')", [])
        s_child = scripts.save_script(
            "FlowChild076",
            "local t = args.label\nreturn {ok = true, label = t}",
            [{"name": "label", "type": "string", "required": True, "default": None, "description": "child label"}],
        )

        prefix = "-- leading comment\r\nif ready then -- inner\r\n  local ok = custom(); "
        suffix = "; wait(0.2); return ok -- tail\r\nend\r\n"
        s049 = scripts.save_script("Policy049", prefix + 'click_at(10, 20, "left", 1)' + suffix, [])
        if case == "hotkeys":
            for key in ("K", "F7"):
                row = scripts.save_script("Hotkey-" + key, "wait(30)", [])
                scripts.set_hotkey(row["id"], row["revision"], key)

        summary = {
            "s049": s049, "prefix": prefix, "suffix": suffix,
            "patch": str(assets_dir / "patch.png"),
            "data_dir": str(data_dir),
            "ocr_img": str(ocr_img),
            "large_img": str(large_img),
            "s055": s055,
            "s054": s054,
            "s_child": s_child, "t056": t056,
            "t054": t054,
        }
        (out_dir / "seed_summary.json").write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps(summary, ensure_ascii=False, indent=2))
    finally:
        repo.close()


if __name__ == "__main__":
    main()
