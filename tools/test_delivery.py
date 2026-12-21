"""默认只预览待测项目。由人启动测试，Agent 只读核对结果。"""
import argparse
import ctypes
import importlib.util
from dataclasses import dataclass
import os
from pathlib import Path
import subprocess
import sys
import time
from typing import Any
import uuid

import delivery_receipt as receipt
from delivery_results import ACTION_CARDS, TARGET_CARDS, SUITES, SUITE_NAMES, suite_for, suite_title
import run_acceptance as gate
from acceptance_version import AUTOMATION, FIRST, candidate_ref, ledger_path
from scratch_space import release_kits

ROOT = gate.ROOT
SUITE = Path("tests/acceptance")
REPAIR = SUITE / "remediation"
BIN = Path("dist/desktop/bin/ScreenTrigger.User/debug_win-x64")
DLL = BIN / "screen_trigger_lib.dll"
EXE = BIN / "ScreenTrigger.exe"
CONTRACT = Path("dist/desktop/bin/ScreenTrigger.ContractTests/debug/ScreenTrigger.ContractTests.dll")
PY = [sys.executable, "-B", "-X", "utf8"]
PS = ["powershell.exe", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "RemoteSigned", "-File"]
UI = ("assembly-ui", "properties", "conditions", "navigation", "cancel", "stop", "hotkeys", "picker", "flow-ui", "variables-ui", "sampling-ui", "automation-ui", "shared-ui")
SAMPLING_CARDS = tuple(f"{n:03}" for n in range(89, 93))
AUTOMATION_CARDS = TARGET_CARDS + ACTION_CARDS
VARIABLE_CARDS = tuple(f"{n:03}" for n in range(84, 89))
MODES = ("assembly", "execution", "config", "protocol", "types", "faults", "points", "updates")
DATA_CARDS = tuple(str(n) for n in range(111, 118))
ENGINE_MODULES = {
    **{card: ("data_tools", "catalog_backup", "targets_repository", "execution_runtime", "input_proxy")
       for card in DATA_CARDS},
    **{card: ("execution_runtime","vision_condition_evaluator","input_proxy","recognition_v2","flow_phase2","text_export","vision_providers_color","vision_providers_contour")
       for card in AUTOMATION_CARDS},
    "058": ("recognition_v2", "vision_contract", "ipc_contract"),
    "060": ("vision_jobs", "vision_cache", "vision_worker_cancel", "vision_registry", "vision_providers_degrade"),
    "061": ("vision_condition_evaluator", "vision_condition_serializer"),
    "062": ("execution_runtime", "text_export"),
    "063": ("execution_runtime", "input_proxy"),
    "064": ("debug_service", "monitor_scheduler", "vision_jobs"),

    "050": ("targets_service", "vision_condition_serializer", "vision_jobs"),
    "051": ("execution_runtime", "monitor_scheduler"),
    "053": ("execution_runtime", "monitor_scheduler"),
    "054": ("vision_jobs", "vision_worker_cancel"),
    "055": ("scripts_service",),
    "056": ("targets_service", "vision_condition_serializer"),

    **{f"{n:03}": ("flow_phase2",) for n in range(68, 84) if n not in (68, 71, 76, 79, 80, 82)},
    "068": ("scripts_service", "flow_phase2"),
    "071": ("execution_runtime", "flow_phase2"),
    "076": ("debug_service", "execution_runtime", "flow_phase2"),
    "079": ("vision_condition_evaluator", "text_export", "flow_phase2"),
    "080": ("execution_runtime", "input_proxy", "text_export", "flow_phase2"),
    "082": ("execution_runtime", "text_export", "flow_phase2"),
    **{card: ("execution_runtime", "debug_service") for card in VARIABLE_CARDS},
    **{card: ("sampling", "recognition_v2", "capture_service", "vision_providers_color")
       for card in SAMPLING_CARDS},
    "086": ("execution_runtime", "debug_service", "script_commands"),
}
MIGRATION = ("046", "047", "048")


@dataclass(frozen=True)
class Job:
    title: str
    estimate: str
    timeout: int
    desktop: bool = False
    package: str = ""


