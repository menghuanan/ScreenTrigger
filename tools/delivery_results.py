"""Read the existing drivers' outputs. No product imports, commands or ledger writes."""
import re

from run_acceptance import load


CARD_GROUPS = {
    **{c: "012 022 024" for c in ("046", "047", "048")},
    "049": "018 020 025", "050": "013 025", "051": "005 008 025", "052": "013 025",
    "053": "007 016 025", "054": "004 025", "055": "007 025", "056": "003 004 025",
    "057": "018 025",
    **{f"{n:03}": "026" for n in (58, 60, 61, 62, 63, 64)},
    **{f"{n:03}": "027" for n in (65, 66, 67)},
}
EXTRA_GROUPS = {
    "portable-shell": "001 003 007 012 013 017 018 022 025",
    "user-shell": "001 003 007 012 013 017 018 025",
    "quick-rates": "011 015", "rates": "011 015", "load": "015", "soak": "015",
    "desktop-soak": "015", "startup": "022", "models": "022", "ocr": "004", "reuse": "006",
}
EXPECTED = {
    "portable-shell": "介质与源码匹配，包内用户端设置撤销、取点、录制、执行、TXT 路径和重启读回正常",
    "user-shell": "用户端设置可读写，取点和框选回填正确，导入、脚本运行、停止和重启后读回正常",
    "storage": "只读源保持原状，复制与锁冲突按预期处理",
    "engine": "所选服务、作业或执行用例的断言成立",
    "native": "Rust 宿主单元及集成用例无失败",
    "migration": "所选迁移场景保持目标互斥、恢复可核实或源库不变",
    "input": "专窗接收正确，停止后无新增输入，崩溃释放持键",
    "recording": "窗口、区域、显示器三种录制均能结束、取消并返回原桌面",
    "assembly-ui": "策略增改删后原源码保留，单次识别和字段比较可保存重开",
    "properties": "只保存指定字段，精确保留其余参数，取消不改修订",
    "conditions": "阈值及缩放分步保存，其他叶和锚点不变，无效修改可放弃",
    "navigation": "回填只追加一项，显式保存前不写库，日志可跳转并返回",
    "cancel": "目标及四种工具可取消，换图后旧结果不覆盖新作业",
    "stop": "选中根停止后其他根可控，全部停止后各根已取消",
    "hotkeys": "模拟重复按键只启动一次，释放后可重启，文本和修饰键不触发",
    "picker": "取消选择程序后不进入录制状态",
    "quick-rates": "5 Hz 短采样命中且正常停止，仅用于冒烟",
    "rates": "四档监控均命中且可停止",
    "load": "完成四档资源采样并停止，不测长稳",
    "soak": "完成四档及两小时采样，RSS 增长不超过 10%",
    "desktop-soak": "持续运行至少两小时，RSS 增长不超过 10%",
    "startup": "冷、热三组各 20 次有效，冷启动 p95 满足各组限值",
    "models": "各模型组合、损坏降级和恢复符合预期",
    "ocr": "四语及补充样本符合各自准确率与时延要求",
    "reuse": "观察到句柄复用后拒绝旧绑定并识别新窗口",
}


def links(items, name, groups):
    # A directly selected driver still belongs to its repair cards. A card selection narrows it.
    cards = [c for c in CARD_GROUPS if name in groups.get(c, ()) and (c in items or (name in items and int(c) < 58))]
    numbers = {n for c in cards for n in CARD_GROUPS[c].split()}
    numbers.update(EXTRA_GROUPS.get(name, "").split())
    return cards, ["TEST-" + n for n in sorted(numbers)]


def log_tail(path):
    if not path.is_file():
        return ""
    with path.open("rb") as stream:
        stream.seek(max(0, path.stat().st_size - 32768))
        return stream.read().decode("utf8", errors="replace")


def diagnostic(log):
    lines = [s.strip() for s in log.splitlines() if s.strip() and not s.startswith(("> ", "exit="))]
    errors = [s for s in lines if re.search(r"Error:|Exception:|^FAIL:|^ERROR:|^error[:\[]|FAILED$|失败|错误", s)]
    return " ".join((errors or lines)[-3:])[:480]


