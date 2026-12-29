"""Windows offline test for the built PortableLethe proxy and its v1 event."""

import argparse
from contextlib import contextmanager
import ctypes as ct
from ctypes import wintypes as wt
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time

ROOT = Path(__file__).resolve().parents[1]
DLL = ROOT / "doorstop/build/windows/x64/release/winhttp.dll"
K32 = ct.WinDLL("kernel32", use_last_error=True)
K32.OpenProcess.argtypes = [wt.DWORD, wt.BOOL, wt.DWORD]
K32.OpenProcess.restype = wt.HANDLE
K32.GetProcessTimes.argtypes = [wt.HANDLE] + [ct.POINTER(wt.FILETIME)] * 4
K32.CreateEventW.argtypes = [wt.LPVOID, wt.BOOL, wt.BOOL, wt.LPCWSTR]
K32.CreateEventW.restype = wt.HANDLE
K32.OpenEventW.argtypes = [wt.DWORD, wt.BOOL, wt.LPCWSTR]
K32.OpenEventW.restype = wt.HANDLE
K32.WaitForSingleObject.argtypes = [wt.HANDLE, wt.DWORD]
K32.WaitForSingleObject.restype = wt.DWORD
K32.CloseHandle.argtypes = [wt.HANDLE]


def event_name(pid):
    process = K32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not process:
        raise ct.WinError(ct.get_last_error())
    try:
        times = [wt.FILETIME() for _ in range(4)]
        if not K32.GetProcessTimes(process, *(ct.byref(t) for t in times)):
            raise ct.WinError(ct.get_last_error())
        ticks = (times[0].dwHighDateTime << 32) | times[0].dwLowDateTime
        return f"Local\\PortableLethe.Ready.v1.{pid}.{ticks:016x}"
    finally:
        K32.CloseHandle(process)


def probe(name):
    event = K32.OpenEventW(0x00100000, False, name)  # SYNCHRONIZE
    if not event:
        if ct.get_last_error() == 2:  # ERROR_FILE_NOT_FOUND
            return "absent"
        raise ct.WinError(ct.get_last_error())
    try:
        status = K32.WaitForSingleObject(event, 0)
        if status == 0:
            return "ready"
        if status == 258:
            return "pending"
        raise ct.WinError(ct.get_last_error())
    finally:
        K32.CloseHandle(event)


def exercise(work, mode, action, *, precreate=False, page=None):
    env = os.environ.copy()
    for key in ("DOORSTOP_DISABLE", "DOORSTOP_INITIALIZED", "PORTABLELETH_LAUNCH_MODE",
                "LIMBUS_MODE"):
        env.pop(key, None)
    args = [work / "host.exe", action]
    if page:
        args.extend([page, mode])
    else:
        env["LIMBUS_MODE"] = mode
    if action == "disabled":
        env["DOORSTOP_DISABLE"] = "TRUE"
    stages = ["before", "pending"]
    if action not in ("early_exit", "disabled"):
        stages.append("initializing")
        if page and action == "success":
            stages.append("page")
        if mode != "close":
            if mode != "vanilla" and action == "success":
                stages.append(mode)  # The fake CoreCLR delegate reports the actual mode.
            stages.extend(["returned", "repeated"])
    with subprocess.Popen(args, cwd=work, env=env, stdin=subprocess.PIPE,
                          stdout=subprocess.PIPE, text=True) as child:
        # One watchdog covers both checkpoints and Windows desktop teardown.
        timer = threading.Timer(45 if page else 20, child.kill)
        timer.start()
        previous = None
        closing = None
        try:
            name = event_name(child.pid)
            for stage in stages:
                actual = child.stdout.readline().strip()
                assert actual == stage, (mode, action, stage, actual, child.poll())
                ready = stage in ("returned", "repeated") and action == "success"
                expected = "ready" if ready else "pending"
                if stage == "before" or action == "disabled":
                    expected = "absent"
                # Both observers must see the same state, including late subscribers.
                for _ in range(2):
                    state = probe(name)
                    assert state == expected, (mode, action, stage, name, state)
                if stage == "page" and mode == "close":
                    # Keep a reader alive across ExitProcess to detect a late signal.
                    closing = K32.OpenEventW(0x00100000, False, name)
                    assert closing, ct.get_last_error()
                if stage == "before" and precreate:
                    # Simulate a broken observer that created a signaled event first.
                    previous = K32.CreateEventW(None, True, True, name)
                    if not previous:
                        raise ct.WinError(ct.get_last_error())
                elif previous:
                    K32.CloseHandle(previous)
                    previous = None
                child.stdin.write("\n")
                child.stdin.flush()
            code = child.wait()
            assert code == 0, code
            if closing:
                assert probe(name) == "pending", name
                K32.CloseHandle(closing)
                closing = None
            assert probe(name) == "absent", name
        except BaseException:
            log = work / f"PortableLethe/logs/doorstop_{child.pid:x}.log"
            if log.exists():
                print(log.read_text(encoding="utf-8", errors="replace"))
            child.kill()
            raise
        finally:
            timer.cancel()
            if closing:
                K32.CloseHandle(closing)
            if previous:
                K32.CloseHandle(previous)
    print("PASS", page or "forced", mode, action, "(precreated)" if precreate else "")


@contextmanager
def fixture_directory():
    # The Windows image loader can briefly keep host.exe mapped after process exit.
    with tempfile.TemporaryDirectory() as tmp:
        work = Path(tmp)
        try:
            yield work
        finally:
            for name in ("host.exe", "winhttp.dll"):
                deadline = time.monotonic() + 10
                while True:
                    try:
                        (work / name).unlink(missing_ok=True)
                        break
                    except PermissionError:
                        if time.monotonic() >= deadline:
                            raise
                        time.sleep(0.1)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--page", action="store_true",
                        help="also exercise the native UI on a separate Windows desktop")
    args = parser.parse_args()
    gcc = shutil.which("gcc") or r"E:\software\mingw64\bin\gcc.exe"
    with fixture_directory() as work:
        shutil.copyfile(DLL, work / "winhttp.dll")
        subprocess.run([gcc, "-Os", ROOT / "tools/launch_ready_host.c", "-o",
                        work / "host.exe", "-luser32"], check=True)
        # The executable itself provides the fake CoreCLR exports.
        (work / "doorstop_config.ini").write_text(
            "[General]\nenabled=true\ntarget_assembly=host.exe\n"
            "[Il2Cpp]\ncoreclr_path=host.exe\ncorlib_dir=.\n", encoding="ascii")
        exercise(work, "vanilla", "disabled")
        exercise(work, "vanilla", "early_exit")
        exercise(work, "vanilla", "success", precreate=True)
        for mode in ("vanilla", "official", "private"):
            exercise(work, mode, "failure")
            exercise(work, mode, "success")
        if args.page:
            settings = work / "PortableLethe"
            (settings / "official").mkdir(parents=True, exist_ok=True)
            (settings / "official" / "Inert.dll").touch()  # Enable the official card.
            (settings / "launcher.json").write_text(
                '{"FrameworkUpdateMode":"off","WindowTopMost":false}', encoding="ascii")
            for path in ("plain", "nested"):
                exercise(work, "close", "success", page=path)
                exercise(work, "official", "failure", page=path)
            for mode in ("vanilla", "official", "private"):
                exercise(work, mode, "success", page="nested")


if __name__ == "__main__":
    main()