JOBS = {
    "storage": Job("源快照和存储锁", "约 1 分钟", 180),
    "engine": Job("脚本、条件、识别、运行和监控", "1–5 分钟", 600),
    "native": Job("Rust 宿主单元与集成测试", "1–10 分钟", 1200),
    **{mode: Job(f"C# 契约 · {mode}", "约 1 分钟", 300) for mode in MODES},
    "migration": Job("双宿主迁移竞争、回滚与只读源", "约 1–10 分钟", 1200),
    "input": Job("专窗实际输入、焦点、停止及热键", "约 1–5 分钟", 900, True),
    "recording": Job("切换隔离桌面，三种范围录制及取消", "约 1–5 分钟", 900, True),
    **{name: (Job(title, "约 5–15 分钟", 1800, True) if name == "flow-ui" else Job(title, "约 1–3 分钟", 480, True)) for name, title in zip(UI, (
        "装配台策略、识别变量和比较保存重开", "脚本属性逐字段保存与取消", "目标多叶、锚点和缩放",
        "日志跳转、OCR 和颜色回填", "目标及单项工具取消与换图", "识别期间多根停止",
        "字母及功能键模拟重复", "取消录制程序选择器", "二阶段流程块、循环、快捷键与断言 UI",
        "变量处理五类表单、遍历、取消、保存重开与执行",
        "颜色变化、画面变化、稳定与进度表单，保存重开和执行",
        "相对识别、截图、指针、移动和按键序列保存重开",
        "共享变量的作用域、修订选择、保存重开与取消"), strict=True)},
    "stage2-diagnostic": Job("专窗快捷键占用、消息队列与单击复验", "约 1–3 分钟", 300, True),
    "stage2-window": Job("WinUI 保存重开、专窗六路径与四项边界验证", "约 2–6 分钟", 480, True),
    "user-shell": Job("用户端导航、设置、取点、框选、导入与执行", "约 3–10 分钟", 1200, True),
    "portable-shell": Job("便携包校验、用户窗口、设置撤销、执行与重启", "约 3–10 分钟", 1200, True, AUTOMATION),
    "quick-rates": Job("2 秒监控冒烟（非正式采样）", "约 1 分钟", 120),
    "rates": Job("监控频率 600/20/15/10 秒", "至少 10 分 45 秒", 1500),
    "startup": Job("便携包冷、热各三组，每组 20 轮", "可能超过 10 分钟，预留 2 小时", 7800, True, AUTOMATION),
    "models": Job("便携包模型组合、损坏及恢复", "可能超过 10 分钟，预留 90 分钟", 5400, False, AUTOMATION),
    "load": Job("安装态四档资源采样", "至少 11 分钟", 1500, False, FIRST),
    "soak": Job("安装态四档采样及两小时引擎长稳", "至少 131 分钟", 9000, False, FIRST),
    "desktop-soak": Job("便携用户端桌面长稳", "至少 120 分钟", 8400, True, AUTOMATION),
    "ocr": Job("安装态四语及补充 OCR 样本", "可能超过 10 分钟，预留 1 小时", 4200, False, FIRST),
    "reuse": Job("真实 HWND 复用及失效拒绝", "约 10 分钟", 900, True, FIRST),
}
GROUPS = {
    **{card: ["engine", "assembly"] for card in DATA_CARDS},
    "quick": ["storage", "engine", "quick-rates"], "contracts": list(MODES),
    "046": ["storage", "native", "migration"],
    "047": ["storage", "native", "migration"],
    "048": ["storage", "native", "migration"],
    "049": ["assembly", "assembly-ui"],
    "050": ["engine", "navigation"],
    "051": ["engine", "execution", "protocol", "stop", "input"],
    "052": ["hotkeys", "input"],
    "053": ["engine", "execution", "faults"],
    "054": ["engine", "cancel"],
    "055": ["engine", "properties"],
    "056": ["engine", "conditions"],
    "057": ["picker", "recording"],
    "058": ["engine", "native", "execution", "protocol"],
    "060": ["engine"], "061": ["engine", "conditions", "navigation"],
    "062": ["engine", "assembly"], "063": ["engine", "stop", "input"],
    "064": ["engine", "execution", "cancel", "navigation", "user-shell"],
    "065": ["assembly", "assembly-ui"], "066": ["assembly", "assembly-ui"], "067": ["assembly", "assembly-ui"],
    **{card: ["engine", "assembly", "variables-ui"] for card in VARIABLE_CARDS},
    "086": ["engine", "assembly", "variables-ui", "native"],
    "variables-retest": ["engine", "variables-ui"],
    "actions-retest": ["native", "assembly", "input"],  # historical receipt lookup
    **{"migration-" + card: ["migration"] for card in MIGRATION},
    **{card: ["engine", "native", "assembly", "execution", "sampling-ui"] for card in SAMPLING_CARDS},
    **{card: ["engine", "native", "assembly", "execution", "automation-ui", "input"] for card in AUTOMATION_CARDS},
    "stage2-core": ["engine", "assembly"],
    "stage2": ["engine", "assembly", "flow-ui", "stage2-window"],
    **{f"{n:03}": ["engine", "assembly", "flow-ui"] for n in (68, 70, 72, 73, 74, 75, 81)},
    **{f"{n:03}": ["engine", "assembly", "flow-ui", "stage2-window"] for n in (69, 71, 76, 77, 78, 79, 80, 82, 83)},
}
LIMITS = {
    "automation-ui": "隔离目录检查表单、源码和焦点。实际接收由专窗另测。",
    "sampling-ui": "隔离 WinUI 保存稿在真实 Lua VM 配合内存帧运行。未测真实动态窗口、物理输入和长稳。",
    "variables-ui": "隔离 WinUI 表单与保存稿，使用固定文字和输入替身，不测试真实 OCR 或物理输入。",
    "shared-ui": "WinUI 隔离目录核对三种范围和冲突提示，进程换代由装配契约单独验证。",
    "migration": "调试宿主与可控故障，未验证正式包迁移或系统级源写入审计。",
    "execution": "在共享执行控制器注入迟到响应和停止失败，未对四个真实入口逐一注入。",
    "hotkeys": "模拟按键不能替代真人物理长按，主窗失活路径另需核对。",
    "stop": "多根界面状态与专窗输入分别验证，未联测每根的关闸时间。",
    "cancel": "实际先后顺序取决于机器速度，未观测到的竞争路径、逐个作业 ID 和零派发仍待验证。",
    "navigation": "需结合截图人工复核焦点与布局，输入派发总数另需核对。",
    "flow-ui": "隔离数据与 WinUI 3 自动化夹具，需保持桌面解锁并让出前台；逐卡覆盖以回执为准。",
    "stage2-diagnostic": "检查 Ctrl+Shift+S，注册成功立即释放。占用时不发原键。可用时仅运行一次手写链，核对点击和六条键消息。",
    "stage2-window": "隔离 WinUI 与 Win32 专窗。含起点越界、遮挡、失焦、暂停移窗。原键占用时不派发组合键，主链与持键停止仍阻塞。",
    "user-shell": "使用隔离数据和专用窗口。需复核截图，未覆盖便携包、强制备用捕获路径和动态帧时延。",
    "portable-shell": "全新解压，需让出前台和键鼠。会点击检查更新并记录反馈。未覆盖性能、模型故障和长稳。",
    "picker": "只检查取消选择后的界面状态，完整录制请求仍需对照 IPC 记录。",
    "recording": "需保持 Windows 解锁，期间会切换桌面。",
}


