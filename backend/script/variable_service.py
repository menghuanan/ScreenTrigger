"""Per-engine shared state. No VM references escape the JSON bridge."""
from copy import deepcopy
from threading import RLock
from uuid import uuid4

from ..storage import variables
from ..storage.errors import StorageError, conflict, invalid_params, resource_limit
from ..storage.lock import root_lock
from ..targets.repository import CatalogChange
from .api.vision import Resample
from .cancel import CheckpointCancelled


def check_before_change(gate):
    # Never wait for resume while holding a shared or data-root lock.
    if gate.is_cancelled():
        raise CheckpointCancelled()
    if gate.is_paused():
        raise Resample()


def receipt(row):
    types = {dict: "object", list: "array", bool: "boolean", str: "string",
             int: "number", float: "number", type(None): "null"}
    return dict(deepcopy(row), type=types[type(row["value"])] if row["present"] else "missing")


class VariableService:
    def __init__(self):
        self.lock = RLock()
        self.session = variables.empty()

    def access(self, root, scope, key, op, *args):
        if scope not in ("execution", "session", "persistent"):
            raise invalid_params("scope", "变量范围无效")
        if not variables.valid_key(key):
            raise invalid_params("key", "键名须非空、最多 128 个 UTF-8 字节，且不能是资源或凭据保留名")
        if not isinstance(op, str) or len(args) != {"read": 0, "set": 2, "delete": 2, "add": 1}.get(op):
            raise invalid_params("op", "请检查操作、值和预期修订")
        repo = root.controller.scripts.repository if scope == "persistent" else None
        with root_lock(repo.data_root.root) if repo else self.lock:
            check_before_change(root.gate)
            if repo:
                try:
                    snapshot = repo.variable_snapshot()
                except OSError as exc:
                    raise StorageError("STORAGE_ERROR", "读取持久变量失败") from exc
                store = snapshot.variables or variables.empty()
            else:
                store = self.session if scope == "session" else root.variables
            old = store["entries"].get(key, dict(revision=0, present=False, value=None, request_id=None))
            if op == "read":
                return receipt(old)
            value = args[0]
            if op == "add":
                base = old["value"] if old["present"] else 0
                if type(value) is not int or type(base) is not int or abs(value) > variables.MAX_INT:
                    raise invalid_params("value", "原子累加只接受安全整数")
                value += base
                if abs(value) > variables.MAX_INT:
                    raise resource_limit("原子累加结果超出安全整数范围")
            else:
                if type(args[1]) is not int or not 0 <= args[1] <= variables.MAX_INT:
                    raise invalid_params("expected_revision", "修订须为非负安全整数")
                if op == "delete" and value is not None:
                    raise invalid_params("value", "删除值须为空")
                if args[1] != old["revision"]:
                    raise conflict("变量修订已变化，请重新读取后再决定", field="expected_revision",
                                   details={"revision": old["revision"]})
            try:
                variables.check_value(value)
            except variables.ValueTooDeep as exc:
                raise resource_limit("变量最多嵌套 31 层") from exc
            except ValueError as exc:
                raise invalid_params("value", str(exc)) from exc
            if old["revision"] >= variables.MAX_INT:
                raise resource_limit("变量修订已达上限")
            row = dict(revision=old["revision"] + 1, request_id=str(uuid4()),
                       present=op != "delete", value=deepcopy(value))
            updated = dict(store, entries={**store["entries"], key: row})
            variables.validate(updated)
            if not repo:
                # Pause and stop use this same condition. Only the final check
                # and swap need to exclude them, never copying or encoding.
                with root.changed:
                    check_before_change(root.gate)
                    if scope == "session":
                        self.session = updated
                    else:
                        root.variables = updated
            else:
                check_before_change(root.gate)
                change = CatalogChange(targets=snapshot.targets, groups=snapshot.groups,
                                       script_metadata=snapshot.script_metadata, variables=updated)
                try:
                    repo.commit(change, snapshot.generation)
                except (StorageError, OSError) as exc:
                    # A replace can succeed before the caller observes an error.
                    try:
                        after = repo.variable_snapshot()
                    except (StorageError, OSError) as unknown:
                        raise StorageError("STORAGE_ERROR", "写入结果未知，请读取原键核对请求和修订",
                                           details={"request_id": row["request_id"],
                                                    "revision": row["revision"]}) from unknown
                    if (after.variables or variables.empty())["entries"].get(key) != row:
                        if isinstance(exc, StorageError):
                            raise
                        raise StorageError("STORAGE_ERROR", "持久变量写入失败") from exc
            return receipt(row)
