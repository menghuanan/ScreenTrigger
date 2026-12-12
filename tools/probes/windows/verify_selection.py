"""Shared selection and private-window helpers for desktop acceptance drivers."""

import ctypes
import ctypes.wintypes as wt
import subprocess
import time

from common import GA_ROOT, MiniWindow, gdi32, user32
from input_probe import INPUT, MOUSEINPUT


user32.FindWindowW.argtypes = [wt.LPCWSTR, wt.LPCWSTR]
user32.FindWindowW.restype = wt.HWND
user32.WindowFromPoint.argtypes = [wt.POINT]
user32.WindowFromPoint.restype = wt.HWND
user32.GetDC.argtypes = [wt.HWND]
user32.GetDC.restype = wt.HDC
user32.ReleaseDC.argtypes = [wt.HWND, wt.HDC]
user32.FillRect.argtypes = [wt.HDC, ctypes.POINTER(wt.RECT), wt.HBRUSH]
gdi32.CreateSolidBrush.restype = wt.HBRUSH
gdi32.DeleteObject.argtypes = [wt.HGDIOBJ]
gdi32.TextOutW.argtypes = [wt.HDC, ctypes.c_int, ctypes.c_int, wt.LPCWSTR, ctypes.c_int]
gdi32.SetBkMode.argtypes = [wt.HDC, ctypes.c_int]


def qpc():
    value = ctypes.c_longlong()
    ctypes.windll.kernel32.QueryPerformanceCounter(ctypes.byref(value))
    return value.value


def require(condition, detail):
    if not condition:
        raise RuntimeError(detail)


def invoke(hwnd, automation_id):
    # UIA targets a control within this HWND even when another application is running.
    script = f"""
Add-Type -AssemblyName UIAutomationClient
$root = [Windows.Automation.AutomationElement]::FromHandle([intptr]{int(hwnd)})
$cond = New-Object Windows.Automation.PropertyCondition(
    [Windows.Automation.AutomationElement]::AutomationIdProperty, '{automation_id}')
$button = $root.FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
if (!$button -or !$button.Current.IsEnabled) {{ exit 2 }}
$button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
"""
    subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script],
                   check=True, timeout=10, creationflags=subprocess.CREATE_NO_WINDOW)


class TimerTarget(MiniWindow):
    """Each paint has a unique RGB identifier and reference edges in physical pixels."""

    def __init__(self, monitor):
        self.frames = []
        self.last_paint = 0.0
        self.region = (monitor["x"] + 75, monitor["y"] + 100, 160, 96)
        super().__init__("ScreenTrigger TASK-002 timer", *self.region, popup=True)
        require(self.hwnd, "timer HWND unavailable")
        user32.SetWindowPos(self.hwnd, -1, *self.region, 0x10)  # TOPMOST, NOACTIVATE
        self.paint()

    def paint(self):
        seq = len(self.frames)
        color = (30 + seq % 160, 130 + (seq // 160) % 60, 89)
        dc = user32.GetDC(self.hwnd)
        require(dc, "timer DC unavailable")
        started = qpc()
        try:
            for rect, rgb in [((0, 0, 160, 96), (20, 47, 70)), ((2, 2, 158, 94), color)]:
                brush = gdi32.CreateSolidBrush(rgb[0] | rgb[1] << 8 | rgb[2] << 16)
                try:
                    require(user32.FillRect(dc, ctypes.byref(wt.RECT(*rect)), brush), "timer paint failed")
                finally:
                    gdi32.DeleteObject(brush)
            label = f"FRAME {seq:04d}"
            gdi32.SetBkMode(dc, 1)
            gdi32.TextOutW(dc, 8, 6, label, len(label))
            gdi32.GdiFlush()
        finally:
            user32.ReleaseDC(self.hwnd, dc)
        self.frames.append(dict(seq=seq, rgb=color, started_ticks=started))
        self.last_paint = time.monotonic()

    def wait(self, predicate, timeout=7):
        deadline = time.monotonic() + timeout
        while time.monotonic() < deadline:
            self.pump(10)
            if time.monotonic() - self.last_paint >= .22:
                self.paint()
            result = predicate()
            if result:
                return result
        raise TimeoutError("timed out waiting for the probe")


def own_window(pid, title):
    hwnd = user32.FindWindowW(None, title)
    actual = wt.DWORD()
    if hwnd:
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(actual))
    return hwnd if actual.value == pid else None


def send(items):
    require(user32.SendInput(len(items), (INPUT * len(items))(*items), ctypes.sizeof(INPUT)) == len(items),
            "SendInput did not dispatch the requested batch")


def drag(hwnd, a, b, target):
    def move(point):
        hit = user32.WindowFromPoint(wt.POINT(*point))
        require(user32.GetForegroundWindow() == hwnd and user32.GetAncestor(hit, GA_ROOT) == hwnd,
                "overlay does not own the foreground and target point")
        require(user32.SetCursorPos(*point), "cannot move to selection point")
        target.pump(45)

    require(not user32.GetAsyncKeyState(1) & 0x8000, "left mouse button already held")
    move(a)
    down, up = INPUT(type=0), INPUT(type=0)
    down.mi, up.mi = MOUSEINPUT(dwFlags=2), MOUSEINPUT(dwFlags=4)
    send([down])
    try:
        target.pump(60)
        move(b)
    finally:
        send([up])
    target.pump(80)