def observations(folder, name, cards, ui, modes):
    """Return one human-readable observation and any stricter status from the driver."""
    def read(rel):
        return load(folder / rel)

    if name in ("user-shell", "portable-shell"):
        data = read("window/window.json")
        if data["status"] == "FAIL":
            return data.get("error") or "用户端窗口脚本失败", "FAILED"
        if data["status"] != "PASS" or not data["steps"]:
            raise ValueError("用户端窗口记录缺少终态或步骤")
        summary = f"用户端记录 {len(data['steps'])} 项观察，首屏就绪 {data['ready_ms']} ms"
        if name == "portable-shell":
            media = read("media.json")
            summary = f"校验 {media['files']} 个文件，{summary}，更新反馈为“{data['update_result']}”"
        return summary, None
    if name in ui:
        data = read("window/ui_remediation_receipt.json")
        if data["scenario"] != name:
            raise ValueError("界面记录的场景不匹配")
        if data["status"] == "FAIL":
            return data.get("error") or "界面脚本失败", "FAILED"
        if data["status"] not in ("COMPLETED", "PARTIAL"):
            raise ValueError("界面结果缺少终态")
        details = [str(x["detail"]) for x in data.get("steps", [])]
        missing = data.get("unobserved") or []
        if missing:
            details.append("未观察到 " + "、".join(missing))
        text = " · ".join(details) or "界面断言已执行，应用正常关闭"
        return text, "PARTIAL" if missing or data["status"] == "PARTIAL" else None
    if name in modes:
        rows = read(f"{name}/results.json")
        if not rows:
            raise ValueError("没有契约用例")
        bad = [r for r in rows if r["status"] != "PASS"]
        if bad:
            return f"{len(bad)}/{len(rows)} 项异常。{bad[0]['name']} {bad[0].get('error', '')[:300]}", "FAILED"
        return f"{len(rows)} 项契约断言通过", None
    if name in ("storage", "engine", "native"):
        path = folder / "commands.log"
        if name == "native":
            # Cargo prints a separate summary for each test binary, often far apart.
            text = path.read_text(encoding="utf8", errors="replace")
            counts = re.findall(r"test result: (?:ok|FAILED)\. (\d+) passed; (\d+) failed; (\d+) ignored", text)
            if not counts:
                raise ValueError("未找到 Rust 统计")
            passed, failed, ignored = (sum(map(int, col)) for col in zip(*counts))
            if failed:
                return f"{failed} 项失败。{diagnostic(text)}", "FAILED"
            if not passed:
                raise ValueError("没有运行 Rust 用例")
            return f"{passed} 项通过，{ignored} 项忽略", "PARTIAL" if ignored else None
        text = log_tail(path)
        match = re.search(r"Ran (\d+) tests? in ", text)
        if not match or not int(match[1]):
            raise ValueError("未找到 Python 用例统计")
        summary = text[match.end():]
        ok = re.search(r"^OK(?: \((.+)\))?\s*$", summary, re.M)
        if not ok:
            return diagnostic(text) or "未找到成功终态", "FAILED"
        return f"执行 {match[1]} 项" + (f"，{ok[1]}" if ok[1] else "，断言通过"), "PARTIAL" if ok[1] else None
    if name == "migration":
        data = read("migration.json")
        if not cards:
            cards = ["046", "047", "048"]
        rows = [(c, data["task_" + c]) for c in cards]
        if any(not row for _, row in rows):
            raise ValueError("迁移报告缺少观察记录")
        errors = [c + " " + row["error"] for c, row in rows if "error" in row]
        if errors:
            return " · ".join(errors), "FAILED"
        return "、".join(c for c, _ in rows) + " 的迁移断言已完成", None
    if name == "recording":
        cases = read("recording/run.json")["cases"]
        states = {c["scope"]: c["status"] for c in cases}
        if set(states) != {"window", "region", "display"}:
            raise ValueError("录制范围不齐")
        text = []
        for scope, status in states.items():
            row = read(f"recording/{scope}/observed.json")
            if row["status"] != status:
                raise ValueError("录制分项与汇总不一致")
            text.append(f"{scope} {status} {row.get('reason', '')}".strip())
        status = ("FAILED" if "FAIL" in states.values() else
                  "BLOCKED" if "BLOCKED" in states.values() else
                  None if set(states.values()) == {"PASS"} else "PARTIAL")
        return " · ".join(text), status
    if name == "input":
        data = read("input/observations.json")
        return (f"停止用时 {data['stop_during_input']['terminal_ms']:.1f} ms，"
                f"崩溃后释放用时 {data['crash_cleanup_and_restart']['release_ms']:.1f} ms"), None
    if name in ("quick-rates", "rates", "load", "soak"):
        dev = name in ("quick-rates", "rates")
        rows = read("rates/rates.json" if dev else f"{name}/metrics.json")["runs"]
        expected = [5] if name == "quick-rates" else [1, 5, 10, 30] + ([1] if name == "soak" else [])
        if [r["requested_hz" if dev else "hz"] for r in rows] != expected:
            raise ValueError("采样档位不完整")
        hz = " / ".join(f"{r['actual_hz' if dev else 'effective_hz']:.2f}" for r in rows)
        text = f"实测 {hz} Hz"
        if name == "soak":
            text += f"，长稳 RSS 增长 {rows[-1]['rss_growth']:.2%}"
            if rows[-1]["rss_growth"] > .10:
                return text, "FAILED"
        return text, None
    if name == "desktop-soak":
        row = read("desktop/result.json")
        text = f"运行 {row['runningSeconds']:.1f} 秒，RSS 增长 {row['growth']:.2%}"
        return text, "FAILED" if row["runningSeconds"] < 7200 or row["growth"] > .10 else None
    if name == "models":
        return ("模型组合与恢复断言通过", None) if read("profiles/result.json")["passed"] else ("模型对照失败", "FAILED")
    if name == "startup":
        results = []
        for mode in ("cold", "warm"):
            row = read(mode + "/result.json")
            groups = row["groups"]
            if set(groups) != {"lua", "zh", "ko"}:
                raise ValueError("启动组不齐")
            values = " / ".join(f"{k} {v['p95_ms']} ms ({v['count']} 次)" for k, v in groups.items())
            results.append(f"{mode} p95 {values}")
            if not row["passed"] or any(v["count"] != 20 for v in groups.values()):
                if mode == "cold" and not (folder / "warm/result.json").exists():
                    results.append("冷测未通过，热测未执行")
                return " · ".join(results), "FAILED"
        return " · ".join(results), None
    if name == "ocr":
        results = []
        for part in ("standard", "ocr"):
            scores = read(part + "/metrics.json")["scores"]
            if not scores:
                raise ValueError("未找到 OCR 成绩")
            results.append(" / ".join(f"{lang} CER {r['cer']:.2%}" if r["cer"] is not None
                                      else f"{lang} 空白样本误报 {r['empty_false_positives']}"
                                      for lang, r in scores.items()))
            if any(r["over_5s"] or (part == "standard" and
                   (not r["cer_pass"] or r["latency_ms"]["95"] > 1000)) for r in scores.values()):
                if part == "standard":
                    return "标准 " + results[0] + "，未达标，补充样本未执行", "FAILED"
                return "补充 " + results[1] + "，存在超过 5 秒的样本", "FAILED"
        return "标准 " + results[0] + " · 补充 " + results[1], None
    if name == "reuse":
        row = read("reuse/observations.json")
        if not row["allocation"]["reused"]:
            return "观察期内系统未复用句柄", "BLOCKED"
        return "旧绑定返回 " + row["stale_error"], "FAILED" if row["stale_error"] != "WINDOW_NOT_FOUND" else None
    raise ValueError("没有对应的结果读取器")