def select(items):
    if not isinstance(items, list) or not items or not all(isinstance(s, str) for s in items):
        raise ValueError("待测项目应为非空字符串数组")
    names = {name for item in items for name in GROUPS.get(item, [item])}
    if unknown := names - JOBS.keys():
        raise ValueError("未知项目 " + ", ".join(sorted(unknown)))
    if "soak" in names:
        names.discard("load")
    if "rates" in names:
        names.discard("quick-rates")
    return [k for k in JOBS if k in names]


def active_desktop():
    user = ctypes.WinDLL("user32")
    user.OpenInputDesktop.restype = ctypes.c_void_p
    handle = user.OpenInputDesktop(0, False, 1)
    if not handle:
        return False
    try:
        name = ctypes.create_unicode_buffer(256)
        size = ctypes.c_ulong()
        return bool(user.GetUserObjectInformationW(ctypes.c_void_p(handle), 2, name, ctypes.sizeof(name),
                                                   ctypes.byref(size)) and name.value.lower() == "default")
    finally:
        user.CloseDesktop(ctypes.c_void_p(handle))


def primary_display():
    class MonitorInfo(ctypes.Structure):
        _fields_ = [("size", ctypes.c_uint32), ("rects", ctypes.c_long * 8),
                    ("flags", ctypes.c_uint32), ("device", ctypes.c_wchar * 32)]
    user = ctypes.WinDLL("user32")
    user.MonitorFromWindow.restype = ctypes.c_void_p
    monitor = user.MonitorFromWindow(None, 1)
    info = MonitorInfo()
    info.size = ctypes.sizeof(info)
    if not user.GetMonitorInfoW(ctypes.c_void_p(monitor), ctypes.byref(info)):
        raise OSError("无法读取主显示器")
    return info.device


def candidate(version):
    ref = gate.load(ledger_path(ROOT, version)).get("release_artifact")
    if not ref or (version == AUTOMATION and not candidate_ref(ROOT, version, ref)) or not gate.verify_file(ROOT, ref):
        raise ValueError("账本候选缺失、版本错误或哈希不符")
    return ref


def independent_window_input(base, job):
    """Only a proven pre-host conflict permits the independent input scenarios."""
    if job["status"] != "BLOCKED" or job.get("exit_code") != 2:
        return None
    key = "stage2-diagnostic/stage2-window/stage2_window_report.json"
    path = base / key
    if not path.is_file() or job["evidence"].get(key) != gate.digest(path):
        return None
    report = gate.load(path)
    if not isinstance(report, dict):
        return None
    probe = report.get("shortcut_before_host")
    scenarios = report.get("scenarios")
    if (set(report) != {"status", "diagnostic", "cleanup", "environment", "scenarios", "shortcut_before_host"}
            or report["diagnostic"] is not True or report["status"] != "BLOCKED"
            or report["cleanup"] != {"not_started": True}
            or not isinstance(probe, dict) or probe.get("status") != "occupied" or probe.get("winerror") != 1409
            or not isinstance(scenarios, dict) or set(scenarios) != {"main_chain"}):
        return None
    main = scenarios["main_chain"]
    if (not isinstance(main, dict) or set(main) != {"status", "step", "reason"}
            or main["status"] != "BLOCKED" or main["step"] != "before host"):
        return None
    return job["evidence"][key]


