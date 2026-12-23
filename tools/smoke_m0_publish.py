"""M0 发布 exe 进程级冒烟脚本（仅开发期验收使用，App 与测试均不调用）。

用法（在仓库根目录执行）：
    py tools/smoke_m0_publish.py

验证内容：
1. 直接启动 publish/MyNote/MyNote.exe，验证主窗口存活、同级目录创建、日志与 .NET 10 运行时，随后 WM_CLOSE 正常关闭并验证退出码 0。
2. 日志目录被同名文件占用时，验证弹出中文 Win32 原生对话框，点击确定后受控退出（退出码 3）。
3. 配置子目录被同名文件占用时，验证文件日志记录失败、弹出中文 Win32 原生对话框，点击确定后受控退出（退出码 2）。
测试使用硬链接临时目录，执行完毕后全部清理，不遗留临时数据。
"""

from __future__ import annotations

import ctypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

user32 = ctypes.windll.user32
kernel32 = ctypes.windll.kernel32

WM_CLOSE = 0x0010
WM_COMMAND = 0x0111
IDOK = 1
GENERIC_READ = 0x80000000
OPEN_EXISTING = 3
FILE_SHARE_READ = 0x00000001
FILE_SHARE_WRITE = 0x00000002
FILE_SHARE_DELETE = 0x00000004
INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value

user32.EnumWindows.argtypes = [ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p), ctypes.c_void_p]
user32.GetWindowTextLengthW.argtypes = [ctypes.c_void_p]
user32.GetWindowTextW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_int]
user32.GetWindowThreadProcessId.argtypes = [ctypes.c_void_p, ctypes.POINTER(ctypes.c_ulong)]
user32.IsWindowVisible.argtypes = [ctypes.c_void_p]
user32.FindWindowW.argtypes = [ctypes.c_wchar_p, ctypes.c_wchar_p]
user32.FindWindowW.restype = ctypes.c_void_p
user32.PostMessageW.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_void_p, ctypes.c_void_p]
user32.GetClassNameW.argtypes = [ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_int]
user32.EnumChildWindows.argtypes = [ctypes.c_void_p, ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p), ctypes.c_void_p]
kernel32.CreateFileW.argtypes = [ctypes.c_wchar_p, ctypes.c_uint, ctypes.c_uint, ctypes.c_void_p, ctypes.c_uint, ctypes.c_uint, ctypes.c_void_p]
kernel32.CreateFileW.restype = ctypes.c_void_p
kernel32.ReadFile.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_uint, ctypes.POINTER(ctypes.c_uint), ctypes.c_void_p]
kernel32.CloseHandle.argtypes = [ctypes.c_void_p]


def get_window_text(hwnd: int) -> str:
    length = user32.GetWindowTextLengthW(hwnd)
    if length <= 0:
        return ""
    buf = ctypes.create_unicode_buffer(length + 1)
    user32.GetWindowTextW(hwnd, buf, length + 1)
    return buf.value


def get_class_name(hwnd: int) -> str:
    buf = ctypes.create_unicode_buffer(256)
    user32.GetClassNameW(hwnd, buf, 256)
    return buf.value


def find_pid_windows(pid: int) -> list[tuple[int, str, str]]:
    result: list[tuple[int, str, str]] = []

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def callback(hwnd, _lparam):
        proc_id = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid and user32.IsWindowVisible(hwnd):
            result.append((hwnd, get_window_text(hwnd), get_class_name(hwnd)))
        return True

    user32.EnumWindows(callback, 0)
    return result


def read_text_shared(path: Path) -> str:
    handle = kernel32.CreateFileW(
        str(path),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        None,
        OPEN_EXISTING,
        0x00800000,  # FILE_FLAG_SEQUENTIAL_SCAN
        None,
    )
    if handle == INVALID_HANDLE_VALUE or handle is None:
        raise OSError(f"无法以共享方式打开日志文件：{path} (err={ctypes.get_last_error()})")
    try:
        chunks = bytearray()
        buf = (ctypes.c_ubyte * 65536)()
        read = ctypes.c_uint(0)
        while True:
            if not kernel32.ReadFile(handle, buf, len(buf), ctypes.byref(read), None):
                break
            if read.value == 0:
                break
            chunks.extend(bytes(buf[: read.value]))
        return chunks.decode("utf-8-sig", errors="replace")
    finally:
        kernel32.CloseHandle(handle)


def hardlink_tree(src: Path, dst: Path) -> None:
    dst.mkdir(parents=True, exist_ok=True)
    for item in src.iterdir():
        if item.name in {"notes", "trash", "models", "data", "config", "logs"}:
            continue
        target = dst / item.name
        if item.is_dir():
            shutil.copytree(item, target, copy_function=os.link)
        else:
            os.link(item, target)


def get_dialog_static_texts(dialog_hwnd: int) -> list[str]:
    texts: list[str] = []

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def callback(hwnd, _lparam):
        if get_class_name(hwnd) == "Static":
            t = get_window_text(hwnd)
            if t:
                texts.append(t)
        return True

    user32.EnumChildWindows(dialog_hwnd, callback, 0)
    return texts


