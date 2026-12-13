"""Build the isolated script automation catalogue from the four task books."""
from graphlib import TopologicalSorter
import re

VERSION = "script-automation-v3"
PLAN = "docs/agent/脚本自动化-开发计划.md"
# Only direct cross-version prerequisites. Inherited tasks follow the DAG.
LEGACY = {
    58: (6, 13, 16, 21), 59: (), 60: (7, 14, 15, 42), 61: (11,),
    62: (20, 41), 63: (17, 18, 19, 22, 34, 35, 36, 37),
    64: (5, 23, 25, 45), 65: (12,), 66: (22,), 67: (20,),
}
MODULES = {
    27: (12, 20, 22, 25, 45), 28: (7, 13, 16, 41, 42),
    29: (17, 18, 19, 31, 34, 35, 37), 30: (5, 10, 11, 28, 39, 41),
    31: (18, 19, 36, 37),
}
NEEDS = {26: [1, 2, 4, 10, 11, 18], 27: [5, 6, 13, 16], 28: [2, 4, 10],
         29: [3, 7, 15], 30: [6, 12], 31: [7, 17]}


def cards(text):
    for line in text.splitlines():
        if re.match(r"^\| \d{3} ", line):
            name, deps, *spec, groups = [x.strip() for x in line.split("|")[1:-1]]
            num, title = name.split(" ", 1)
            yield int(num), title, deps, groups, " ".join(spec[:-1]), spec[-1]
    for m in re.finditer(r"^### (\d{3}) · (.+?)\n([\s\S]*?)(?=^##|\Z)", text, re.M):
        num, title, body = m.groups()
        match = re.search(r"前置(无本批卡| [\d、]+) · 测试组 ([\d、]+)", body)
        if not match or "**验收。**" not in body:
            raise ValueError(f"Invalid task {num}")
        design, expected = body.split("**验收。**", 1)
        yield int(num), title, match[1].strip(), match[2], design.strip(), expected.strip()


def build(root):
    tasks, tests, checks, requirements = {}, {}, {}, {}
    plan = (root / PLAN).read_text(encoding="utf8")
    for num, title, ranges, coverage, old in re.findall(
            r"^\| (0\d\d) ([^|]+) \| (.*?) \| (.*?) \| (.*?) \|$", plan, re.M):
        gid = "TEST-" + num
        if gid in tests or int(num) not in NEEDS:
            raise ValueError(gid)
        members = set()
        for part in ranges.split("、"):
            ends = part.split("–")
            members.update(range(int(ends[0]), int(ends[-1]) + 1))
        tests[gid] = dict(id=gid, title=title, checks=[], source=PLAN, regression_groups=old,
                          coverage=coverage, members=sorted(members))
    if len(tests) != 6:
        raise ValueError("Expected six script groups")

    def add(owner, suffix, expected, source, task=None):
        key = f"{owner}.{suffix}"
        field = "task" if owner in tasks else "test"
        if key in checks or not expected:
            raise ValueError(key)
        checks[key] = dict(id=key, owner=owner, expected=expected, source=source,
                           kind="task" if field == "task" else "acceptance",
                           allow_na=False, requires_artifact=False, **{field: owner})
        if task:
            checks[key]["affected_tasks"] = [task]
        (tasks if field == "task" else tests)[owner]["checks"].append(key)

    for stage, start, stop in zip("一二三四", (58, 68, 84, 111), (68, 84, 111, 127)):
        path, = (root / "docs/agent").glob(f"脚本自动化-{stage}-*.md")
        source = path.relative_to(root).as_posix()
        book = path.read_text(encoding="utf8")
        for n, title, deps, groups, design, expected in cards(book):
            tid = f"TASK-{n:03}"
            gids = ["TEST-" + g for g in groups.split("、")]
            if (tid in tasks or n not in range(start, stop)
                    or gids != [g for g, test in tests.items() if n in test["members"]]):
                raise ValueError(f"Task/group mismatch {tid}")
            dependencies = [] if deps == "无本批卡" else ["TASK-" + d for d in deps.split("、")]
            legacy = LEGACY[n] if n in LEGACY else sorted({i for g in gids for i in MODULES[int(g[-3:])]})
            needs = sorted({f"U{i:02}" for g in gids for i in NEEDS[int(g[-3:])]})
            tasks[tid] = dict(id=tid, stage=stage, title=title, group=VERSION, source=source,
                              dependencies=dependencies, tests=gids, requirements=needs, checks=[],
                              legacy_dependencies=[f"TASK-{i:03}" for i in legacy])
            for uid in needs:
                row = requirements.setdefault(uid, dict(tasks=[], tests=[]))
                row["tasks"].append(tid)
                row["tests"] = sorted(set(row["tests"]) | set(gids))
            add(tid, "DESIGN", design, source)
            add(tid, "HANDOFF", "核对实现产物、基础检查、旧接口、异常及取消路径、影响回归与原始记录。", PLAN)
            for i, clause in enumerate(filter(None, re.split("[。；]", expected)), 1):
                if clause.strip():
                    add(tid, f"VERIFY.{i:02}", clause.strip(), source)
            for gid in gids:
                add(gid, f"CASE.{n:03}", expected, source, tid)
    if set(tasks) != {f"TASK-{n:03}" for n in range(58, 127)}:
        raise ValueError("Expected exactly tasks 058–126")
    graph = {t: row["dependencies"] for t, row in tasks.items()}
    if any(set(ds) - tasks.keys() or len(ds) != len(set(ds)) for ds in graph.values()):
        raise ValueError("Unregistered or duplicate prerequisite")
    tuple(TopologicalSorter(graph).static_order())
    for gid, test in tests.items():
        add(gid, "REGRESSION", test["coverage"] + "。回归 " + test["regression_groups"], PLAN)
    checks["RELEASE.REVIEW"] = dict(id="RELEASE.REVIEW", owner="发布负责人", kind="release",
        expected="全部任务和测试组通过后独立签核同一版本候选及源码基线。", source=PLAN,
        allow_na=False, requires_artifact=True)
    return dict(schema_version=1, version=VERSION, tasks=tasks, tests=tests, checks=checks,
                requirements=requirements, successes={}, decisions={}, risks={})
