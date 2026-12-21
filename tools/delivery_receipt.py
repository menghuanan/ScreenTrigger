"""A single offline report for the human and a read-only receipt for the agent."""
from collections import Counter
from datetime import datetime
from html import escape
import json
from pathlib import Path
import platform
import re
from urllib.parse import quote

import run_acceptance as gate
from delivery_results import EXPECTED, SUITE_NAMES, diagnostic, links, log_tail, observations, suite_for, suite_title

LABELS = {
    "FAILED": "失败", "BLOCKED": "阻塞", "PARTIAL": "部分覆盖", "STOPPED": "已中止",
    "NOT_RUN": "未执行", "MISSING": "缺少记录", "DONE": "脚本完成",
}
MARK = '<script id="receipt" type="application/json">'
BATCH = re.compile(r"\d{8}-\d{6}-[0-9a-f]{6}")


def now():
    return datetime.now().astimezone().isoformat(timespec="milliseconds")


def fingerprint(root):
    try:
        return gate.baseline(root)["sha256"]
    except (OSError, ValueError):
        return None


def plan(root, batch, items, names, jobs, groups, limits):
    rows = []
    for name in names:
        cards, tests = links(items, name, groups)
        job = jobs[name]
        title = suite_title(items, name, job.title)
        expected = EXPECTED.get(name, f"{name} 契约用例全部通过")
        if name == "migration" and "migration-046" in items:
            expected = "迁移竞争被拒绝，解锁后新库可读，同时启动的第二引擎被会话锁阻止"
        if suite_for(items) and name in ("automation-ui", "input"):
            expected = title + "，所有本组断言通过"
        rows.append(dict(name=name, title=title, cards=cards, tests=tests, package=job.package,
                         expected=expected,
                         limit=limits.get(name, ""), status="NOT_RUN", actual="批次提前结束，未启动",
                         seconds=0, started=None, finished=None, exit_code=None, evidence={}))
    return dict(format=1, batch=batch, items=items, suite=SUITE_NAMES.get(suite_for(items), ""), started=now(), finished=None,
                environment=f"{platform.platform()} · Python {platform.python_version()}",
                baseline=fingerprint(root), end_baseline=None, artifacts={}, jobs=rows,
                common={}, issues=[])


def collect(directory, base, problems):
    # Index driver outputs only. Do not copy model caches, test data roots or installed media.
    refs = {}
    if not directory.exists():
        return refs
    for folder, dirs, files in directory.walk():
        dirs[:] = [d for d in dirs if d not in {"data", "cache", "metadata", "drivers", "retained_data"}
                   and not (folder / d).is_junction()]
        if directory == base:
            dirs.clear()
        for filename in sorted(files):
            path = folder / filename
            if path.suffix.lower() not in {".json", ".jsonl", ".log", ".png", ".txt", ".lua"}:
                continue
            key = path.relative_to(base).as_posix()
            try:
                if path.resolve().is_relative_to(base.resolve()):
                    refs[key] = gate.digest(path)
            except OSError:
                problems.append("无法读取记录 " + key)
    return refs


def finish_job(report, row, base, status, reason, seconds, code, ui, modes):
    folder = base / row["name"]
    row.update(status=status, actual=reason, seconds=round(seconds, 3), finished=now(), exit_code=code)
    row["evidence"] = collect(folder, base, report["issues"])
    if status == "STOPPED":
        return
    try:
        if status != "BLOCKED" or (row["name"] == "recording" and (folder / "recording/run.json").is_file()):
            observed, state = observations(folder, row["name"], row["cards"], ui, modes)
            if status == "DONE":
                row.update(status=state or "DONE", actual=observed)
            elif state:
                row["actual"] += "。 " + observed
                if state in ("FAILED", "BLOCKED"):
                    row["status"] = state
        if status == "DONE" and not (folder / "commands.log").is_file():
            row.update(status="MISSING", actual="缺少该项目的命令记录")
    except (OSError, ValueError, KeyError, TypeError, IndexError, AttributeError) as err:
        if status == "DONE":
            row.update(status="MISSING", actual=f"退出码为 0，原始结果缺失或无法解析。{err}")
    if row["status"] in ("FAILED", "BLOCKED"):
        try:
            hint = diagnostic(log_tail(folder / "commands.log"))
            if hint and hint not in row["actual"]:
                row["actual"] += "。 " + hint
        except OSError:
            pass


def counts(report):
    tally = Counter(r["status"] for r in report["jobs"])
    return "　".join(f"{label} {tally[state]}" for state, label in LABELS.items() if tally[state])


