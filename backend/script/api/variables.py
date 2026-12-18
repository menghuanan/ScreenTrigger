"""Value-only operations for the script VM. One disposable worker per regex request."""
import multiprocessing
import re
import time

from ...storage.errors import StorageError
from ...worker_process import WorkerProcess
from ..cancel import CheckpointCancelled
from ..json_bridge import MAX_SAFE_INT

REGEX_SECONDS = 2.0


def _match(text, pattern, group, mode):
    try:
        compiled = re.compile(pattern)
        if group > compiled.groups:
            return "INVALID_PARAMS", "捕获组编号超出范围", "group"
        values = []
        size = 0
        for match in compiled.finditer(text):
            value = match.group(group)
            if mode == "first":
                return None, value, None
            size += len(value or "")
            if len(values) >= 256 or size > 65536:
                return "RESOURCE_LIMIT", "正则提取结果超过上限", "pattern"
            values.append(value)
        return None, values if mode == "all" else None, None
    except (re.error, OverflowError, RecursionError, ValueError) as exc:
        return "INVALID_PARAMS", f"正则表达式无效：{exc}", "pattern"


def _worker(sender, *args):
    with sender:
        sender.send(_match(*args))


def regex_extract(gate, text, pattern, group, mode):
    if not isinstance(text, str) or len(text) > 32768:
        raise StorageError("INVALID_PARAMS", "请输入不超过 32768 个字符的文本", field="text")
    if not isinstance(pattern, str) or len(pattern) > 512:
        raise StorageError("INVALID_PARAMS", "表达式最多 512 个字符", field="pattern")
    if type(group) is not int or group < 0:
        raise StorageError("INVALID_PARAMS", "捕获组应为非负整数", field="group")
    if mode not in ("first", "all"):
        raise StorageError("INVALID_PARAMS", "请选择 first 或 all", field="mode")

    gate.checkpoint()
    deadline = time.monotonic() + REGEX_SECONDS
    receiver, sender = multiprocessing.Pipe(duplex=False)
    with receiver, sender:
        worker = WorkerProcess(target=_worker, args=(sender, text, pattern, group, mode),
                               name="ScreenTrigger.Regex", daemon=True)
        try:
            worker.start()
            sender.close()
            # A blocking pause checkpoint here would leave the regex running unbounded.
            while True:
                if gate.is_cancelled():
                    raise CheckpointCancelled()
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    raise StorageError("WAIT_TIMEOUT", "正则提取超时，已终止计算", field="pattern")
                if receiver.poll(min(.02, remaining)):
                    code, value, field = receiver.recv()
                    if time.monotonic() >= deadline:
                        raise StorageError("WAIT_TIMEOUT", "正则提取超时", field="pattern")
                    break
        except (EOFError, OSError) as exc:
            raise StorageError("RESOURCE_LIMIT", "正则隔离进程不可用") from exc
        finally:
            if worker.pid is not None:
                if worker.is_alive():
                    worker.kill()
                worker.join()
                worker.close()
    gate.checkpoint()
    if code:
        raise StorageError(code, value, field=field)
    return value


def execution_counter(root, name, op, value, include_children):
    if not isinstance(name, str) or not name.strip() or len(name) > 64:
        raise StorageError("INVALID_PARAMS", "计数名称需要 1 至 64 个字符", field="name")
    if op not in ("init", "add", "reset", "read") or type(include_children) is not bool:
        raise StorageError("INVALID_PARAMS", "计数操作或子调用选项无效")
    if type(value) is not int or abs(value) > MAX_SAFE_INT:
        raise StorageError("INVALID_PARAMS", "计数值应为安全整数", field="value")
    # Child VMs are synchronous. Only the root's execution thread writes this map.
    counters = root.counters
    current = counters.get(name, 0)
    if op == "read" or (len(root.stack) > 1 and not include_children) or (op == "init" and name in counters):
        return current
    result = current + value if op == "add" else value
    if abs(result) > MAX_SAFE_INT or (len(counters) >= 256 and name not in counters):
        raise StorageError("RESOURCE_LIMIT", "计数值或名称数超过上限")
    counters[name] = result
    return result