def kit_folder(name, work):
    if name in ("startup", "models"):
        return ROOT / "dist/automation-work" / ("startup040-" + work.parent.name + "-" + name)
    return work / "app"


def commands(name, out, work, archive=None, installed=None, display=None, items=(), blocked_diagnostic=None):
    suite = suite_for(items)
    if name == "engine" and suite:
        runtime = "execution_runtime.ExecutionRuntime."
        if suite == "targets":
            cases = ["vision_condition_evaluator", "recognition_v2", "text_export", "vision_providers_color",
                     "vision_providers_contour", runtime + "test_same_frame_priority_relative_and_page",
                     runtime + "test_target_order_errors_and_limits", runtime + "test_positions_capacity_and_invalidation",
                     runtime + "test_target_expiry_negative_origin_and_stale_click",
                     runtime + "test_image_child_ownership_and_cleanup", "debug_service.DebugTests",
                     runtime + "test_png_output", runtime + "test_waits_same_frame_timeout_nil_and_disappear",
                     runtime + "test_target_fresh_retry_and_partial_error_cannot_be_swallowed",
                     runtime + "test_structured_wait_terminal_frame_and_receipt"]
        else:
            cases = ["input_proxy", runtime + "test_drag_targets", runtime + "test_input_properties",
                     runtime + "test_image_ownership_coordinates_pointer_and_cleanup",
                     runtime + "test_modes_calls_copy_logs_and_one_lease"]
        yield [*PY, "-m", "unittest", "-v", *["backend.tests.test_" + case for case in cases]]
        if "096" in items:
            yield [*PY, SUITE / "orb_instances.py", out / "orb-instances"]
        return
    if name == "engine" and "115" in items and set(items) <= {"115", "shared-ui"}:
        runtime = "backend.tests.test_execution_runtime.ExecutionRuntime."
        variables = "backend.tests.test_data_tools.VariableTests."
        yield [*PY, "-m", "unittest", "-v",
               variables + "test_session_vectors", variables + "test_session_limits_and_interrupted_commit",
               variables + "test_resources_and_session_ownership", runtime + "test_data_tools_in_isolated_vms",
               runtime + "test_shared_variables_child_vm_and_execution_boundary",
               runtime + "test_variable_counters_by_root_iteration_and_child",
               runtime + "test_image_child_ownership_and_cleanup"]
        return
    if name == "engine" and set(items) == {"variables-retest"}:
        runtime = "backend.tests.test_execution_runtime.ExecutionRuntime."
        yield [*PY, "-m", "unittest", "-v",
               runtime + "test_variable_counters_by_root_iteration_and_child",
               runtime + "test_variable_regex_groups_limits_and_recovery",
               runtime + "test_variable_regex_stop_reaps_worker_and_clears_counters",
               "backend.tests.test_script_commands.ValidateScriptCommandTest.test_preview_regex_contract"]
        return
    if name in ("storage", "engine"):
        modules = ["root_inspect", "storage_fsops_lock"]
        if name == "engine":
            selected = set(items) & ENGINE_MODULES.keys()
            if "stage2" in items or "stage2-core" in items:
                selected.update(f"{n:03}" for n in range(68, 84))
            all_cases = not selected or "engine" in items or "quick" in items
            modules = list(dict.fromkeys(m for card, cases in ENGINE_MODULES.items()
                                         if all_cases or card in selected for m in cases))
        yield [*PY, "-m", "unittest", "-v", *["backend.tests.test_" + m for m in modules]]
        if "096" in items:
            yield [*PY, SUITE / "orb_instances.py", out / "orb-instances"]
    elif name == "native":
        command = ["cargo", "test", "--offline", "--locked", "--manifest-path", "native/host/Cargo.toml",
                   "--target-dir", "dist/native-host"]
        if suite:
            filters = ["text_output::tests::", "recognition_v2_vectors"] if suite == "targets" else ["input::tests::"]
            command.extend(["--lib", "--", *filters])
        if items and set(items).issubset(SAMPLING_CARDS):
            command.extend(["--lib", "recognition_v2_vectors"])
        if "086" in items and set(items).issubset(VARIABLE_CARDS):
            command.extend(["--lib", "routing_table_covers_full_command_catalog"])
        yield command
    elif name in MODES:
        mode = f"assembly-{suite}" if name == "assembly" and suite else name
        yield ["dotnet", CONTRACT, mode, out / name]
        if name == "assembly" and set(items).intersection(DATA_CARDS) and not suite:
            yield [*PY, REPAIR / "verify_data_tools.py", out / name]
            if "115" in items:
                yield [*PY, REPAIR / "verify_shared_variables.py", CONTRACT.with_name(DLL.name), out / name, work]
        if name == "assembly" and set(items).intersection(VARIABLE_CARDS):
            yield [*PY, REPAIR / "verify_variables.py", out / name]
    elif name in ("quick-rates", "rates"):
        yield [*PY, "tools/probes/windows/p2/monitor_rates.py", out / "rates",
               *(["--short"] if name == "quick-rates" else [])]
    elif name in ("portable-shell", "desktop-soak"):
        app = kit_folder(name, work)
        yield [*PY, SUITE / "portable_media.py", "extract", archive, app, "--report", out / "media.json"]
        if name == "desktop-soak":
            yield [*PS, SUITE / "desktop_soak.ps1", "-Executable", app / "ScreenTrigger.exe",
                   "-OutputDirectory", out / "desktop", "-Seconds", "7200"]
            return
        yield [*PS, SUITE / "user_shell.ps1", "-Exe", app / "ScreenTrigger.exe", "-Output", out / "window",
               "-PortableReview"]
    elif name == "user-shell":
        yield [*PS, SUITE / "user_shell.ps1", "-Exe", EXE, "-Output", out / "window",
               "-DataDirectory", work / "data", "-SkipUpdateCheck"]
    elif name in UI:
        yield [*PY, REPAIR / "seed_ui_remediation.py", work / "seed", name]
        yield [*PS, REPAIR / "ui_remediation_verify.ps1", "-Exe", EXE, "-Output", out / "window",
               "-Seed", work / "seed", "-Case", name,
               *(["-Suite", suite] if name == "automation-ui" and suite else [])]
        if name == "sampling-ui":
            yield [*PY, REPAIR / "verify_sampling.py", out / "window"]
        if name == "variables-ui":
            yield [*PY, REPAIR / "verify_variables.py", out / "window", "--ui"]
        if name == "flow-ui":
            yield [*PY, REPAIR / "verify_flow_execution.py", work / "seed", out / "window", CONTRACT]
    elif name == "migration":
        cards = [c for c in MIGRATION if (c in items or "migration-" + c in items) and "migration" not in items]
        yield [*PY, REPAIR / "probe_046_047_048.py", work / "migration", out / "migration.json", *cards]
    elif name == "input":
        if suite != "targets":
            yield [*PY, "tools/probes/windows/verify_p1_runtime.py", DLL, out / "input"]
        if suite:
            yield [*PY, SUITE / "policy_window.py", DLL, out / "policy", "--suite", suite]
    elif name in ("stage2-window", "stage2-diagnostic"):
        if name == "stage2-window":
            yield [*PY, REPAIR / "seed_ui_remediation.py", work / "seed", "stage2-sources"]
            yield [*PS, REPAIR / "ui_remediation_verify.ps1", "-Exe", EXE, "-Output", out / "window",
                   "-Seed", work / "seed", "-Case", "stage2-sources", "-Contract", CONTRACT]
        yield [*PY, SUITE / "stage2_flow_window.py", DLL, out / "stage2-window",
               *(["--diagnostic"] if name == "stage2-diagnostic" else ["--seed", work / "seed"]),
               *(["--blocked-diagnostic-sha256", blocked_diagnostic] if blocked_diagnostic else [])]
    elif name == "recording":
        fixture = work / "fixture.exe"
        yield [*PS, REPAIR / "build_fixture.ps1", "-Output", fixture]
        yield [*PY, SUITE / "recording_isolated.py", DLL, fixture, out / "recording"]
    elif name in ("startup", "models"):
        app = kit_folder(name, work)
        yield [*PY, SUITE / "portable_media.py", "extract", archive, app]
        if name == "models":
            yield [*PY, SUITE / "portable_media.py", "attach", app]
            yield [app / "portable-abi-test.exe", "-I", "-B", "-X", "utf8", SUITE / "portable_profiles.py",
                   ROOT, archive, out / "profiles"]
        else:
            snap = work / "snapshots"
            yield [app / "resources/python/python.exe", "-I", "-B", "-X", "utf8",
                   SUITE / "startup_snapshots.py", snap, display]
            for mode in ("cold", "warm"):
                yield [*PY, SUITE / "startup_measure.py", archive, app, snap, out / mode, "--mode", mode]
    elif JOBS[name].package == FIRST:
        if installed is None:
            raise Blocked("未取得本批安装版本")
        if name == "reuse":
            fixture = work / "window-host"
            yield [*PY, SUITE / "installed_host.py", installed, fixture]
            yield [fixture / "window-fixture.exe", "-I", "-B", "-X", "utf8",
                   SUITE / "window_handle_reuse.py", out / "reuse"]
        else:
            if name == "ocr":
                yield [installed / "resources/python/python.exe", "-I", "-B", "-X", "utf8",
                       SUITE / "ocr_quality.py", out / "standard"]
            script, args = {"load": ("monitor_load", ["--rates-only"]), "soak": ("monitor_load", []),
                            "ocr": ("ocr_quality", ["--supplemental"])}[name]
            yield [installed / "resources/python/python.exe", "-I", "-B", "-X", "utf8",
                   SUITE / (script + ".py"), out / name, *args]
    else:
        raise ValueError(name)


