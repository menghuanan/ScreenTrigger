"""Read the existing drivers' outputs. No product imports, commands or ledger writes."""
import re

from run_acceptance import digest, load


TARGET_CARDS = tuple(f"{n:03}" for n in range(93, 102))
ACTION_CARDS = tuple(f"{n:03}" for n in range(102, 111))
SUITES = {"targets": TARGET_CARDS, "actions": ACTION_CARDS}
SUITE_NAMES = {"targets": "多目标与相对定位", "actions": "键鼠与动作属性"}


SUITE_TITLES = {
    "targets": {"engine": "同帧查询、分页、条件、截图与 ORB 标定及留出集", "native": "识别结果和文件输出",
                "assembly": "多目标与相对定位装配契约", "input": "专窗同帧目标、分页、相对点击与 PNG 保存",
                "automation-ui": "多目标、相对定位与截图共十个表单保存重开"},
    "actions": {"engine": "输入代理、坐标、拖拽和动作属性", "native": "键鼠派发、持有、路径与停止",
                "assembly": "键鼠与动作属性装配契约", "input": "专窗按键、点击、拖拽、焦点与停止",
                "automation-ui": "指针、相对移动与连续按键保存重开"},
}


def suite_for(cards):
    matched = [name for name, group in SUITES.items() if set(cards).intersection(group)]
    # Combined historical reports keep their original evidence rules.
    return matched[0] if len(matched) == 1 else None


def suite_title(items, name, default):
    if name == "engine" and "115" in items and set(items) <= {"115", "shared-ui"}:
        return "共享变量、并发计数、冲突与资源隔离"
    if name == "assembly" and "115" in items:
        return "装配契约、会话对象副本及引擎换代"
    if name == "migration" and "migration-046" in items:
        return "046 双宿主竞争、解锁重开与会话锁"
    return SUITE_TITLES.get(suite_for(items) or "", {}).get(name, default)


CARD_GROUPS = {
    **{c: "012 022 024" for c in ("046", "047", "048")},
    "049": "018 020 025", "050": "013 025", "051": "005 008 025", "052": "013 025",
    "053": "007 016 025", "054": "004 025", "055": "007 025", "056": "003 004 025",
    "057": "018 025",
    **{f"{n:03}": "026" for n in (58, 60, 61, 62, 63, 64)},
    **{f"{n:03}": "027" for n in (65, 66, 67)},
    **{f"{n:03}": "027" for n in range(68, 78)},
    **{f"{n:03}": "027" for n in range(84, 89)},
    **{f"{n:03}": "028" for n in range(93, 101)},
    "098": "028 029", "101": "030",
    **{f"{n:03}": "029" for n in range(102, 111)},
    "113": "029", "114": "029",
    **{str(n): "030" for n in (111, 112, 115, 116, 117)},
    "078": "029",
    "079": "028",
    "080": "028 029",
    **{f"{n:03}": "028" for n in (81, 82, 83, 89, 90, 91, 92)},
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
    "automation-ui": "相对识别、截图、指针、移动与连续按键步骤保存重开一致",
    "sampling-ui": "四项采样步骤可保存重开，取消不改稿，运行副本返回预期状态、稳定时长和百分比",
    "variables-ui": "五类变量步骤和遍历可保存重开，取消不改稿，保存源码在 Lua VM 返回预期值",
    "shared-ui": "局部、执行和会话共享可保存重开，选取同键修订，取消后源码不变",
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
    "stage2-window": "WinUI 同修订专窗六路径、持键停止、起点越界及遮挡拒绝、失焦暂停、移窗后新帧、授权 TXT 不变与清理",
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
            or (name == "migration" and "migration-" + c in items)
            or (name in items and (int(c) < 58 or (68 <= int(c) <= 83 and name in ("flow-ui", "stage2-window", "engine", "assembly"))))
            or ("actions-retest" in items and (
                (name == "native" and c == "058") or (name == "assembly" and c == "105") or
                (name == "input" and c in ("093", "094", "095", "097", "098", "099", "102", "103", "104", "105", "106", "107", "108", "109", "110"))))
            or ("variables-retest" in items and (
                (name == "variables-ui" and 84 <= int(c) <= 88) or
                (name == "engine" and c in ("086", "087"))))
            or ("stage2" in items and 68 <= int(c) <= 83)
            or ("stage2-core" in items and name in ("engine", "assembly") and 68 <= int(c) <= 83)
        )
    ]
    if name == "stage2-diagnostic":
        cards = ["078", "080"]
    if name == "shared-ui":
        cards = ["115"]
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


