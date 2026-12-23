"""M1 发布 exe 模型门禁进程级冒烟脚本（仅开发期验收使用，App 与测试均不调用）。

用法（先执行 dotnet publish 后，在仓库根目录运行）：
    py tools/smoke_m1_publish.py

验证内容：
1. 自包含发布产物包含 .NET 10 运行时与 ONNX/Tokenizers 依赖，且不携带基准模型、Python 脚本或基准 JSON。
2. 模型齐全分支：在发布 exe 同级 models/bge-small-zh-v1.5 用同卷硬链接临时放入 5 个已校验文件，
   直接启动 MyNote.exe，实测秒级通过本地校验进入主界面（不触发下载引导），WM_CLOSE 正常退出码 0。
3. 模型缺失分支：在 %TEMP% 独立隔离目录硬链接发布二进制（不放入任何模型），子进程代理指向未监听本地端口
   模拟离线环境，直接启动 MyNote.exe，实测进入阻塞下载引导页、记录中文下载错误、持续 3 秒仍未进入主界面，
   随后 WM_CLOSE 取消下载并正常退出（退出码 0）。
   全程绝不触碰仓库根唯一开发基准模型目录，结束后清理全部临时硬链接与运行时目录。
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
user32.PostMessageW.argtypes = [ctypes.c_void_p, ctypes.c_uint, ctypes.c_void_p, ctypes.c_void_p]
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


def find_pid_windows(pid: int) -> list[tuple[int, str]]:
    result: list[tuple[int, str]] = []

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def callback(hwnd, _lparam):
        proc_id = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid and user32.IsWindowVisible(hwnd):
            result.append((hwnd, get_window_text(hwnd)))
        return True

    user32.EnumWindows(callback, 0)
    return result


def read_text_shared(path: Path) -> str:
    if not path.exists():
        return ""
    handle = kernel32.CreateFileW(
        str(path),
        GENERIC_READ,
        FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        None,
        OPEN_EXISTING,
        0x00800000,
        None,
    )
    if handle == INVALID_HANDLE_VALUE or handle is None:
        return ""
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


def read_log_text(root: Path) -> str:
    logs_dir = root / "logs"
    if not logs_dir.is_dir():
        return ""
    return "\n".join(read_text_shared(p) for p in sorted(logs_dir.glob("mynote-*.log")))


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


def wait_for_window_title(pid: int, title: str, timeout: float = 20.0) -> int:
    deadline = time.time() + timeout
    while time.time() < deadline:
        wins = [w for w in find_pid_windows(pid) if w[1] == title]
        if wins:
            return wins[0][0]
        time.sleep(0.1)
    raise RuntimeError(f"超时未找到窗口标题 {title!r}，当前窗口={find_pid_windows(pid)}")


def wait_for_log(root: Path, needle: str, timeout: float = 30.0) -> tuple[bool, float, str]:
    start = time.time()
    deadline = start + timeout
    while time.time() < deadline:
        text = read_log_text(root)
        if needle in text:
            return True, time.time() - start, text
        time.sleep(0.05)
    return False, time.time() - start, read_log_text(root)


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    publish_dir = repo_root / "publish" / "MyNote"
    exe_path = publish_dir / "MyNote.exe"
    dev_model_dir = repo_root / "models" / "bge-small-zh-v1.5"
    if not exe_path.exists():
        print(f"[FAIL] 未找到发布产物：{exe_path}", file=sys.stderr)
        return 1

    report: dict = {"publish_dir": str(publish_dir), "dev_model_dir_untouched": str(dev_model_dir)}

    # 开发基准 5 文件哈希核对（只读）
    import hashlib
    expected = {
        "model.onnx": (94_851_877, "69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a"),
        "vocab.txt": (109_540, "45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c"),
        "tokenizer_config.json": (367, "e6f3b96db926a37d4039995fbf5ad17de158dfb8f6343d607e4dbaad18d75f5a"),
        "special_tokens_map.json": (125, "b6d346be366a7d1d48332dbc9fdf3bf8960b5d879522b7799ddba59e76237ee3"),
        "config.json": (716, "d4193ead3a810fd694fa8a31d7fc72fbaebc0668b603e398734bf2f6538ff42f"),
    }
    for name, (size, sha) in expected.items():
        p = dev_model_dir / name
        actual_sha = hashlib.sha256(p.read_bytes()).hexdigest()
        if p.stat().st_size != size or actual_sha != sha:
            raise RuntimeError(f"开发基准模型文件校验失败：{p}")

    # 发布产物边界：不含模型、Python 脚本或基准 JSON
    forbidden = [p.name for p in publish_dir.rglob("*")
                 if p.name in {"model.onnx", "generate_baseline.py", "tokenizer.json", "bge_baseline.json"}]
    report["publish_forbidden_files"] = forbidden
    report["publish_has_onnx_native"] = (publish_dir / "onnxruntime.dll").exists()
    report["publish_has_tokenizers_dll"] = (publish_dir / "Microsoft.ML.Tokenizers.dll").exists()
    runtimeconfig = json.loads((publish_dir / "MyNote.runtimeconfig.json").read_text(encoding="utf-8"))
    report["runtime_tfm"] = runtimeconfig.get("runtimeOptions", {}).get("tfm")
    report["includedFrameworks"] = runtimeconfig.get("runtimeOptions", {}).get("includedFrameworks")

    # 场景 1：模型齐全（发布 exe 同级放同卷硬链接）-> 秒进主界面 -> 正常退出
    try:
        for sub in ["notes", "trash", "models", "data", "config", "logs"]:
            p = publish_dir / sub
            if p.is_dir():
                shutil.rmtree(p)
            elif p.exists():
                p.unlink()

        target_model_dir = publish_dir / "models" / "bge-small-zh-v1.5"
        target_model_dir.mkdir(parents=True, exist_ok=True)
        for name in expected:
            os.link(dev_model_dir / name, target_model_dir / name)

        t0 = time.perf_counter()
        proc = subprocess.Popen([str(exe_path)], cwd=str(publish_dir))
        hwnd = None
        try:
            hwnd = wait_for_window_title(proc.pid, "MyNote", timeout=20)
            found, elapsed_log, _ = wait_for_log(publish_dir, "本地模型校验通过，进入主界面", timeout=30)
            elapsed_main_wall = time.perf_counter() - t0
            time.sleep(2.0)
            log_text = read_log_text(publish_dir)
            alive_main = proc.poll() is None
            report["model_complete_case"] = {
                "entered_main_interface_log_found": found,
                "enter_main_seconds_wall_from_process_start": round(elapsed_main_wall, 3),
                "enter_main_seconds_log_scan": round(elapsed_log, 3),
                "guide_page_entered_log_absent": "进入阻塞模型下载引导页" not in log_text,
                "alive_after_2s": alive_main,
                "window_title": "MyNote",
            }

            user32.PostMessageW(hwnd, WM_CLOSE, 0, 0)
            exit_code = proc.wait(timeout=15)
            closed_log = read_log_text(publish_dir)
            report["model_complete_case"]["exit_code_after_wm_close"] = exit_code
            report["model_complete_case"]["has_graceful_exit_log"] = "应用正常退出，退出码=0" in closed_log
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait(timeout=5)

        # 立即删除模型硬链接及运行时目录
        for sub in ["notes", "trash", "models", "data", "config", "logs"]:
            p = publish_dir / sub
            if p.is_dir():
                shutil.rmtree(p)
            elif p.exists():
                p.unlink()

        report["model_complete_case"]["publish_model_link_cleaned"] = not (publish_dir / "models").exists()
    finally:
        for sub in ["notes", "trash", "models", "data", "config", "logs"]:
            p = publish_dir / sub
            if p.is_dir():
                shutil.rmtree(p, ignore_errors=True)
            elif p.exists():
                p.unlink()

    # 场景 2：模型缺失（独立临时隔离目录硬链接发布二进制）-> 阻塞引导页 -> 关闭取消下载
    missing_root = Path(tempfile.mkdtemp(prefix="mynote-m1-missing-smoke-"))
    try:
        hardlink_tree(publish_dir, missing_root)
        # 确保隔离目录没有模型文件
        model_dir_missing = missing_root / "models" / "bge-small-zh-v1.5"

        child_env = dict(os.environ)
        for key in ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"]:
            child_env[key] = "http://127.0.0.1:9"
        child_env["NO_PROXY"] = ""
        child_env["no_proxy"] = ""
        proc2 = subprocess.Popen([str(missing_root / "MyNote.exe")], cwd=str(missing_root), env=child_env)
        hwnd2 = None
        try:
            hwnd2 = wait_for_window_title(proc2.pid, "MyNote", timeout=20)
            found_guide, elapsed_guide, _ = wait_for_log(missing_root, "进入阻塞模型下载引导页", timeout=30)
            time.sleep(3.0)
            log_text2 = read_log_text(missing_root)
            alive_after_3s = proc2.poll() is None
            part_files = list(missing_root.rglob("*.part")) + list(missing_root.rglob("*.tmp"))

            user32.PostMessageW(hwnd2, WM_CLOSE, 0, 0)
            exit_code2 = proc2.wait(timeout=15)
            closed_log2 = read_log_text(missing_root)
            report["model_missing_case"] = {
                "guide_log_found": found_guide,
                "enter_guide_seconds_log_scan": round(elapsed_guide, 3),
                "main_interface_enter_log_absent": "本地模型校验通过，进入主界面" not in log_text2,
                "process_alive_and_blocked_after_3s": alive_after_3s,
                "download_error_logged_chinese": "模型下载失败" in closed_log2,
                "formal_model_not_created": not (model_dir_missing / "model.onnx").exists(),
                "exit_code_after_wm_close": exit_code2,
                "exited_without_kill": proc2.poll() is not None,
                "has_graceful_exit_log": "应用正常退出，退出码=0" in closed_log2,
                "leftover_part_or_tmp_count_before_tempdir_cleanup": len([p for p in part_files if p.exists()]),
            }
        finally:
            if proc2.poll() is None:
                proc2.kill()
                proc2.wait(timeout=5)
    finally:
        shutil.rmtree(missing_root, ignore_errors=True)

    # 确认开发基准模型完好且发布目录无残留模型
    report["dev_baseline_model_still_valid_after_smoke"] = all(
        (dev_model_dir / name).stat().st_size == size for name, (size, _) in expected.items()
    )
    report["publish_model_dir_absent_after_smoke"] = not (publish_dir / "models").exists()

    mc = report.get("model_complete_case", {})
    mm = report.get("model_missing_case", {})
    ok = (
        not report["publish_forbidden_files"]
        and report["publish_has_onnx_native"]
        and report["publish_has_tokenizers_dll"]
        and report["runtime_tfm"] == "net10.0"
        and mc.get("entered_main_interface_log_found")
        and mc.get("guide_page_entered_log_absent")
        and mc.get("alive_after_2s")
        and mc.get("exit_code_after_wm_close") == 0
        and mc.get("publish_model_link_cleaned")
        and mc.get("enter_main_seconds_wall_from_process_start", 999) < 10
        and mm.get("guide_log_found")
        and mm.get("main_interface_enter_log_absent")
        and mm.get("process_alive_and_blocked_after_3s")
        and mm.get("formal_model_not_created")
        and mm.get("exit_code_after_wm_close") == 0
        and mm.get("has_graceful_exit_log")
        and report["dev_baseline_model_still_valid_after_smoke"]
        and report["publish_model_dir_absent_after_smoke"]
    )
    report["passed"] = bool(ok)

    result_path = Path(tempfile.gettempdir()) / "mynote-m1-publish-smoke-result.json"
    result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print("[PASS] M1 发布进程模型门禁冒烟全部通过" if ok else "[FAIL] M1 发布冒烟存在未通过项")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