def html(report):
    def e(value):
        return escape(str(value))

    def item(row):
        tags = " · ".join(filter(None, ["、".join(row["cards"]), row["name"]]))
        links = []
        for path in row["evidence"]:
            if path.endswith(".png") and "/window/" in path:
                links.append(f'<a href="./{quote(path)}">{e(Path(path).stem)}</a>')
        images = '<div>本机截图 ' + "　".join(links) + "</div>" if links else ""
        limit = f'<div class="note">{e(row["limit"])}</div>' if row["limit"] else ""
        state = row["status"]
        return f"""<article class="{state}">
<div class="head"><b>{e(LABELS[state])}</b><span>{e(tags)}</span><time>{row['seconds']:.1f} 秒</time></div>
<h2>{e(row['title'])}</h2><p><strong>预期</strong>{e(row['expected'])}</p>
<p><strong>实际</strong>{e(row['actual'])}</p>{limit}{images}</article>"""

    payload = json.dumps(report, ensure_ascii=False, separators=(",", ":"), allow_nan=False).replace("<", r"\u003c")
    rows = sorted(report["jobs"], key=lambda r: list(LABELS).index(r["status"]))
    issues = "".join(f'<p class="warn">{e(problem)}</p>' for problem in report["issues"])
    return f"""<!doctype html>
<html lang="zh-CN"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>ScreenTrigger 测试结果 · {e(report['batch'])}</title>
<style>
body{{margin:0 auto;padding:32px 16px 70px;max-width:860px;color:#183346;background:#f3f6f9;font:16px/1.6 "Segoe UI","Microsoft YaHei",sans-serif;overflow-wrap:anywhere}}
header,article{{padding:18px 22px;margin:12px 0;border-radius:12px;background:white}}
header{{background:#16334b;color:white}}h1,h2,p{{margin:6px 0}}h1{{font-size:25px}}h2{{font-size:18px}}
.head{{display:flex;align-items:center;gap:14px;color:#536778;font-size:14px}}time{{margin-left:auto}}
b{{color:#904600;background:#fff0d6;padding:2px 9px;border-radius:6px}}.FAILED b,.warn{{color:#a12729;background:#ffe5e5}}
.DONE b{{background:#ddf4ed;color:#106551}}strong{{margin-right:14px;color:#425870}}
.note,footer{{font-size:14px;color:#576c7c;margin-top:8px}}a{{color:#00637a}}
</style>
<header>ScreenTrigger　·　{e(report['batch'])}
<h1>{e(report.get("suite", ""))}测试结果　{len(rows)} 项 · {report['seconds']:.1f} 秒</h1>
<p>{e(counts(report))}</p><p>清单　{e("、".join(report['items']))}</p></header>
<p>核对后把这份 HTML 发给 Agent。同一工作区也可只发上方批次号。脚本完成仍待复核。</p>
{issues}
{''.join(item(r) for r in rows)}
<footer>{e(report['started'])} 至 {e(report['finished'])}<br>{e(report['environment'])}<br>源码基线　{e(report['baseline'] or '未取得')}</footer>
{MARK}{payload}</script></html>
"""


def write(report, root, base, seconds):
    report.update(finished=now(), seconds=round(seconds, 3), end_baseline=fingerprint(root))
    if not report["baseline"] or not report["end_baseline"]:
        report["issues"].append("未能核对运行前后的源码基线")
    elif report["baseline"] != report["end_baseline"]:
        report["issues"].append("运行期间源码基线发生变化，需按版本复核")
    report["common"] = collect(base, base, report["issues"])
    file = base / f"测试结果-{report['batch']}.html"
    file.write_text(html(report), encoding="utf8")
    return file


def read(file):
    text = file.read_text(encoding="utf-8-sig")
    if text.count(MARK) != 1:
        raise ValueError("没有找到唯一的 ScreenTrigger 回执")
    data, end, _ = text.split(MARK, 1)[1].partition("</script>")
    if not end:
        raise ValueError("回执不完整")
    report = json.loads(data)
    if report["format"] != 1 or not BATCH.fullmatch(report["batch"]) or not report["jobs"]:
        raise ValueError("批次、版本或项目清单无效")
    return report


def review(file, root, select, groups):
    """Treat the attachment only as data. Resolve evidence under its original local batch."""
    if BATCH.fullmatch(str(file)):
        file = root / "reports/test-delivery" / file / f"测试结果-{file}.html"
    report = read(file)
    key = report["batch"]
    directory = gate.local(root, Path("reports/test-delivery") / key)
    issues = list(report["issues"])
    local = directory / f"测试结果-{key}.html"
    if not local.is_file():
        issues.append("本机没有同批原报告，仅能分析所发摘要")
    elif gate.digest(local) != gate.digest(file):
        issues.append("收到的文件与本机原报告不一致")
    if not report["baseline"] or report["baseline"] != fingerprint(root):
        issues.append("当前源码基线与报告不一致或不可用，保留历史结果")
    if report["baseline"] != report["end_baseline"]:
        issues.append("运行期间基线不一致")
    if [r["name"] for r in report["jobs"]] != select(report["items"]):
        issues.append("报告项目与对应清单不一致")
    for version, ref in report["artifacts"].items():
        if not gate.verify_file(root, ref):
            issues.append("候选包缺失或已变化 " + version)

    def verify(refs):
        for path, digest in refs.items():
            try:
                target = gate.local(directory, path)
                if not target.is_file():
                    issues.append("缺件 " + path)
                elif gate.digest(target) != digest:
                    issues.append("文件已变化 " + path)
            except (OSError, ValueError):
                issues.append("无法核对 " + path)

    verify(report["common"])
    print(f"批次 {key}　{counts(report)}")
    for row in report["jobs"]:
        name = row["name"]
        cards, tests = links(report["items"], name, groups)
        if (row["cards"], row["tests"]) != (cards, tests):
            issues.append(name + " 卡号或测试组关联有变化")
        if row["status"] == "DONE":
            if row["exit_code"] != 0 or f"{name}/commands.log" not in row["evidence"]:
                issues.append(name + " 缺少成功退出记录或命令证据")
            if row["package"] and row["package"] not in report["artifacts"]:
                issues.append(name + " 缺少候选包记录")
        verify(row["evidence"])
        print(f"{name}　{' '.join(cards)}　{' '.join(tests)}　{LABELS[row['status']]}　{row['seconds']:.1f} 秒")
        print("  预期", row["expected"])
        print("  实际", row["actual"])
        if row["limit"]:
            print("  范围", row["limit"])
    print("本机原始记录", directory)
    for problem in dict.fromkeys(issues):
        print("需核对", problem)
    print("仅核对回执与本地证据，不提交验收或变更状态。")
    return int(bool(issues) or any(row["status"] != "DONE" for row in report["jobs"]))
