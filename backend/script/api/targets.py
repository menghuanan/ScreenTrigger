"""Same-frame script queries. Only bounded result pages survive capture."""
from dataclasses import replace
import time
from uuid import uuid4

from ...capture.ports import RawImage
from ...storage.errors import StorageError
from ...types.region import Point
from ...vision.condition_evaluator import PositionScan
from ...vision.observation import observation, validate
from ..json_bridge import MAX_ENCODED_BYTES, measure_encoded_size
from .vision import fail, Resample

PAGE_BYTES = MAX_ENCODED_BYTES
SNAPSHOT_BYTES = 8 * PAGE_BYTES


def check_ids(ids):
    if (not isinstance(ids, list) or not 1 <= len(ids) <= 100
            or any(not isinstance(i, str) or not i for i in ids) or len(set(ids)) != len(ids)):
        fail("target_ids", "需要 1 到 100 个不同的目标 ID")


def batch(rows, ids, *, data=None, **fields):
    if sum(len(row["matches"]) for row in rows) > 100:
        fail("matches", "同帧匹配合计超过 100 项，请分目标查询全部位置")
    order = dict(data or {}, attempted=ids[:len(rows)], skipped=ids[len(rows):])
    return observation(matches=[m for row in rows for m in row["matches"]],
                       results=rows, data=order, truncated=any(row["truncated"] for row in rows), **fields)


def indexed(row, index):
    if type(index) is not int or index < 1:
        fail("index", "匹配序号从 1 开始")
    if index <= len(row["matches"]):
        return row["matches"][index - 1]
    if row["truncated"]:
        fail("index", "结果已截断，无法判断该序号")
    return None


