"""Human-launched TASK-102–110 regression, including isolated stop and ownership cases."""
import argparse
import os
import sys

import test_delivery as delivery


class ActionBatch(delivery.Batch):
    def execute(self, name, *, blocked_diagnostic=None):
        super().execute(name, blocked_diagnostic=blocked_diagnostic)
        if name not in ("native", "input"):
            return
        env = os.environ.copy()
        env.pop("PYTHONOPTIMIZE", None)
        env.update(PYTHONUTF8="1", PYTHONDONTWRITEBYTECODE="1", SIDECAR_PYTHON=sys.executable)
        out = self.out / name
        if name == "native":
            self.invoke(["cargo", "test", "--offline", "--locked", "--manifest-path",
                         "native/host/Cargo.toml", "--target-dir", "dist/native-host",
                         "--lib", "input::action_properties::"], out, 300, env)
        else:
            if not delivery.active_desktop():
                raise delivery.Blocked("请解锁桌面后再启动键鼠专窗")
            folder = out / "action-boundaries"
            data = str(folder / "data")
            env.update(SIDECAR_DATA_DIR=data, SCREENTRIGGER_DATA_DIR=data)
            self.invoke([*delivery.PY, delivery.SUITE / "action_window.py", delivery.DLL,
                         folder], out, 180, env)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--run", action="store_true", help="由人启动完整键鼠回归")
    args = parser.parse_args()
    items = list(delivery.ACTION_CARDS)
    names = delivery.select(items)
    print("键鼠与动作属性 102–110，含持有冲突、暂停、长按及拖拽中断。")
    print("预计 7–27 分钟，冷构建另留 1–5 分钟。请保持桌面解锁，让出前台和键鼠。")
    if not args.run:
        print("仅预览", *names)
        return 0
    if os.name != "nt" or not __debug__:
        parser.error("请使用 Windows 工作区的 Python，保持断言开启")
    os.chdir(delivery.ROOT)
    return ActionBatch(items).run(names, open_report=True)


if __name__ == "__main__":
    raise SystemExit(main())
