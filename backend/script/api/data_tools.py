"""Read-only calendar and JSON operations, isolated from the scheduler."""
import re
import time
from datetime import date, datetime, time as daytime, timezone

from ... import strict_json
from ...storage.errors import StorageError, invalid_params
from ...storage.generation import encode_json
from ...storage.variables import check_value
from ..json_bridge import MAX_ENCODED_BYTES


def wall_time(zone, kind, start=None, end=None):
    if zone not in ("utc", "local"):
        raise invalid_params("zone", "请选择 local 或 utc")
    stamp = time.time_ns()
    now = datetime.fromtimestamp(stamp // 10**9, timezone.utc)
    if zone == "local":
        now = now.astimezone()
    if kind == "between":
        try:
            if not isinstance(start, str) or not isinstance(end, str):
                raise ValueError
            if all(re.fullmatch(r"[0-9]{2}:[0-9]{2}:[0-9]{2}", t) for t in (start, end)):
                a, b = map(daytime.fromisoformat, (start, end))
                t = now.time()
                return a <= t <= b if a <= b else t >= a or t <= b
            if all(re.fullmatch(r"[0-9]{4}-[0-9]{2}-[0-9]{2}", t) for t in (start, end)):
                first, last = map(date.fromisoformat, (start, end))
                if first <= last:
                    return first <= now.date() <= last
        except ValueError:
            pass
        raise invalid_params("interval", "需要有效且有序的日期或两个时刻")
    values = {"date": now.date().isoformat(), "time": now.time().isoformat(),
              "datetime": now.isoformat(), "s": stamp // 10**9, "ms": stamp // 10**6}
    if not isinstance(kind, str) or kind not in values or start is not None or end is not None:
        raise invalid_params("kind", "无效的墙钟操作")
    return values[kind]


def parse_json(text, path="[]"):
    if not isinstance(text, str) or not isinstance(path, str):
        raise invalid_params("text", "输入和路径应为字符串")
    try:
        if len(text.encode()) > MAX_ENCODED_BYTES:
            raise ValueError
        value = strict_json.loads(text)
        check_value(value, stored=False)
        if len(encode_json(value)) > MAX_ENCODED_BYTES:
            raise ValueError
    except (ValueError, RecursionError, OverflowError) as exc:
        raise StorageError("SERIALIZATION_ERROR", "JSON 格式、数字、编码或容量不合法") from exc
    try:
        if len(path.encode()) > MAX_ENCODED_BYTES:
            raise ValueError
        parts = strict_json.loads(path)
        if not isinstance(parts, list) or len(parts) > 32:
            raise ValueError
        for part in parts:
            if isinstance(part, str):
                part.encode()
            elif type(part) is not int or not 1 <= part <= MAX_ENCODED_BYTES:
                raise ValueError
    except (ValueError, RecursionError) as exc:
        raise invalid_params("path", "路径应为字段名和正整数下标组成的 JSON 数组") from exc
    for part in parts:
        if isinstance(value, dict) and part in value:
            value = value[part]
        elif isinstance(value, list) and type(part) is int and part <= len(value):
            value = value[part - 1]
        else:
            return None, False
    return value, True
