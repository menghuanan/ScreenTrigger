"""Result v2. Project local provider output exactly once, never mutate cached values."""
from copy import deepcopy
from dataclasses import asdict
import json
import math
from typing import Any

from ..types.capabilities import REGIONS_SPACES
from ..types.region import Rect
from .nms import MAX_CANDIDATES
from .types import RecognitionError, center_of


def require(condition, field):
    if not condition:
        raise RecognitionError("INVALID_PARAMS", f"识别结果字段或预算无效：{field}", field=field)


def _budget(value, depth=1):
    if isinstance(value, (dict, list)):
        require(depth <= 32, "depth")
        for item in value.values() if isinstance(value, dict) else value:
            _budget(item, depth + 1)
    elif isinstance(value, float):
        require(math.isfinite(value), "number")


def _score(score):
    return score is None or type(score) in (float, int) and 0 <= score <= 1


def _point(p):
    return isinstance(p, dict) and all(type(p.get(k)) is int for k in ("x", "y"))


def validate(value: dict[str, Any]) -> dict[str, Any]:
    _budget(value)
    require(len(json.dumps(value, ensure_ascii=False, separators=(",", ":")).encode()) <= 1048576, "size")
    _validate(value)
    return value


def _validate(v):
    require(isinstance(v, dict) and type(v.get("version")) is int and v["version"] == 2, "version")
    require(isinstance(v.get("kind"), str) and v["kind"], "kind")
    require(v.get("status") in ("completed", "timeout", "error", "cancelled"), "status")
    require(type(v.get("elapsed_ms")) is int and v["elapsed_ms"] >= 0, "elapsed_ms")
    matches = v.get("matches", [])
    require("matches" in v and isinstance(matches, list) and len(matches) <= MAX_CANDIDATES, "matches")
    require(type(v.get("count")) is int and v["count"] == len(matches), "count")
    require(v.get("found") is bool(matches) and type(v.get("truncated")) is bool, "found")
    if "frame_id" in v:
        require(isinstance(v["frame_id"], str) and v["frame_id"], "frame_id")
    if v["status"] == "error":
        require(isinstance(v.get("error"), dict) and
                all(key in v["error"] for key in ("code", "message", "details", "retryable")), "error")
    if v["status"] in ("error", "cancelled"):
        require(not matches, "matches")
        return
    if v["kind"].startswith("wait_") or v["status"] == "timeout":
        require(type(v.get("attempts")) is int and v["attempts"] > 0
                and v.get("condition_met") is (v["status"] == "completed"), "condition_met")
    if v["kind"] in ("wait_screen_change", "wait_screen_stable", "read_progress"):
        data = v.get("data", {})
        require(not matches and "data" in v and isinstance(data, dict) and v.get("frame_id"), "data")
        key = "progress_percent" if v["kind"] == "read_progress" else "change_percent"
        if key in data or v["status"] != "timeout" or key == "progress_percent":
            require(type(data.get(key)) in (int, float) and 0 <= data[key] <= 100, key)
        if v["kind"] == "wait_screen_stable":
            require(type(data.get("stable_ms")) is int and data["stable_ms"] >= 0, "stable_ms")
    if v["kind"] in ("capture_screen", "get_pixel_color"):
        data = v.get("data", {})
        require(not matches and isinstance(data, dict), "data")
        if v["kind"] == "get_pixel_color":
            rgb = data.get("rgb")
            require(isinstance(rgb, dict) and all(type(rgb.get(k)) is int and 0 <= rgb[k] <= 255
                                                 for k in "rgb"), "rgb")
        else:
            require(isinstance(data.get("image"), dict) and data["image"].get("image_id"), "image")
    for item in matches:
        require(isinstance(item, dict) and item.get("space") in REGIONS_SPACES, "space")
        box = item.get("bbox", {})
        require(_point(box) and all(type(box.get(k)) is int and box[k] > 0 for k in ("width", "height")), "bbox")
        require(_point(item.get("center")) and all(item["center"][k] == box[k] + box[dim] // 2
                for k, dim in (("x", "width"), ("y", "height"))), "center")
        require("confidence" in item and _score(item["confidence"]), "confidence")
        if "polygon" in item or v["kind"] in ("ocr", "recognize_text", "find_text"):
            poly = item.get("polygon")
            require(isinstance(poly, list) and len(poly) == 4 and all(map(_point, poly)), "polygon")
            require(isinstance(item.get("text"), str) and isinstance(item.get("model_id"), str), "text")
        require(isinstance(item.get("evidence", []), list), "evidence")
        for leaf in item.get("evidence", []):
            require(isinstance(leaf, dict) and _score(leaf.get("confidence")) and
                    (leaf.get("matched") is None if leaf.get("skipped") else
                     type(leaf.get("matched")) is bool), "evidence")
    if "results" in v:
        rows = v["results"]
        require(isinstance(rows, list) and 1 <= len(rows) <= 100 and v.get("frame_id"), "results")
        for row in rows:
            _validate(row)
            require(row.get("frame_id") == v["frame_id"] and row["status"] == "completed", "frame_id")
        require(matches == [m for row in rows for m in row["matches"]]
                and v["truncated"] is any(r["truncated"] for r in rows), "results")


def observation(kind, elapsed_ms, matches=(), *, truncated=False, status="completed", **fields):
    return validate(dict(version=2, kind=kind, status=status, elapsed_ms=elapsed_ms,
                         found=bool(matches), count=len(matches), matches=list(matches),
                         truncated=truncated, **fields))


def legacy_target(value):
    """Strip v2 metadata only, including the optional OCR anchor detail."""
    fields = ("target_id", "sample_no", "target_revision", "frame_id", "found", "elapsed_ms", "truncated")
    match_fields = ("target_id", "sample_no", "space", "bbox", "center", "confidence", "geometry_revision", "evidence")
    return {**{key: value[key] for key in fields},
            "matches": [{key: m[key] for key in match_fields} for m in value["matches"]]}


def target_view(result, kind="find_target", **extra):
    return validate(deepcopy(dict(result, version=2, status="completed", kind=kind,
                                  count=len(result["matches"]), **extra)))


def bounds(points):
    xs, ys = zip(*((p["x"], p["y"]) for p in points))
    return Rect(min(xs), min(ys), max(1, max(xs) - min(xs)), max(1, max(ys) - min(ys)))


def locate(item, space, dx, dy, revision):
    match = dict(item, space=space)
    if revision is not None:
        match["geometry_revision"] = revision
    if "polygon" in item:
        match["polygon"] = [dict(x=p["x"] + dx, y=p["y"] + dy) for p in item["polygon"]]
        box = bounds(match["polygon"])
    else:
        old = item["bbox"]
        box = Rect(old["x"] + dx, old["y"] + dy, old["width"], old["height"])
    return dict(match, bbox=asdict(box), center=asdict(center_of(box)))


def provider_view(kind, raw, elapsed_ms, space, x, y, revision, **source):
    items = raw["blocks"] if "blocks" in raw else raw["matches"]
    matches = [locate(m, space, x, y, revision) for m in items[:MAX_CANDIDATES]]
    if revision is not None:
        source["geometry_revision"] = revision
    return observation(kind, elapsed_ms, matches, space=space, **source,
                       truncated=raw.get("truncated", False) or len(items) > MAX_CANDIDATES)