class TargetApi:
    def __init__(self, api):
        self.api, self.screen, self.root = api, api.screen, api.root
        self.snapshot = None

    def current(self, revision, generation):
        self.root.gate.checkpoint()
        if self.root.pause_generation != generation:
            raise Resample()
        binding = self.root.config.binding_id
        if binding and self.root.controller.input.window_snapshot(binding)["geometry_revision"] != revision:
            raise StorageError("STALE_FRAME", "定位期间窗口几何已变化")

    def query(self, ids, priority=False, *, endpoints=None):
        check_ids(ids)
        start, generation = time.monotonic(), self.root.pause_generation
        rows, data = [], {}
        with self.screen.frame() as frame:
            for item in ids:
                self.root.gate.checkpoint()
                row = self.screen.target(item, frame.image_ref.image_id, structured=True)
                rows.append(dict(row, kind="find_target"))
                if priority and row["found"]:
                    data.update(selected_id=item, selected_index=len(rows))
                    break
            self.current(frame.geometry_revision, generation)
            if endpoints:
                i, j = endpoints
                endpoints[:] = [indexed(rows[0], i), indexed(rows[-1], j)]
            return batch(rows, ids, kind="priority_target" if priority else "find_targets",
                         elapsed_ms=round((time.monotonic()-start)*1000), frame_id=frame.frame_id,
                         geometry_revision=frame.geometry_revision, data=data)

    def first(self, target):
        row = self.screen.find_target_v2(target)
        if row["count"] > 1:
            row.update(matches=row["matches"][:1], count=1, truncated=True)
        return row

    def positions(self, target, multiple=False):
        if not isinstance(target, str) or not target or type(multiple) is not bool:
            fail("target_id", "需要目标 ID 和布尔多实例开关")
        self.snapshot = None
        generation = self.root.pause_generation
        scan = PositionScan(multiple)
        self.root.reference(target)
        with self.screen.frame() as frame:
            result = self.screen.infer("evaluate_target_conditions", frame.image_ref.image_id,
                                       target_id=target, result_version=2, _scan=scan)
            self.current(frame.geometry_revision, generation)
        result = dict(result)
        hits = result.pop("matches")
        sizes = []
        used = 2
        for hit in hits:
            self.root.gate.checkpoint()
            size = measure_encoded_size(hit)
            used += size + bool(sizes)
            if used > SNAPSHOT_BYTES or size >= PAGE_BYTES:
                raise StorageError("RECOGNITION_FAILED", "匹配明细超过单页或快照预算")
            sizes.append(size)
        reason = scan.reason or ("truncated" if result["truncated"] else "")
        data: dict[str, str | bool | int] = dict(
            algorithm=scan.algorithm, complete=not reason,
            multi_orb=scan.algorithm == "feature_match" and multiple)
        if reason:
            data["reason"] = reason
        else:
            data["total"] = len(hits)
        self.current(frame.geometry_revision, generation)
        return self.page(result, hits, sizes, data, 0, generation, time.monotonic()+30)

    def page(self, result, hits, sizes, data, offset, generation, expires):
        # Reserve the larger continuation header before packing variable-size evidence.
        page = dict(result, version=2, status="completed", kind="find_positions", count=100,
                    matches=[], found=False, truncated=False, data=dict(data, offset=offset),
                    next_page=str(uuid4()))
        available = PAGE_BYTES - measure_encoded_size(page)
        following = offset
        for size in sizes[offset:offset+100]:
            available -= size + (following != offset)
            if available < 0:
                break
            following += 1
        if hits and following == offset:
            raise StorageError("RECOGNITION_FAILED", "单个匹配及其证据超过 1 MiB")
        more = following < len(hits)
        page.update(matches=hits[offset:following], count=following-offset, found=following>offset,
                    truncated=more or not data["complete"])
        if not more:
            del page["next_page"]
        validate(page)
        if more:
            self.snapshot = page["next_page"], result, hits, sizes, data, following, generation, expires
        return page

    def next_page(self, token):
        saved = self.snapshot
        if saved and (time.monotonic() >= saved[-1] or saved[-2] != self.root.pause_generation):
            self.snapshot = saved = None
        if not saved or saved[0] != token:
            raise StorageError("IMAGE_EXPIRED", "匹配快照不存在或已过期")
        self.snapshot = None
        self.current(saved[1]["geometry_revision"], saved[-2])
        if time.monotonic() >= saved[-1]:
            raise StorageError("IMAGE_EXPIRED", "匹配快照已过期")
        return self.page(*saved[1:])

    def relative(self, anchor, target, index, origin, dx, dy, width, height):
        start, generation = time.monotonic(), self.root.pause_generation
        if (origin not in ("center", "top_left") or any(type(n) is not int for n in (dx, dy, width, height))
                or min(width, height) <= 0 or not isinstance(target, str) or not target):
            fail("region", "相对区域参数无效")
        with self.screen.frame() as frame:
            store = self.screen.capture.image_store
            key = frame.image_ref.image_id
            base = self.screen.target(anchor, key, structured=True)
            hit = indexed(base, index)
            self.current(frame.geometry_revision, generation)
            if hit is None:
                return observation("find_relative", base["elapsed_ms"], frame_id=frame.frame_id,
                                   geometry_revision=frame.geometry_revision, space=frame.space,
                                   target_id=target, data=dict(anchor=base, skipped=True))
            point = hit["center" if origin == "center" else "bbox"]
            x, y = point["x"] + dx, point["y"] + dy
            left, top = x - frame.origin.x, y - frame.origin.y
            raw = store.get(key)
            if left < 0 or top < 0 or left+width > raw.width or top+height > raw.height:
                raise StorageError("INVALID_REGION", "相对子区超出已授权帧")
            pixels = memoryview(raw.data)
            stride = raw.width*3
            begin = top*stride + left*3
            crop = b"".join(pixels[i:i+width*3] for i in range(begin, begin+height*stride, stride))
            meta = replace(store.get_frame(key), origin=Point(x, y))
            ref = store.put(RawImage(width, height, crop), "png", frame_meta=meta)
            try:
                row = self.screen.target(target, ref.image_id, structured=True)
                self.current(frame.geometry_revision, generation)
                return validate(dict(row, kind="find_relative", data=dict(anchor=base, skipped=False),
                                     elapsed_ms=round((time.monotonic()-start)*1000)))
            finally:
                self.screen.capture.release_image(ref.image_id)

    def drag(self, a, b, i, j, dx, dy, ex, ey, seconds):
        from . import integer, milliseconds
        generation = self.root.pause_generation
        endpoints = [i, j]
        result = self.query([a, b] if a != b else [a], endpoints=endpoints)
        result.update(kind="drag_targets", dispatch={"dispatched": False})
        first, last = endpoints
        result["data"]["ready"] = bool(first and last)
        if not first or not last:
            return result
        def point(hit, x, y):
            if hit["space"] != "screen_physical" or hit["geometry_revision"] != result["geometry_revision"]:
                fail("space", "拖拽端点空间或几何版本无效")
            return dict(x=hit["center"]["x"] + integer(x, "offset_x"),
                        y=hit["center"]["y"] + integer(y, "offset_y"))
        action = {"from": point(first, dx, dy), "to": point(last, ex, ey),
                  "duration_ms": milliseconds(seconds, 1)}
        result["dispatch"] = self.api._dispatch("drag", result["geometry_revision"], action,
                                                 receipt=True, generation=generation)
        return result