class Blocked(Exception):
    pass


class Batch:
    report: dict[str, Any]

    def __init__(self, items):
        self.items = items
        key = time.strftime("%Y%m%d-%H%M%S-") + uuid.uuid4().hex[:6]
        self.work = ROOT / "dist/t" / key
        self.out = ROOT / "reports/test-delivery" / key
        self.out.mkdir(parents=True)
        self.work.mkdir(parents=True)
        self.ready = {}
        self.failed = {}
        self.copies: dict[str, list[Path]] = {FIRST: [], AUTOMATION: []}
        self.log = self.out / "run.log"

    def note(self, message):
        print(message, flush=True)
        with self.log.open("a", encoding="utf8") as f:
            print(message, file=f)

    def invoke(self, command, folder, timeout, env):
        args = list(map(str, command))
        with (folder / "commands.log").open("ab", buffering=0) as f:
            f.write(("\n> " + subprocess.list2cmdline(args) + "\n").encode())
            process = subprocess.Popen(args, cwd=ROOT, env=env, stdout=f, stderr=subprocess.STDOUT,
                                       stdin=subprocess.DEVNULL)
            try:
                code = process.wait(timeout)
            except (subprocess.TimeoutExpired, KeyboardInterrupt):
                if process.poll() is None:
                    subprocess.run(["taskkill.exe", "/PID", str(process.pid), "/T", "/F"],
                                   stdout=f, stderr=subprocess.STDOUT)
                    process.wait(10)
                raise
            f.write(f"\nexit={code}\n".encode())
        if code:
            raise subprocess.CalledProcessError(code, args)

    def prepare(self, key, env):
        if key in self.failed:
            raise Blocked(self.failed[key])
        if key in self.ready:
            return self.ready[key]
        try:
            if key in ("User", "ContractTests"):
                self.note(f"  构建 ScreenTrigger.{key}")
                self.invoke(["dotnet", "build", f"desktop/ScreenTrigger.{key}", "--no-restore"],
                            self.out, 900, env)
                for file in ([EXE, DLL, BIN / "recording-desktop-return.exe"] if key == "User" else [CONTRACT]):
                    (ROOT / file).resolve(strict=True)
                result = None
            else:
                ref = candidate(key)
                self.report["artifacts"][key] = ref
                self.note(f"  介质 {ref['path']} SHA256 {ref['sha256']}")
                archive = ROOT / ref["path"]
                installed = None
                if key == FIRST:
                    media, program = self.work / "media", self.work / "app"
                    self.invoke([*PY, "-m", "zipfile", "-e", archive, media], self.out, 900, env)
                    self.invoke([*PS, media / "Install.ps1", "-InstallRoot", program,
                                 "-DataRoot", self.work / "data", "-ShortcutDir", self.work / "links"],
                                self.out, 1200, env)
                    receipt = gate.load(program / "installation.json")
                    installed = program / "versions" / receipt["versions"][-1]
                    if (installed / "package.json").read_bytes() != (media / "package.json").read_bytes():
                        raise ValueError("安装版本和候选不一致")
                    self.copies[FIRST].extend([media / "app", installed])
                result = archive, installed
        except (OSError, ValueError, KeyError, subprocess.SubprocessError) as err:
            self.failed[key] = f"{key} 准备失败，详见批次 commands.log。{err}"
            raise Blocked(self.failed[key]) from err
        self.ready[key] = result
        return result

    def execute(self, name, *, blocked_diagnostic=None):
        job = JOBS[name]
        out, work = self.out / name, self.work / name
        out.mkdir()
        work.mkdir()
        env = os.environ.copy()
        env.pop("PYTHONOPTIMIZE", None)
        env.update(PYTHONDONTWRITEBYTECODE="1", PYTHONUTF8="1", PYTHONUNBUFFERED="1",
                   SIDECAR_PYTHON=sys.executable, PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK="True")
        modules = set()
        if name in UI or name == "stage2-window":
            modules.add("PIL")
        if name in ("stage2-window", "stage2-diagnostic", "flow-ui"):
            modules.update(("cv2", "numpy", "lupa"))
        if name in ("startup", "input", "rates", "quick-rates") or name == "assembly" and "115" in self.items:
            modules.add("psutil")
        if name in ("rates", "quick-rates"):
            modules.update(("cv2", "numpy", "lupa"))
        if missing := sorted(m for m in modules if importlib.util.find_spec(m) is None):
            raise Blocked("工作区 Python 缺少 " + ", ".join(missing))
        if not job.package:
            models = Path(env.get("ST_OCR_MODELS_DIR") or ROOT / ".venv/probe-toolchain/models").resolve()
            if name in ("navigation", "cancel", "stage2-window", "stage2-diagnostic") and not all((models / item).is_dir() for item in
                    ("PP-OCRv6_medium_rec", "PP-OCRv6_medium_det")):
                raise Blocked(f"缺少本地 OCR 模型 {models}")
            env.update(ST_OCR_MODELS_DIR=str(models), SIDECAR_DATA_DIR=str(work / "data"),
                       SCREENTRIGGER_DATA_DIR=str(work / "data"))
        else:
            for var in ("ST_OCR_MODELS_DIR", "SIDECAR_DATA_DIR", "SCREENTRIGGER_DATA_DIR", "SIDECAR_PYTHON"):
                env.pop(var, None)
        if name in MODES or name in ("stage2-window", "flow-ui"):
            self.prepare("ContractTests", env)
        if name in UI or name in ("user-shell", "migration", "recording", "input", "stage2-window", "stage2-diagnostic"):
            self.prepare("User", env)
        prepared = self.prepare(job.package, env) if job.package else None
        archive, installed = prepared if prepared is not None else (None, None)
        display = primary_display() if name == "startup" else None
        deadline = time.monotonic() + job.timeout
        steps = commands(name, out, work, archive, installed, display, self.items, blocked_diagnostic)
        for index, command in enumerate(steps):
            if job.desktop and not active_desktop():
                raise Blocked("需要 Windows 解锁且位于默认桌面")
            try:
                self.invoke(command, out, max(1, deadline - time.monotonic()), env)
                if index == 0 and name in ("startup", "models", "portable-shell", "desktop-soak"):
                    self.copies[AUTOMATION].append(kit_folder(name, work))
                if index == 0 and name == "reuse":
                    self.copies[FIRST].append(work / "window-host")
                if name in ("portable-shell", "desktop-soak") and index == 0:
                    media = gate.load(out / "media.json")
                    if media["zip_sha256"] != self.report["artifacts"][AUTOMATION]["sha256"]:
                        raise Blocked("解压介质与账本哈希不符，未启动应用")
                    if media["source"] != self.report["baseline"]:
                        raise Blocked("便携包源码与当前基线不符，未启动应用")
            except subprocess.CalledProcessError as e:
                if index == 0 and (name in UI or name in ("recording", "stage2-window")):
                    raise Blocked(f"夹具准备失败，退出码 {e.returncode}") from e
                if name == "recording" and e.returncode == 2:
                    raise Blocked("录制环境受阻，分项见 recording/run.json") from e
                raise

    def run(self, names, open_report=False):
        started = time.monotonic()
        self.report = receipt.plan(ROOT, self.out.name, self.items, names, JOBS, GROUPS, LIMITS)
        self.note("待测项目 " + "、".join(self.items))
        self.note(f"本次目录 {self.out}，隔离工作区 {self.work}")
        interrupted = unsafe_timeout = False
        for index, row in enumerate(self.report["jobs"], 1):
            name = row["name"]
            self.note(f"[{index}/{len(names)}] {name}  {row['title']}")
            start = time.monotonic()
            row["started"] = receipt.now()
            code = None
            try:
                diagnostic = next((j for j in self.report["jobs"] if j["name"] == "stage2-diagnostic"), None)
                if name == "stage2-window" and diagnostic and diagnostic["status"] != "DONE":
                    conflict = independent_window_input(self.out, diagnostic)
                    if not conflict:
                        raise Blocked("无法确认原键诊断在宿主前因占用停止，未启动第二项，避免重复输入")
                    self.note("  宿主前已确认 1409，跳过原键主链及持键停止，仅执行独立路径")
                    self.execute(name, blocked_diagnostic=conflict)
                else:
                    self.execute(name)
                status, reason, code = "DONE", "脚本完成，待复核", 0
            except (Blocked, OSError, ValueError, KeyError) as err:
                status, reason = "BLOCKED", str(err)
            except subprocess.CalledProcessError as err:
                code = err.returncode
                status = "PARTIAL" if name in UI and code == 3 else "FAILED"
                reason = f"退出码 {code}"
            except subprocess.TimeoutExpired as err:
                status, reason = "FAILED", f"超过本次命令的 {err.timeout:.1f} 秒等待时间，已中止"
                if name in ("stage2-window", "stage2-diagnostic", "flow-ui"):
                    unsafe_timeout = True
                    reason += "。超时强制结束后无法确认输入与前台清理，后续项目不再执行"
            except subprocess.SubprocessError as err:
                status, reason = "FAILED", str(err)
            except KeyboardInterrupt:
                status, reason, interrupted = "STOPPED", "手动中止，后续项目未执行", True
            receipt.finish_job(self.report, row, self.out, status, reason, time.monotonic() - start,
                               code, UI, MODES)
            self.note(f"  {receipt.LABELS[row['status']]}  {row['seconds']:.1f} 秒  {row['actual']}")
            if row["limit"]:
                self.note("  " + row["limit"])
            if interrupted or unsafe_timeout:
                break
        self.note(receipt.counts(self.report))
        # The log is evidence. Do not append to it after the hashes have been collected.
        result = receipt.write(self.report, ROOT, self.out, time.monotonic() - started)
        # No cleanup during measurements, after an interrupted command, or before sealing evidence.
        if not interrupted and not unsafe_timeout and not self.report["issues"]:
            for version, copies in self.copies.items():
                if copies and all(row["status"] == "DONE" for row in self.report["jobs"]
                                  if row["package"] == version):
                    ref = self.report["artifacts"][version]
                    release_kits(ROOT, ROOT / ref["path"], ref["sha256"], copies, installed=version == FIRST)
        print(f"请打开并核对这份报告，只需将它发给 Agent。\n{result}", flush=True)
        if open_report:
            try:
                os.startfile(str(result))
            except OSError:
                print("未能自动打开报告，可直接使用上面的文件。")
                return 2
        if interrupted:
            return 130
        return int(bool(self.report["issues"]) or any(row["status"] != "DONE" for row in self.report["jobs"]))


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    action = parser.add_mutually_exclusive_group()
    action.add_argument("--run", action="store_true", help="由人启动已列出的项目")
    action.add_argument("--review", type=Path, help="只读核对 HTML 文件或本机批次号")
    parser.add_argument("--open-report", action="store_true", help="人启动测试后自动打开本次结果")
    parser.add_argument("items", nargs="*", help="卡号、分组或具体脚本名，默认读取本次清单")
    args = parser.parse_args()
    if args.open_report and not args.run:
        parser.error("--open-report 仅用于人启动的测试")
    if args.review is not None:
        if args.items:
            parser.error("核对报告时不接受其他测试项目")
        try:
            return receipt.review(args.review, ROOT, select, GROUPS)
        except (OSError, ValueError, KeyError, TypeError, IndexError, AttributeError) as err:
            parser.error(f"无法解析回执。{err}")
    try:
        items = args.items or gate.load(ROOT / "tools/current-tests.json")
        if len(items) == 1 and items[0] in SUITES:
            items = list(SUITES[items[0]])
        names = select(items)
        suite = suite_for(items)
        if "actions-retest" in items or ("automation-ui" in names and
                                          (not suite or not set(items).issubset(SUITES[suite]))):
            raise ValueError("请分别选择 targets（093–101）或 actions（102–110），其他回归单独启动")
    except (OSError, ValueError) as e:
        parser.error(str(e))
    print("本次待测项目  " + SUITE_NAMES.get(suite_for(items) or "", "") + "  " + "、".join(items), flush=True)
    for name in names:
        job = JOBS[name]
        if name == "engine" and set(items) == {"variables-retest"}:
            print("  engine         计数并发、正则预览、超时与停止恢复  约 1 分钟")
            continue
        if name == "native" and set(items).issubset(SAMPLING_CARDS):
            print("  native         Rust 结构化识别结果共享向量  约 1 分钟")
            continue
        if name == "native" and "086" in items and set(items).issubset(VARIABLE_CARDS):
            print("  native         Rust 正则预览命令路由  约 1 分钟")
            continue
        print(f"  {name:<14} {suite_title(items, name, job.title)}  {job.estimate}" + ("  [占用桌面]" if job.desktop else ""))
    desktop = sum(JOBS[k].desktop for k in names)
    print(f"合计 {len(names)} 项，其中 {desktop} 项占用桌面。构建与介质准备时间另计。")
    if not args.run and "engine" in names:
        print("引擎模块", *next(commands("engine", ROOT, ROOT, items=items))[len(PY)+3:])
    if len(names) >= 5 or "flow-ui" in names or {"native", "variables-ui"} <= set(names) or {"stage2-window", "stage2-diagnostic"} <= set(names):
        print("合计可能超过 10 分钟。")
    if desktop:
        print("请保持 Windows 解锁并让出前台和键鼠。" +
              ("录制会切换桌面。" if "recording" in names else ""), flush=True)
    if not args.run:
        print("仅预览，未启动测试。")
        return 0
    if os.name != "nt" or not __debug__:
        parser.error("请使用 Windows 工作区的 Python，保持断言开启")
    os.chdir(ROOT)
    return Batch(items).run(names, open_report=args.open_report)


if __name__ == "__main__":
    raise SystemExit(main())
