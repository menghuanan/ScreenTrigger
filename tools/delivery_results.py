"""Read the existing drivers' outputs. No product imports, commands or ledger writes."""
import re

from run_acceptance import digest, load


CARD_GROUPS = {
    **{c: "012 022 024" for c in ("046", "047", "048")},
    "049": "018 020 025", "050": "013 025", "051": "005 008 025", "052": "013 025",
    "053": "007 016 025", "054": "004 025", "055": "007 025", "056": "003 004 025",
    "057": "018 025",
    **{f"{n:03}": "026" for n in (58, 60, 61, 62, 63, 64)},
    **{f"{n:03}": "027" for n in (65, 66, 67)},
    **{f"{n:03}": "027" for n in range(68, 78)},
    "078": "029",
    "079": "028",
    "080": "028 029",
    **{f"{n:03}": "028" for n in (81, 82, 83)},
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
    "flow-ui": "二阶段 16 张卡生成和手改，折叠、展开、复制后焦点随选中行，Home 回首行，保存重开并执行",
    "stage2-diagnostic": "原主链目标内单击一次，Ctrl、Shift、S 顺序按下并逆序释放，共六条键消息",
    "stage2-window": "WinUI 保存重开同一修订，专窗六条路径核对采样、调用栈、动作 ID 和终态，等待到期后已授权 TXT 字节不变",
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
    # Explicit cards always link; driver names auto-link repair cards (<058) and stage2 links 068..083.
    cards = [
        c for c in CARD_GROUPS
        if name in groups.get(c, ())
        and (
            c in items
            or (name in items and (int(c) < 58 or (68 <= int(c) <= 83 and name in ("flow-ui", "stage2-window", "engine", "assembly"))))
            or ("stage2" in items and 68 <= int(c) <= 83)
            or ("stage2-core" in items and name in ("engine", "assembly") and 68 <= int(c) <= 83)
        )
    ]
    if name == "stage2-diagnostic":
        cards = ["078", "080"]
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


def assembly_navigation(samples):
    """Distinguish an incomplete UI trace from a recorded keyboard failure."""
    rows = {}
    for phase in ("collapse", "expand", "duplicate", "home"):
        sample = samples.get(phase, {})
        fields = ("matched", "foreground", "owned", "in_list", "collapsed", "loop", "marker")
        if (type(sample.get("row")) is not int or not sample.get("chain") or
                any(type(sample.get(key)) is not bool for key in fields)):
            return f"缺少装配台焦点记录 {phase}", "PARTIAL"
        rows[phase] = sample["row"]
        if (not all(sample[k] for k in ("matched", "foreground", "owned", "in_list")) or
                not sample["chain"][-1].endswith("/AssemblySteps") or
                sample["collapsed"] != (phase == "collapse") or
                not sample["marker" if phase == "home" else "loop"]):
            return f"装配台焦点或选中项不符 {phase}", "FAILED"
    if not (0 < rows["collapse"] == rows["expand"] < rows["duplicate"] and rows["home"] == 1):
        return f"装配台复制或 Home 选中行错误 {rows}", "FAILED"
    return f"循环第 {rows['expand']} 行复制到第 {rows['duplicate']} 行，Home 选中首行", None


def window_sources(folder, scenarios):
    """Bind the UI receipt, saved files, host reloads and actual call stacks."""
    main = scenarios.get("main_chain", {})
    legacy = scenarios.get("legacy_recording_roundtrip", {})
    child_only = scenarios.get("child_click", {})
    parts = []
    if main.get("status") == "PASS":
        parts.extend(("parent", "child"))
    elif child_only.get("status") == "PASS":
        parts.append("child")
    if legacy.get("status") == "PASS":
        parts.append("legacy")
    if not parts:
        return "", None
    ui = folder / "window"
    proof = load(ui / "ui_remediation_receipt.json")
    if proof.get("status") == "FAIL" or proof.get("app_exit_code", 0) != 0:
        return "WinUI 保存重开失败", "FAILED"
    if (proof.get("scenario") != "stage2-sources" or proof.get("status") != "COMPLETED"
            or proof.get("app_exit_code") != 0 or proof.get("unobserved") != []):
        return "WinUI 保存重开未完成", "PARTIAL"
    ids = {}
    for part in parts:
        name = "legacy_recording_roundtrip" if part == "legacy" else "main_chain"
        if part == "child" and "parent" not in parts:
            name = "child_click"
        row = scenarios[name]
        meta = row.get("sources", {}).get(part, {})
        check = proof.get("checks", {}).get(part, {})
        sid = ids[part] = check.get("script_id")
        if not sid or not row.get("execution_id") or check.get("reopened") is not True or not meta:
            return f"{part} 重开或执行缺证", "PARTIAL"
        files = [ui / f"{part}.lua", ui / f"{part}-saved.lua", folder / f"stage2-window/{name}-{part}.lua"]
        if (meta.get("id") != sid or meta.get("revision") != check.get("revision")
                or meta.get("revision") != (2 if part == "legacy" else 1)
                or meta.get("source_sha256") != check.get("sha256")
                or any(digest(path) != check.get("sha256") for path in files)):
            return f"{part} 源码、修订或脚本 ID 不符", "FAILED"
        if part == "legacy":
            before = row["sources"].get("recording", {})
            original = ui / "recording.lua"
            expected = "-- 手改无关行\r\n".encode() + original.read_bytes().replace(b"wait(0.05)", b"wait(0.06)", 1)
            if (before.get("id") != sid or before.get("revision") != 1 or
                    before.get("source_sha256") != digest(original) or expected != files[0].read_bytes()
                    or row.get("observed", {}).get("calls") != [[sid]]):
                return "旧录制原件、修改范围或执行 ID 不符", "FAILED"
        elif digest(ui / f"{part}.draft.lua") == check["sha256"]:
            return f"{part} 草稿未修改", "FAILED"
    if "child" in ids and "parent" not in ids:
        click = child_only.get("click_check", {})
        observed = child_only.get("observed", {})
        event_id = click.get("action_id")
        if (child_only.get("source_kind") != "assembly" or observed.get("calls") != [[ids["child"]]]
                or click.get("status") != "PASS" or click.get("inside") is not True
                or not event_id or observed.get("action_ids") != [event_id]
                or not click.get("target") or click["target"] != click.get("screen_received")
                or observed.get("clicks") != 1 or observed.get("button_ups") != 1
                or observed.get("samples") != 2 or observed.get("releases") != 2
                or child_only.get("key_check", {}).get("status") != "PASS" or observed.get("key_edges") != 0):
            return "独立子脚本调用、点击、采样释放或零键消息不符", "FAILED"
    if "parent" in ids:
        parent, child = ids["parent"], ids["child"]
        if (main.get("source_kind") != "assembly" or parent == child or
                f'call_script("{child}",' not in (ui / "parent.lua").read_text("utf-8") or
                main.get("observed", {}).get("calls") != [[parent], [parent, child]]):
            return "装配台父子脚本与实际调用链不符", "FAILED"
    return f"WinUI 重开与宿主执行核对 {len(parts)} 份源码", None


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
        if name == "flow-ui":
            evidence = read("window/flow-execution.json")
            if evidence["status"] != "PASS":
                return evidence.get("error") or "装配台保存源码执行失败", "FAILED"
            sources = {"region": "region.lua", "control": "control.lua"}
            saved = data.get("checks", {}).get("flow-ui-16-cards", {})
            if not saved.get("script_id") or saved.get("revision") != 2 or evidence.get("stale_save") != "CONFLICT":
                missing.append("修订 2 或冲突记录")
            hashes = {file: digest(folder / "window" / file) for file in ("saved.lua", *sources.values())}
            if saved.get("sha256") != hashes["saved.lua"] or evidence.get("sha256") != hashes["saved.lua"]:
                return "装配台修订 2 的文件与运行哈希不一致", "FAILED"
            for run in ("high", "low", "fault", "miss", "debug", "assert", "region", "control"):
                record = evidence["runs"].get(run, {})
                if not record.get("execution_id") or not record.get("script_id") or record.get("status") != "PASS":
                    missing.append(run)
                elif (record.get("sha256") != hashes[sources.get(run, "saved.lua")] or
                      (run in sources) == (record["script_id"] == saved.get("script_id"))):
                    return f"{run} 执行来源与脚本 ID 或哈希不符", "FAILED"
            navigation, state = assembly_navigation(data.get("assembly_navigation", {}))
            if state == "FAILED":
                return navigation, state
            if state == "PARTIAL":
                missing.append(navigation)
            else:
                details.append(navigation)
            for n in range(68, 84):
                key = f"TASK-{n:03}"
                card = evidence["cards"].get(key, {})
                if n in (70, 71, 73, 77) and "control" not in card.get("executions", []):
                    missing.append(key + " 生成流程对照")
                if (card.get("status") != "PASS" or not all(card.get(field) for field in
                        ("generated", "returned", "reopened", "executions")) or
                        any(evidence["runs"].get(run, {}).get("status") != "PASS" for run in card["executions"])):
                    missing.append(key)
            if not missing:
                details.append("16 卡源码复读及运行记录齐备，待人工复核")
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
    if name in ("stage2-window", "stage2-diagnostic"):
        if name == "stage2-window" and not (folder / "stage2-window/stage2_window_report.json").is_file():
            ui_record = folder / "window/ui_remediation_receipt.json"
            if ui_record.is_file():
                ui_result = load(ui_record)
                if ui_result.get("status") == "FAIL":
                    return f"WinUI 保存重开失败，专窗未启动。{ui_result.get('error', '')}", "FAILED"
        data = read("stage2-window/stage2_window_report.json")
        required = ["main_chain"]
        if name == "stage2-window":
            required.extend(["miss", "timeout", "cancel", "child_error", "legacy_recording_roundtrip"])
        scenarios = data["scenarios"]
        pending = [k for k in required if scenarios.get(k, {}).get("status") != "PASS"]
        if name == "stage2-window" and data.get("held_key_cancel", {}).get("status") != "PASS":
            pending.append("held_key_cancel")
        main = scenarios.get("main_chain", {})
        click, keys = main.get("click_check", {}), main.get("key_check", {})
        win = main.get("window", {})
        first = win.get("first", {}).get("keys")
        edges = win.get("keys")
        expected = [["down", 17], ["down", 16], ["down", 83], ["up", 83], ["up", 16], ["up", 17]]
        detail = []
        if name == "stage2-window":
            conflict_hash = data.get("blocked_diagnostic_sha256")
            if conflict_hash:
                prior = folder.parent / "stage2-diagnostic/stage2-window/stage2_window_report.json"
                if not prior.is_file() or digest(prior) != conflict_hash:
                    return "同批原键占用凭据缺失或变化", "FAILED"
            if "child_click" in scenarios or conflict_hash:
                probe = data.get("shortcut_before_host", {})
                if (main.get("status") != "BLOCKED" or "execution_id" in main or data["status"] == "PASS"
                        or probe.get("winerror") != 1409 or probe.get("status") != "occupied"
                        or "execution_id" in data.get("held_key_cancel", {})):
                    return "独立诊断与原键阻塞记录矛盾", "FAILED"
                child = scenarios.get("child_click", {})
                if child.get("status") == "FAIL":
                    pending.append("child_click")
                detail.append("独立子脚本单击 " + child.get("status", "缺证"))
                detail.append("持键停止 " + data.get("held_key_cancel", {}).get("status", "缺证"))
            if main.get("status") == "BLOCKED":
                detail.append("其余五条路径完成 " + str(sum(
                    scenarios.get(k, {}).get("status") == "PASS" for k in required[1:])) + "/5")
            timeout = scenarios.get("timeout", {})
            txt = timeout.get("txt", {})
            if timeout.get("status") == "PASS":
                if (txt.get("authorized") is not True or txt.get("mode") != "append" or
                        not txt.get("execution_id") or txt["execution_id"] != timeout.get("execution_id") or
                        not txt.get("before_sha256") or not txt.get("after_sha256") or
                        not (folder / "stage2-window/readonly.txt").is_file()):
                    pending.append("已授权 TXT 原件或执行记录")
                    detail.append("已授权 TXT 缺证")
                elif (txt.get("unchanged") is not True or txt.get("exports") != 0 or
                      txt["before_sha256"] != txt["after_sha256"] or
                      txt["after_sha256"] != digest(folder / "stage2-window/readonly.txt")):
                    return "只读等待的 TXT 字节、哈希或导出事件不符", "FAILED"
                else:
                    detail.append("到期场景已授权 TXT 字节不变、零导出")
            if data.get("status") != "FAIL":
                message, state = window_sources(folder, scenarios)
                if state == "FAILED":
                    return message, state
                if state:
                    pending.append(message)
                if message:
                    detail.append(message)
        if click.get("status") == "PASS":
            detail.append(f"单击实收 {click.get('screen_received')}")
        if edges is not None:
            detail.append(f"键消息初读 {len(first) if first is not None else '缺证'}，末读 {len(edges)}/6")
        if "queue" in win:
            queued = [[e.get("direction"), e.get("vk")] for e in win["queue"]]
            detail.append(f"专窗队列 {len(queued)}/6")
            if queued != edges:
                detail.append("队列与窗口过程键序不同")
            elif queued != expected:
                detail.append("出队时键序已不完整或不符")
            if all("host_tag" in e for e in win["queue"]):
                detail.append(f"宿主标记 {sum(e['host_tag'] is True for e in win['queue'])}/{len(queued)}")
        if edges is not None:
            missing = [{17: "Ctrl", 16: "Shift", 83: "S"}[key] + ("↓" if direction == "down" else "↑")
                       for direction, key in expected if [direction, key] not in edges]
            if missing:
                detail.append("缺 " + " ".join(missing))
        checks = [data.get("shortcut_before_host"), main.get("shortcut_before_execution"),
                  main.get("shortcut_after_execution")]
        for label, probe in zip(("宿主启动前", "执行前", "异常后"), checks):
            if probe:
                value = {"available": "已释放" if probe.get("released") else "释放未确认",
                         "occupied": "已占用", "unknown": "未知"}.get(probe["status"], "未知")
                detail.append(f"{label} {value}" + (f" ({probe['winerror']})" if "winerror" in probe else ""))
        if main.get("status") == "PASS":
            if name == "stage2-diagnostic" and main.get("source_kind") != "handwritten":
                pending.append("原手写链来源")
            if not all(p and p.get("status") == "available" and p.get("released") is True for p in checks[:2]):
                pending.append("快捷键占用检查")
            if click.get("status") != "PASS" or not click.get("action_id") or click.get("inside") is not True:
                pending.append("点击确认")
            if (keys.get("status") != "PASS" or not isinstance(first, list) or first != expected[:len(first)]
                    or not keys.get("action_id") or keys.get("action_id") == click.get("action_id")
                    or win.get("settled") is not True or win.get("overflow") is not False
                    or win.get("snapshot", {}).get("held") != [] or win.get("receiver", {}).get("queued_held") != []
                    or edges != expected or keys.get("received") != expected
                    or keys.get("queued") != expected
                    or [[e.get("direction"), e.get("vk")] for e in win.get("queue", [])] != expected):
                pending.append("键消息确认")
            if main.get("observed", {}).get("action_ids") != [click.get("action_id"), keys.get("action_id")]:
                pending.append("动作 ID 对照")
            cleanup = data.get("cleanup", {})
            if (cleanup.get("host_closed") is not True or cleanup.get("worker_exit") != 0
                    or cleanup.get("cursor") is not True or cleanup.get("foreground") is not True):
                pending.append("专窗清理")
        summary = "，".join(detail)
        status = data["status"]
        if (status == "FAIL" or any(r["status"] == "FAIL" for r in scenarios.values())
                or data.get("held_key_cancel", {}).get("status") == "FAIL"
                or click.get("status") == "FAIL" or keys.get("status") == "FAIL"):
            failed = next((r for r in [*scenarios.values(), data.get("held_key_cancel", {})]
                           if r.get("status") == "FAIL"), {})
            error = failed.get("terminal", {}).get("error") or {}
            cause = error.get("code") or failed.get("error", "")[:240]
            failed_names = [k for k, r in scenarios.items() if r.get("status") == "FAIL"]
            if data.get("held_key_cancel", {}).get("status") == "FAIL":
                failed_names.append("held_key_cancel")
            if data.get("cleanup", {}).get("foreground") is False:
                failed_names.append("原前台恢复")
            reason = data.get("error") or "专窗失败 " + "、".join(failed_names or ["清理"])
            return " · ".join(filter(None, (reason, failed.get("step"), summary, cause))), "FAILED"
        if status == "BLOCKED":
            reason = data.get("error") or main.get("reason") or "专窗阻塞"
            if any(p and p.get("status") == "occupied" and p.get("winerror") == 1409 for p in checks[:2]):
                summary += "。请核对系统或应用的全局快捷键。1409 不包含占用进程，请勿反复重跑"
            if "window foreground" in reason and data.get("activation"):
                attempt = data["activation"][-1]
                summary += f"。前台激活未确认，首次绑定前辅助激活结果 {attempt.get('fallback')}"
            return " · ".join(filter(None, (reason, summary))), "BLOCKED"
        if status != "PASS" or pending:
            return "专窗未完成 " + "、".join(pending) + " · " + summary, "PARTIAL"
        return f"专窗 {len(required)} 条路径完成，{summary}，待复核", None
    raise ValueError("没有对应的结果读取器")
