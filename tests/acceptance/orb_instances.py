"""Score calibration and held-out instances separately from the TEST-023 single hit."""
import json
from pathlib import Path
from time import perf_counter
import sys
from typing import Any
from orb_quality import (ROOT, cv, np, tile, place, overlap, save, sha, vf, OrbProvider,
                         NullCancelToken, measure as measure_single)
from backend.vision.nms import nms


def load_pixels(reader, key, image):
    raw = vf.raw_image(image.shape[1], image.shape[0], image.tobytes())
    reader.add(key, raw)
    return raw


def score_frame(provider, frame, truth):
    start = perf_counter()
    result = provider.recognize(frame, {"template_image_id":"sample"}, NullCancelToken(), multiple=True)
    boxes = [[m.bbox.x,m.bbox.y,m.bbox.width,m.bbox.height] for m in nms(result.candidates)]
    elapsed = (perf_counter()-start)*1000
    remaining = truth.copy()
    scores = []
    for box in boxes:
        best = max(remaining, key=lambda b: overlap(box,b), default=None)
        iou = overlap(box,best) if best else 0
        if iou >= .5:
            remaining.remove(best)
        scores.append(iou)
    tp = len(truth)-len(remaining)
    return dict(truth=truth, boxes=boxes, iou=scores, tp=tp, fp=len(boxes)-tp,
                fn=len(remaining), elapsed_ms=elapsed)


def holdout(output) -> dict[str, Any]:
    archive = ROOT / "reports/automation-v2/raw/TASK-042"
    folder, tuning = archive / "holdout-b", archive / "tuning-b"
    for path, digest in (
        (folder / "manifest.json", "6afd927ebac5edf5aa2c88d689ec080ff325ceb072b595c65cbc6c651f28a681"),
        (tuning / "manifest.json", "8b66109fc3975f60b8ab8f8e5da4c3a7241aad7edf4b1cbb1523713c57f8557a"),
    ):
        if not path.is_file():
            return {"missing": str(path.relative_to(ROOT))}
        if sha(path) != digest:
            raise ValueError(f"ORB 清单与冻结版本不同 {path}")
    # Freeze both scoring paths before the first held-out prediction. The original
    # evaluator also checks group separation and every sample and scene digest.
    save(output/"multi-freeze.json", dict(manifest=sha(folder/"manifest.json"),
         implementation=sha(ROOT/"backend/vision/providers/orb.py"), evaluator=sha(Path(__file__)),
         nms=sha(ROOT/"backend/vision/nms.py"), cv=cv.__version__, numpy=np.__version__,
         seed=96, iou=.5, precision=.95, recall=.90, p95_ms=5000, experimental=True))
    single_ok = measure_single(folder, output/"single", tuning) == 0
    records = json.loads((folder/"manifest.json").read_bytes())["rows"]
    if len(records) != 400 or sum(bool(r["truth"]) for r in records) != 200:
        raise ValueError("ORB 留出集正负样本不足")
    reader = vf.MemoryPixelReader()
    provider = OrbProvider(reader)
    provider.initialize(None)
    cv.setRNGSeed(96)
    rows = []
    try:
        for record in records:
            def read_image(key):
                path = folder / record[key]["file"]
                if sha(path) != record[key]["sha256"]:
                    raise ValueError(path)
                image = cv.imdecode(np.frombuffer(path.read_bytes(), np.uint8), cv.IMREAD_COLOR)
                return load_pixels(reader, key, image)
            read_image("sample")
            frame = vf.make_frame(read_image("scene"), "scene", frame_id=record["group"])
            rows.append(dict(group=record["group"], **score_frame(provider, frame, record["truth"])))
    finally:
        provider.close()
    save(output/"multi-predictions.json", rows)
    tp, fp, fn = (sum(r[k] for r in rows) for k in ("tp","fp","fn"))
    return dict(frames=len(rows), tp=tp, fp=fp, fn=fn, precision=tp/max(1,tp+fp),
                recall=tp/(tp+fn), p95_ms=sorted(r["elapsed_ms"] for r in rows)[379],
                single_ok=single_ok, single=json.loads((output/"single/metrics.json").read_bytes()))


def measure(output):
    output.mkdir(parents=True, exist_ok=False)
    reader = vf.MemoryPixelReader()
    provider = OrbProvider(reader)
    provider.initialize(None)
    rng = np.random.default_rng(96101)
    cv.setRNGSeed(96)
    rows = []
    try:
        for index in range(24):
            sample = tile(rng)
            scene = np.full((270, 540, 3), 20, dtype=np.uint8)
            truth = []
            if index < 20:
                truth = [place(scene, sample, (100, 115), 12+index, 1),
                         place(scene, sample, (380, 145), -15-index, .95)]
            else:
                sample[:] = 50
            for key, image in (("sample",sample), ("scene",scene)):
                (output/f"{index}-{key}.png").write_bytes(cv.imencode(".png",image)[1].tobytes())
            load_pixels(reader, "sample", sample)
            frame = vf.make_frame(load_pixels(reader, "scene", scene),"scene",frame_id=str(index))
            rows.append(dict(index=index, **score_frame(provider, frame, truth)))
    finally:
        provider.close()
    tp, fp, fn = (sum(r[k] for r in rows) for k in ("tp","fp","fn"))
    held = holdout(output)
    save(output/"instances.json", dict(rows=rows, seed=96101, tp=tp, fp=fp, fn=fn, holdout=held,
         precision=tp/max(1,tp+fp), recall=tp/max(1,tp+fn),
         p95_ms=sorted(r["elapsed_ms"] for r in rows)[22], calibration_only=True))
    assert tp > 0 and all(not r["boxes"] for r in rows[20:]), "ORB 多实例基本对照失败"
    if "missing" not in held:
        assert held["single_ok"], "原 ORB 单实例留出集未达标"
        assert held["precision"] >= .95 and held["recall"] >= .90 and held["p95_ms"] <= 5000, held


if __name__ == "__main__":
    measure(Path(sys.argv[1]))
