# Windows smoke test, requires pywin32. Uses a separate, non-interactive desktop.
import ctypes
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time
import uuid

import win32api
import win32event
import win32file
import win32gui as gui
import win32pipe
import win32process
import win32service

exe = Path(__file__).resolve().parent / "bin" / "PortableLethe.Progress.exe"
assert exe.is_file()
name = "LetheTest" + uuid.uuid4().hex
desk = win32service.CreateDesktop(name, 0, 0x1FF, None)
si = win32process.STARTUPINFO()
si.lpDesktop = name


def spawn(args, root):
    return win32process.CreateProcess(None, subprocess.list2cmdline(args), None, None,
                                      False, 0x8000000, None, root, si)


def wait_for(test):
    deadline = time.monotonic() + 8
    while time.monotonic() < deadline:
        result = test()
        if result:
            return result
        time.sleep(.05)
    raise AssertionError("window did not reach expected state")


def run(root, mode):
    lang = "zh-Hans" if mode == "error" else "en-US"
    (Path(root) / "PortableLethe" / "launcher.json").write_text(json.dumps({"Language": lang}))
    key = "PortableLethe-" + uuid.uuid4().hex
    server = win32pipe.CreateNamedPipe(r"\\.\pipe" + "\\" + key, win32pipe.PIPE_ACCESS_OUTBOUND,
                                       win32pipe.PIPE_NOWAIT, 1, 65536, 4096, 0, None)
    parent = os.getpid()
    if mode == "parent":
        import sys
        child = spawn([sys.executable, "-c", "import time; time.sleep(3)"], root)
        parent = child[2]
    proc, _, pid, _ = spawn([str(exe), key, str(parent), "1100"], root)

    def window():
        try:
            for w in desk.EnumDesktopWindows():
                if gui.GetClassName(w) == "PortableLetheProgress" and win32process.GetWindowThreadProcessId(w)[1] == pid:
                    return int(w)
        except win32api.error:
            pass

    try:
        hwnd = wait_for(window)
        wait_for(lambda: gui.IsWindowVisible(hwnd))
        for chunk in [b"L|\xe6", b"\xb5\x8b\xe8\xaf\x95\nS|ana", b"lyze|10\n"]:
            win32file.WriteFile(server, chunk)
        wait_for(lambda: ("分析" if mode == "error" else "Analyzing") in gui.GetWindowText(hwnd))
        dpi = ctypes.windll.user32.GetDpiForWindow(hwnd)
        def height():
            r = gui.GetWindowRect(hwnd)
            return r[3] - r[1]
        old = height()
        gui.PostMessage(hwnd, 0x201, 1, round(230*dpi/96)*65536 + round(65*dpi/96))
        wait_for(lambda: height() > old)
        if mode == "done":
            gui.PostMessage(hwnd, 16, 0, 0)
            wait_for(lambda: gui.IsIconic(hwnd))
            win32file.WriteFile(server, b"S|handoff|99\n")
            wait_for(lambda: "BepInEx" in gui.GetWindowText(hwnd))
            win32file.WriteFile(server, b"D|done\n")
        elif mode == "error":
            win32file.WriteFile(server, b"L|failure\nE|failed\n")
            wait_for(lambda: "失败" in gui.GetWindowText(hwnd))
            server.Close()
            time.sleep(.3)
            assert gui.IsWindow(hwnd)
            gui.PostMessage(hwnd, 16, 0, 0)
        elif mode == "disconnect":
            server.Close()
        assert win32event.WaitForSingleObject(proc, 6000) == 0
        assert win32process.GetExitCodeProcess(proc) == 0
        print("PASS", mode, lang, flush=True)
    finally:
        server.Close()


with tempfile.TemporaryDirectory() as root:
    (Path(root) / "PortableLethe").mkdir()
    for case in ("done", "error", "disconnect", "parent"):
        run(root, case)
