"""Bounded JSON documents shared by the variable service and catalog verifier."""
import math
from uuid import UUID

from .errors import data_corrupt, resource_limit, schema_unsupported
from .generation import encode_json

MAX_BYTES = 4 * 1024**2
MAX_INT = 2**53 - 1
FORBIDDEN = frozenset({
    "image_id", "lease", "lease_id", "authorization", "credential", "credentials",
    "password", "secret", "token", "access_token", "file_token", "output_token",
    "binding_id", "hwnd", "window_handle", "api_key",
})


def empty():
    return {"schema_version": 1, "entries": {}}


def valid_key(key):
    return (isinstance(key, str) and bool(key.strip()) and len(key.encode()) <= 128
            and key.casefold() not in FORBIDDEN)


class ValueTooDeep(ValueError):
    """A JSON container would exceed the value or receipt depth limit."""


def check_value(value, depth=0, *, stored=True):
    if type(value) in (str, bool, type(None)):
        return
    if type(value) in (int, float):
        if abs(value) > MAX_INT and (type(value) is int or value.is_integer()):
            raise ValueError("整数超出安全范围，请使用字符串")
        if not math.isfinite(value):
            raise ValueError("数值必须有限")
        return
    if not isinstance(value, (dict, list)):
        raise ValueError("变量类型非法")
    if depth >= (31 if stored else 32):
        raise ValueTooDeep("变量嵌套超过允许层数")
    if isinstance(value, dict):
        for key in value:
            if not isinstance(key, str) or (stored and key.casefold() in FORBIDDEN):
                raise ValueError("对象键非法或含有资源、凭据字段")
        value = value.values()
    for item in value:
        check_value(item, depth + 1, stored=stored)


def validate(document):
    try:
        if not isinstance(document, dict) or set(document) != {"schema_version", "entries"}:
            raise ValueError("变量文档字段非法")
        version = document["schema_version"]
        if type(version) is not int or version < 1:
            raise ValueError("版本非法")
        if version > 1:
            raise schema_unsupported("未知变量库版本")
        entries = document["entries"]
        if not isinstance(entries, dict):
            raise ValueError("entries 应为对象")
        if len(entries) > 1024 or len(encode_json(document)) > MAX_BYTES:
            raise resource_limit("变量库超过 1024 键或 4 MiB")
        for key, row in entries.items():
            if (not valid_key(key) or not isinstance(row, dict)
                    or set(row) != {"revision", "request_id", "present", "value"}
                    or type(row["revision"]) is not int or not 1 <= row["revision"] <= MAX_INT
                    or type(row["present"]) is not bool or not row["present"] and row["value"] is not None
                    or not isinstance(row["request_id"], str)
                    or str(UUID(row["request_id"])) != row["request_id"]):
                raise ValueError("变量记录非法")
            check_value(row["value"])
            if len(encode_json(row["value"])) > 512 * 1024:
                raise resource_limit("单个变量超过 512 KiB")
    except (ValueError, TypeError, RecursionError) as exc:
        raise data_corrupt(f"变量库损坏，{exc}") from exc
    return document