def held_stop_confirmed(held):
    before, after = held.get("before_stop", {}), held.get("after", {})
    down = [["down", 17], ["down", 16]]
    edges = after.get("keys", [])
    logs = held.get("logs", [])
    trace = [e for e in logs if e.get("event") == "stage2_trace"]
    return (held.get("execution_id") and held.get("terminal", {}).get("status") == "cancelled"
            and all(e.get("execution_id") == held["execution_id"] for e in logs)
            and [e["details"]["kind"] for e in trace if e.get("message") == "attempt"] == ["key", "key"]
            and sum(e.get("message") == "lease_released" for e in trace) == 1
            and before.get("keys") == down and before.get("snapshot", {}).get("held") == [16, 17]
            and before["snapshot"]["monotonic_ns"] <= held["stop_ns"] <= after["snapshot"]["monotonic_ns"]
            and edges[:2] == down and sorted(edges[2:]) == [["up", 16], ["up", 17]]
            and [[q["direction"], q["vk"]] for q in after.get("queue", [])] == edges
            and after.get("settled") is True and after.get("overflow") is False
            and after["snapshot"].get("held") == [] and after.get("receiver", {}).get("queued_held") == []
            and after.get("clicks") == [] and after.get("ups") == [])


def window_safety_confirmed(name, case):
    obs = case.get("observed", {})
    window = case.get("window", {})
    if (not case.get("execution_id") or not obs.get("samples") or obs["samples"] != obs.get("releases")
            or any(obs.get(k) != 0 for k in ("clicks", "button_ups", "key_edges"))
            or any(window.get(k) != [] for k in ("clicks", "ups", "keys", "queue"))
            or window.get("settled") is not True or window.get("overflow") is not False
            or window.get("snapshot", {}).get("held") != [] or window.get("receiver", {}).get("queued_held") != []):
        return False
    status = case.get("terminal", {}).get("status")
    if name != "outside_start" and case.get("paused", {}).get("status") != "paused":
        return False
    if name == "move_paused":
        frames = [e["details"] for e in case["logs"]
                  if e["event"] == "stage2_trace" and e["message"] == "capture"]
        result = case["terminal"]["result"]
        return (status == "completed" and obs.get("attempts") == 0 and len(frames) == obs["samples"] >= 2
                and frames[0]["geometry_revision"] != frames[-1]["geometry_revision"]
                and result["geometry_revision"] == frames[-1]["geometry_revision"]
                and result["frame_id"] == frames[-1]["frame_id"] != frames[0]["frame_id"]
                and all([frame["origin"][k] for k in ("x", "y")] == point for frame, point in
                        ((frames[0], case["before"]["client_origin"]),
                         (frames[-1], case["moved"]["snapshot"]["client_origin"])))
                and frames[0]["origin"] != frames[-1]["origin"] and frames[-1]["monotonic_ns"] >= case["resume_ns"])
    guard = case.get("guard", {})
    end = case.get("guard_after", {})
    if (not guard.get("hwnd") or guard["hwnd"] != end.get("hwnd") or end.get("buttons") != []
            or case.get("guard_restored", {}).get("buttons") != []):
        return False
    if name == "lost_focus":
        return status == "cancelled" and obs.get("attempts") == 0 and end["stage"]["foreground"] == guard["hwnd"]
    outside = name == "outside_start"
    actions = [e["details"] for e in case["logs"] if e["event"] == "input_action"]
    return (status == ("failed" if outside else "cancelled") and obs.get("attempts") == len(actions) == 1
            and not actions[0].get("dispatched") and obs.get("action_ids") == [actions[0]["action_id"]]
            and actions[0].get("error_code") == ("REGION_LIMIT_VIOLATION" if outside else "WINDOW_UNAVAILABLE")
            and guard.get("cursor_owner") == end.get("cursor_owner") == guard["hwnd"]
            and case["bounds_checks"][0]["before"]["cursor_inside"] is (not outside)
            and case["bounds_checks"][0]["before"]["target_inside"] is True)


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
    suite = suite_for(cards)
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
        if name == "automation-ui":
            record = data.get("checks", {}).get("automation", {})
            if suite:
                forms = (["batch", "priority", "positions", "page", "relative", "targetClick",
                          "capture", "ocr", "png", "release"] if suite == "targets" else ["pointer", "move", "sequence"])
                if suite == "targets" and record.get("forms") == ["relative", "capture"]:
                    return "旧版回执仅包含相对识别和区域截图，其他表单待复验", "PARTIAL"
                if record.get("suite") != suite or record.get("forms") != forms:
                    return "装配台场景与本组清单不匹配", "FAILED"
            if data.get("checks", {}).get("automation", {}).get("sha256") != digest(folder / "window/automation.lua"):
                return "装配台保存稿哈希不一致", "FAILED"
        if name == "shared-ui":
            choices = data.get("revision_choices", [])
            if ([(p.get("operation"), p.get("actual")) for p in choices] !=
                    [("写入变量", "before.revision"), ("删除变量", "savedState.revision")] or
                    any(p.get("key") != "订单" or p["actual"] not in p.get("candidates", [])
                        or "ownCount.revision" in p["candidates"] for p in choices) or
                    "before.revision" not in choices[1]["candidates"]):
                return "缺少同键读取和写入回执的选择、回填或范围隔离记录", "PARTIAL"
            if data.get("checks", {}).get("shared", {}).get("sha256") != digest(folder / "window/shared.lua"):
                return "共享变量保存稿与目录哈希不一致", "FAILED"
        if name == "sampling-ui":
            run = read("window/sampling-run.json")
            source_hash = digest(folder / "window/sampling.lua")
            if (data.get("checks", {}).get("sampling", {}).get("sha256") != source_hash
                    or run.get("sha256") != source_hash or run.get("verified") is not True):
                return "画面采样的保存稿、运行来源或断言不一致", "FAILED"
            if run.get("state", {}).get("result") != [True, "timeout", 0, True, 200, 100, True, 0]:
                return "采样保存稿的运行结果不符合预期", "FAILED"
            details.append("保存稿在内存帧上验证颜色、变化到期、稳定和进度，输入派发为零")
        if name == "variables-ui":
            probes = data.get("previews", [])
            expected = ["正则表达式无效", "空串", "AB-123"]
            if (len(probes) != 3 or data.get("preview_cleared") is not True
                    or any(probe.get("matched") is not True or text not in (probe.get("actual") or "")
                           for probe, text in zip(probes, expected))):
                missing.append("正则错误、空串、正常结果及修改后清空旧预览")
            saved = data.get("checks", {}).get("variables", {})
            run = read("window/variable-run.json")
            source_hash = digest(folder / "window/variables.lua")
            if saved.get("sha256") != source_hash or run.get("sha256") != source_hash:
                return "变量保存稿与运行来源不一致", "FAILED"
            if (not saved.get("id") or saved.get("revision") != 1 or run.get("verified") is not True
                    or run.get("state", {}).get("result") != [-115, ["甲", "", "乙"], "AB-123", 5, 3]):
                missing.append("五类变量保存稿及运行结果")
        if name in ("assembly-ui", "flow-ui"):
            expected_phases = (["add", "change", "remove", "variables"] if name == "assembly-ui"
                               else ["before-manual", "flow-ui"])
            validations = data.get("syntax_checks", [])
            if [item.get("phase") for item in validations] != expected_phases:
                missing.append("当前草稿语法检查记录")
            elif any(item.get("status") != "PASS" or item.get("message") != "语法检查通过"
                     or item.get("unchanged") is not True for item in validations):
                return "语法检查与当前草稿不符", "FAILED"
            else:
                details.append(f"{len(validations)} 次语法检查与当前草稿一致")
        if name == "flow-ui":
            if data.get("syntax_cleared_after_edit") is not True:
                missing.append("手改后旧语法结果清除")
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
        if name == "assembly" and suite:
            case = "093-101/targets" if suite == "targets" else "102-110/actions"
            if [row["name"] for row in rows] != [case]:
                return "装配契约与本组清单不匹配", "FAILED"
        if name == "assembly" and not suite and set(cards).intersection(str(n) for n in range(111, 118)):
            run = read("assembly/data-tools-run.json")
            if (run.get("verified") is not True or run.get("sha256") != digest(folder / "assembly/data-tools.lua")
                    or len(run.get("actions", [])) != 3 or len(run.get("rejections", [])) != 2):
                return "缺少生成脚本回读、移动或拒绝证据", "PARTIAL"
            if "115" in cards:
                if not (folder / "assembly/shared-run.json").is_file():
                    return "缺少会话对象副本与真实引擎换代记录", "PARTIAL"
                shared = read("assembly/shared-run.json")
                engines = shared.get("engines", [])
                if (shared.get("verified") is not True or len(engines) != 2
                        or shared.get("writer_sha256") != digest(folder / "assembly/shared-writer.lua")
                        or engines[0]["data_root"] != engines[1]["data_root"]
                        or engines[0]["session_id"] == engines[1]["session_id"] or engines[0]["pid"] == engines[1]["pid"]
                        or shared["before_restart"]["script_id"] != shared["after_restart"]["script_id"]
                        or shared["before_restart"]["result"]["value"] != {"nested": [False, 0, None, []]}
                        or shared["after_restart"]["result"]["present"] is not False):
                    return "共享对象、原始脚本或引擎换代记录不一致", "FAILED"
                if not set(cards).intersection(f"{n:03}" for n in range(84, 89)):
                    return f"{len(rows)} 项契约断言通过，同一数据根换代引擎后会话键缺失", None
        if name == "assembly" and set(cards).intersection(f"{n:03}" for n in range(84, 89)):
            run = read("assembly/variable-run.json")
            if run.get("sha256") != digest(folder / "assembly/variables.lua"):
                return "变量契约脚本与运行来源不一致", "FAILED"
            if (run.get("verified") is not True or len(run.get("rejections", [])) != 4
                    or run.get("state", {}).get("iteration") != 5 or run.get("child", {}).get("status") != "completed"):
                return "缺少变量脚本执行断言", "PARTIAL"
            return f"{len(rows)} 项契约断言通过，已核对五轮返回及四项拒绝路径", None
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
        calibration = ""
        if name == "engine" and "096" in cards:
            metrics = read("orb-instances/instances.json")
            if len(metrics["rows"]) != 24 or not metrics["calibration_only"]:
                return "缺少 ORB 多实例标定结果", "PARTIAL"
            calibration = (f"。ORB 多实例标定精确率 {metrics['precision']:.1%}，召回率 {metrics['recall']:.1%}，"
                           f"p95 {metrics['p95_ms']:.1f} ms，门槛待冻结")
            if "holdout" in metrics:
                held = metrics["holdout"]
                if held.get("frames") != 400:
                    return "原 ORB 留出集未测，缺少 " + held.get("missing", "完整记录"), "PARTIAL"
                single = held["single"]
                calibration += (f"。400 帧留出集单例精确率 {single['precision']:.1%}、召回率 {single['recall']:.1%}，"
                                f"多实例精确率 {held['precision']:.1%}、召回率 {held['recall']:.1%}、"
                                f"p95 {held['p95_ms']:.1f} ms")
        text = log_tail(path)
        match = re.search(r"Ran (\d+) tests? in ", text)
        if not match or not int(match[1]):
            raise ValueError("未找到 Python 用例统计")
        summary = text[match.end():]
        ok = re.search(r"^OK(?: \((.+)\))?\s*$", summary, re.M)
        if not ok:
            return diagnostic(text) or "未找到成功终态", "FAILED"
        return f"执行 {match[1]} 项" + (f"，{ok[1]}" if ok[1] else "，断言通过") + calibration, "PARTIAL" if ok[1] else None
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
        if set(cards).intersection(TARGET_CARDS + ACTION_CARDS):
            policy = read("policy/observations.json")
            if suite and policy.get("suite") != suite:
                return "专窗与本组清单不匹配", "FAILED"
            if suite == "targets":
                case = policy.get("targets", {})
                result = case.get("state", {}).get("result") or {}
                if not case.get("events") or result.get("total") != 101 or result.get("last", {}).get("count") != 1:
                    return "缺少同帧分页或相对点击记录", "PARTIAL"
                summary = "同帧双目标、101 个位置分页、优先与相对定位、越界拒绝及点击已核对"
                if "png" in policy:
                    png = policy["png"]
                    if not (png.get("cancelled") and png.get("conflict") and
                            png.get("sha256") == digest(folder / "policy/capture.png")):
                        return "截图输出或文件哈希与记录不符", "FAILED"
                    summary += "。PNG 像素、取消及同名拒绝已核对（选择器替身）"
                return summary, None
            edges = policy.get("edges", {})
            keys = [e[1:] for e in edges.get("events", []) if e[1] in (256, 257, 260, 261)]
            if edges and keys != [[msg, vk] for vk in (65, 9, 13) for msg in (256, 257)]:
                down = [vk for msg, vk in keys if msg in (256, 260)]
                up = [vk for msg, vk in keys if msg in (257, 261)]
                return f"专窗按键顺序异常，预期 A、Tab、Enter 各一对，实收按下 {down}，抬起 {up}", "FAILED"
            visual_case = "drag" if suite == "actions" else "targets"
            missing = [case for case in ("timed-click", "edges", visual_case, "cancel")
                       if not policy.get(case, {}).get("events")]
            if missing:
                return "专窗缺少记录 " + "、".join(missing), "PARTIAL"
            gaps = edges.get("keyboard", {}).get("intervals_ms", [])
            if len(gaps) != 2:
                return "专窗缺少两段按键间隔", "PARTIAL"
            if min(gaps) < 60:
                return f"专窗按键间隔过短 {gaps} ms", "FAILED"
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
            extra = ("outside_start", "covered_start", "lost_focus", "move_paused")
            for key in extra:
                scenario = scenarios.get(key, {})
                if scenario.get("status") != "PASS":
                    pending.append(key)
                elif not window_safety_confirmed(key, scenario):
                    return f"{key} 的输入、窗口或采样记录与 PASS 不符", "FAILED"
            detail.append(f"边界路径完成 {sum(k not in pending for k in extra)}/4")
            held = data.get("held_key_cancel", {})
            if held.get("status") == "PASS":
                if not held_stop_confirmed(held):
                    return "持键停止的边沿、租约或清理记录与 PASS 不符", "FAILED"
                detail.append("中停两键释放，租约回收")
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
        if data.get("status") == "PASS" or main.get("status") == "PASS":
            cleanup = data.get("cleanup", {})
            if (cleanup.get("host_closed") is not True or cleanup.get("worker_exit") != 0
                    or cleanup.get("held") != [] or not cleanup.get("cursor_expected")
                    or cleanup["cursor_expected"] != cleanup.get("cursor_after")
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