BM_CLICK = 0x00F5
user32.SendMessageW.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_void_p, ctypes.c_void_p]
user32.SendMessageW.restype = ctypes.c_void_p
user32.FindWindowExW.argtypes = [ctypes.c_void_p, ctypes.c_void_p, ctypes.c_wchar_p, ctypes.c_wchar_p]
user32.FindWindowExW.restype = ctypes.c_void_p


def click_dialog_ok(dialog_hwnd: int) -> dict:
    # 先尝试通过真实按钮控件发 BM_CLICK；若 0.8 秒内未关闭则补发标准 WM_CLOSE 关闭模态框
    btn = user32.FindWindowExW(dialog_hwnd, None, "Button", None)
    method = "WM_CLOSE"
    if btn:
        user32.SendMessageW(btn, BM_CLICK, 0, 0)
        method = "BM_CLICK_on_OK_button"
    time.sleep(0.8)
    if user32.IsWindow(dialog_hwnd):
        user32.PostMessageW(dialog_hwnd, WM_CLOSE, 0, 0)
        method += "+WM_CLOSE_fallback"
    return {"ok_button_hwnd": int(btn or 0), "close_method": method}


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    publish_dir = repo_root / "publish" / "MyNote"
    exe_path = publish_dir / "MyNote.exe"
    if not exe_path.exists():
        print(f"[FAIL] 未找到发布产物：{exe_path}", file=sys.stderr)
        return 1

    for sub in ["notes", "trash", "models", "data", "config", "logs"]:
        stale = publish_dir / sub
        if stale.is_dir():
            shutil.rmtree(stale)
        elif stale.exists():
            stale.unlink()

    all_files = [p for p in publish_dir.rglob("*") if p.is_file()]
    total_bytes = sum(p.stat().st_size for p in all_files)
    runtimeconfig_path = publish_dir / "MyNote.runtimeconfig.json"
    runtimeconfig = json.loads(runtimeconfig_path.read_text(encoding="utf-8"))

    report: dict = {
        "publish_dir": str(publish_dir),
        "publish_file_count": len(all_files),
        "publish_size_bytes": total_bytes,
        "publish_size_mb": round(total_bytes / (1024 * 1024), 2),
        "has_coreclr": (publish_dir / "coreclr.dll").exists(),
        "has_clrjit": (publish_dir / "clrjit.dll").exists(),
        "runtimeconfig_tfm": runtimeconfig.get("runtimeOptions", {}).get("tfm"),
        "includedFrameworks": runtimeconfig.get("runtimeOptions", {}).get("includedFrameworks"),
    }
    print("[INFO] 发布产物信息：", json.dumps(report, ensure_ascii=False))

    # 1. 正常启动与关闭
    proc = subprocess.Popen([str(exe_path)], cwd=str(publish_dir))
    main_hwnd = None
    main_title = None
    try:
        deadline = time.time() + 20
        while time.time() < deadline:
            if proc.poll() is not None:
                raise RuntimeError(f"进程提前退出，退出码={proc.returncode}")
            wins = find_pid_windows(proc.pid)
            candidates = [(h, t, c) for (h, t, c) in wins if t == "MyNote"]
            if candidates:
                main_hwnd, main_title, _ = candidates[0]
                break
            time.sleep(0.25)

        if main_hwnd is None:
            raise RuntimeError(f"20 秒内未找到主窗口，当前窗口列表={find_pid_windows(proc.pid)}")

        time.sleep(3.0)
        alive_after_3s = proc.poll() is None
        wins_after = find_pid_windows(proc.pid)
        still_alive = any(w[0] == main_hwnd for w in wins_after)

        managed_dirs = ["notes", "trash", "models", os.path.join("models", "bge-small-zh-v1.5"), "data", "config", "logs"]
        dirs_created = {d: (publish_dir / d).is_dir() for d in managed_dirs}

        log_files = list((publish_dir / "logs").glob("mynote-*.log"))
        live_log_text = read_text_shared(log_files[0]) if log_files else ""

        report["normal_start"] = {
            "main_window_title": main_title,
            "alive_after_3s": alive_after_3s,
            "window_present_after_3s": still_alive,
            "dirs_created": dirs_created,
            "live_log_excerpt": [line for line in live_log_text.splitlines() if "应用启动" in line][:2],
        }
        print("[INFO] 启动中检查：", json.dumps(report["normal_start"], ensure_ascii=False))

        user32.PostMessageW(main_hwnd, WM_CLOSE, 0, 0)
        exit_code = proc.wait(timeout=15)

        closed_log_text = "\n".join(
            read_text_shared(p) for p in sorted((publish_dir / "logs").glob("mynote-*.log"))
        )
        report["normal_exit"] = {
            "exit_code": exit_code,
            "has_runtime_dotnet10": ".NET 10." in closed_log_text,
            "has_graceful_exit_log": "应用正常退出，退出码=" in closed_log_text,
        }
        print("[INFO] 关闭后检查：", json.dumps(report["normal_exit"], ensure_ascii=False))
    finally:
        if proc.poll() is None:
            proc.kill()
            proc.wait(timeout=5)

    # 2. logs 被文件占用 -> 日志初始化失败原生中文弹窗 -> 受控退出码 3
    log_fail_root = Path(tempfile.mkdtemp(prefix="mynote-m0-smoke-logfail-"))
    try:
        hardlink_tree(publish_dir, log_fail_root)
        (log_fail_root / "logs").write_text("block logs dir", encoding="utf-8")
        p2 = subprocess.Popen([str(log_fail_root / "MyNote.exe")], cwd=str(log_fail_root))
        caption = "MyNote 日志目录不可写"
        try:
            dlg = None
            deadline = time.time() + 20
            while time.time() < deadline:
                if p2.poll() is not None:
                    raise RuntimeError(f"日志失败路径进程未弹窗直接退出，退出码={p2.returncode}")
                dlg = user32.FindWindowW(None, caption)
                if dlg:
                    break
                time.sleep(0.2)

            texts = get_dialog_static_texts(dlg) if dlg else []
            click_info = click_dialog_ok(dlg) if dlg else {}
            exit_code2 = p2.wait(timeout=15)
            report["log_unwritable_case"] = {
                "dialog_found": bool(dlg),
                "dialog_caption": caption,
                "dialog_texts": texts,
                **click_info,
                "exit_code": exit_code2,
                "exited_without_kill": p2.poll() is not None,
            }
            print("[INFO] 日志不可写场景：", json.dumps(report["log_unwritable_case"], ensure_ascii=False))
        finally:
            if p2.poll() is None:
                p2.kill()
                p2.wait(timeout=5)
    finally:
        shutil.rmtree(log_fail_root, ignore_errors=True)

    # 3. config 被文件占用（其他目录含 logs 可写）-> 记录错误日志 + 原生中文弹窗 -> 受控退出码 2
    data_fail_root = Path(tempfile.mkdtemp(prefix="mynote-m0-smoke-datafail-"))
    try:
        hardlink_tree(publish_dir, data_fail_root)
        (data_fail_root / "config").write_text("block config dir", encoding="utf-8")
        p3 = subprocess.Popen([str(data_fail_root / "MyNote.exe")], cwd=str(data_fail_root))
        caption = "MyNote 数据目录不可用"
        try:
            dlg = None
            deadline = time.time() + 20
            while time.time() < deadline:
                if p3.poll() is not None:
                    raise RuntimeError(f"数据目录失败路径进程未弹窗直接退出，退出码={p3.returncode}")
                dlg = user32.FindWindowW(None, caption)
                if dlg:
                    break
                time.sleep(0.2)

            texts = get_dialog_static_texts(dlg) if dlg else []
            click_info = click_dialog_ok(dlg) if dlg else {}
            exit_code3 = p3.wait(timeout=15)

            log_files3 = list((data_fail_root / "logs").glob("mynote-*.log"))
            fail_log = "\n".join(read_text_shared(p) for p in log_files3)
            report["data_dir_unwritable_case"] = {
                "dialog_found": bool(dlg),
                "dialog_caption": caption,
                "dialog_texts": texts,
                **click_info,
                "exit_code": exit_code3,
                "error_logged_to_file": "数据目录初始化/可写检查失败" in fail_log,
            }
            print("[INFO] 数据目录不可写场景：", json.dumps(report["data_dir_unwritable_case"], ensure_ascii=False))
        finally:
            if p3.poll() is None:
                p3.kill()
                p3.wait(timeout=5)
    finally:
        shutil.rmtree(data_fail_root, ignore_errors=True)

    # 4. 清理 publish/MyNote 内本次冒烟产生的运行时目录，保留纯发布二进制产物
    for sub in ["notes", "trash", "models", "data", "config", "logs"]:
        p = publish_dir / sub
        if p.is_dir():
            shutil.rmtree(p)
    report["publish_runtime_dirs_cleaned"] = all(
        not (publish_dir / sub).exists() for sub in ["notes", "trash", "models", "data", "config", "logs"]
    )

    result_path = Path(tempfile.gettempdir()) / "mynote-m0-publish-smoke-result.json"
    result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"[INFO] 冒烟结果 JSON 已保存至 {result_path}")

    ok = (
        report["normal_exit"]["exit_code"] == 0
        and report["normal_exit"]["has_runtime_dotnet10"]
        and report["normal_exit"]["has_graceful_exit_log"]
        and all(report["normal_start"]["dirs_created"].values())
        and report["log_unwritable_case"]["dialog_found"]
        and report["log_unwritable_case"]["exit_code"] == 3
        and report["data_dir_unwritable_case"]["dialog_found"]
        and report["data_dir_unwritable_case"]["exit_code"] == 2
        and report["data_dir_unwritable_case"]["error_logged_to_file"]
    )
    print("[PASS] M0 发布进程冒烟全部通过" if ok else "[FAIL] 存在未通过项")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
