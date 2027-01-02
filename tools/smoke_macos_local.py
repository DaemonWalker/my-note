#!/usr/bin/env python3
from __future__ import annotations

import argparse
import fcntl
import http.server
import json
import os
import secrets
import shutil
import signal
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import time
import urllib.parse
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence, Tuple

TOOLS_DIR = Path(__file__).resolve().parent
REPO_ROOT = TOOLS_DIR.parent
if str(TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(TOOLS_DIR))

import package_macos_local as packager  # noqa: E402

PREFIX = "MY" + "NOTE_"
assert len(PREFIX) == 7 and list(PREFIX[:6]) == ['M', 'Y', 'N', 'O', 'T', 'E']
DATA_DIR_ENV = PREFIX + "DATA_DIR"
SCENARIO_ENV = PREFIX + "SMOKE_SCENARIO"
REPORT_ENV = PREFIX + "SMOKE_REPORT"
LLM_BASE_URL_ENV = PREFIX + "SMOKE_LLM_BASE_URL"
LLM_API_KEY_ENV = PREFIX + "SMOKE_LLM_API_KEY"
SILENT_ERRORS_ENV = PREFIX + "SMOKE_SILENT_ERRORS"
LOCK_FILE_NAME = "mynote.lock"

MODEL_FOLDER_NAME = "bge-small-zh-v1.5"
MODEL_FILES = (
    "model.onnx",
    "vocab.txt",
    "tokenizer_config.json",
    "special_tokens_map.json",
    "config.json",
)
LLM_TOKEN = "SMOKE_LLM_OK_2027"
LLM_STREAM_PIECES = ("SMOKE_", "LLM_OK", "_2027")
assert "".join(LLM_STREAM_PIECES) == LLM_TOKEN
BLACKHOLE_PROXY = "http://127.0.0.1:9"
MAIN_PATH_ENV = "/usr/bin:/bin:/usr/sbin:/sbin"
NEGATIVE_PATH_ENV = "/usr/bin:/bin"


class FakeLlmState:
    def __init__(self, fake_key: str) -> None:
        self.fake_key = fake_key
        self.lock = threading.Lock()
        self.paths: List[str] = []
        self.unexpected_paths: List[str] = []
        self.auth_flags: List[bool] = []
        self.stream_flags: List[bool] = []
        self.message_ok_flags: List[bool] = []

    @property
    def llm_requests(self) -> int:
        with self.lock:
            return len(self.auth_flags)

    @property
    def auth_ok(self) -> bool:
        with self.lock:
            return bool(self.auth_flags) and all(self.auth_flags)

    def record_chat(self, auth_ok: bool, stream: bool, messages_ok: bool) -> None:
        with self.lock:
            self.auth_flags.append(bool(auth_ok))
            self.stream_flags.append(bool(stream))
            self.message_ok_flags.append(bool(messages_ok))

    def snapshot(self) -> Dict[str, Any]:
        with self.lock:
            return {
                "llm_requests": len(self.auth_flags),
                "auth_ok": bool(self.auth_flags) and all(self.auth_flags),
                "unexpected_paths": list(self.unexpected_paths),
                "paths": list(self.paths),
                "stream_flags": list(self.stream_flags),
                "all_messages_nonempty": bool(self.message_ok_flags) and all(self.message_ok_flags),
            }


def make_llm_handler(state: FakeLlmState) -> type:
    class Handler(http.server.BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"

        def log_message(self, format: str, *args: Any) -> None:
            return

        def _send_json(self, status: int, payload: Dict[str, Any]) -> None:
            data = json.dumps(payload).encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", "application/json; charset=utf-8")
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Connection", "close")
            self.end_headers()
            self.close_connection = True
            self.wfile.write(data)
            self.wfile.flush()

        def do_GET(self) -> None:
            path = urllib.parse.urlsplit(self.path).path
            with state.lock:
                state.paths.append(self.path)
                state.unexpected_paths.append(path)
            self._send_json(404, {"error": {"message": "unexpected non-chat path"}})

        def do_POST(self) -> None:
            path = urllib.parse.urlsplit(self.path).path
            with state.lock:
                state.paths.append(self.path)

            if path.endswith("/chat/completions") or "/chat/completions" in path:
                try:
                    length = int(self.headers.get("Content-Length") or "0")
                    raw = self.rfile.read(max(0, length))
                    body = json.loads(raw.decode("utf-8"))
                except Exception:
                    self._send_json(400, {"error": {"message": "invalid json"}})
                    return

                auth_header = self.headers.get("Authorization") or ""
                expected_auth = "Bearer " + state.fake_key if state.fake_key else ""
                auth_ok = (auth_header == expected_auth) if expected_auth else True
                is_stream = body.get("stream") is True
                messages = body.get("messages")
                messages_ok = isinstance(messages, list) and len(messages) > 0
                state.record_chat(auth_ok, is_stream, messages_ok)

                try:
                    if is_stream:
                        self.send_response(200)
                        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
                        self.send_header("Cache-Control", "no-cache")
                        self.send_header("Connection", "close")
                        self.end_headers()
                        self.close_connection = True
                        self.wfile.write(b": ping\n\n")
                        self.wfile.flush()
                        for idx, piece in enumerate(LLM_STREAM_PIECES):
                            delta = {"content": piece}
                            if idx == 0:
                                delta["role"] = "assistant"
                            chunk = {
                                "id": "chatcmpl-smoke",
                                "object": "chat.completion.chunk",
                                "created": 1700000000,
                                "model": "mynote-smoke-model",
                                "choices": [{"index": 0, "delta": delta, "finish_reason": None}],
                            }
                            self.wfile.write(("data: " + json.dumps(chunk) + "\n\n").encode("utf-8"))
                            self.wfile.flush()
                            time.sleep(0.03)
                        final_chunk = {
                            "id": "chatcmpl-smoke",
                            "object": "chat.completion.chunk",
                            "created": 1700000000,
                            "model": "mynote-smoke-model",
                            "choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}],
                        }
                        self.wfile.write(("data: " + json.dumps(final_chunk) + "\n\n").encode("utf-8"))
                        self.wfile.write(b"data: [DONE]\n\n")
                        self.wfile.flush()
                    else:
                        self._send_json(
                            200,
                            {
                                "id": "chatcmpl-smoke",
                                "object": "chat.completion",
                                "created": 1700000000,
                                "model": "mynote-smoke-model",
                                "choices": [
                                    {
                                        "index": 0,
                                        "message": {"role": "assistant", "content": LLM_TOKEN},
                                        "finish_reason": "stop",
                                    }
                                ],
                                "usage": {"prompt_tokens": 10, "completion_tokens": 5, "total_tokens": 15},
                            },
                        )
                except (BrokenPipeError, ConnectionResetError, OSError):
                    self.close_connection = True
            else:
                with state.lock:
                    state.unexpected_paths.append(path)
                self._send_json(404, {"error": {"message": "unexpected non-chat path"}})

    return Handler


def start_llm_server(fake_key: str) -> Tuple[http.server.ThreadingHTTPServer, threading.Thread, int, FakeLlmState]:
    state = FakeLlmState(fake_key)
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), make_llm_handler(state))
    server.daemon_threads = True
    thread = threading.Thread(target=server.serve_forever, kwargs={"poll_interval": 0.05}, daemon=True)
    thread.start()
    port = int(server.server_address[1])
    return server, thread, port, state


def assert_port_closed(port: int) -> None:
    try:
        with socket.create_connection(("127.0.0.1", port), timeout=1.0):
            pass
    except OSError:
        return
    raise AssertionError("回环 LLM 服务端口 {} 在关闭后仍在监听".format(port))


def stop_llm_server(server: http.server.ThreadingHTTPServer, thread: threading.Thread) -> None:
    server.shutdown()
    server.server_close()
    thread.join(timeout=5.0)
    assert_port_closed(int(server.server_address[1]))


def prepare_models(data_root: Path, model_src_dir: Path) -> Path:
    missing = [name for name in MODEL_FILES if not (model_src_dir / name).is_file()]
    if missing:
        raise RuntimeError(
            "本地模型目录 {} 缺少文件：{}。请先将模型放入仓库 models/{}（冒烟脚本不联网下载）。".format(
                model_src_dir, ", ".join(missing), MODEL_FOLDER_NAME
            )
        )
    target_dir = data_root / "models" / MODEL_FOLDER_NAME
    target_dir.mkdir(parents=True, exist_ok=True)
    for name in MODEL_FILES:
        src = model_src_dir / name
        dst = target_dir / name
        try:
            os.link(str(src), str(dst))
        except OSError:
            shutil.copy2(str(src), str(dst))
    return target_dir


def build_isolated_env(data_root: Path, path_value: str = MAIN_PATH_ENV) -> Dict[str, str]:
    env = dict(os.environ)
    for k in ("DOTNET_ROOT", "DOTNET_ROOT_ARM64", "DOTNET_ROOT_X64", "DYLD_LIBRARY_PATH", "DYLD_INSERT_LIBRARIES"):
        env.pop(k, None)
    for k in (SCENARIO_ENV, REPORT_ENV, LLM_BASE_URL_ENV, LLM_API_KEY_ENV):
        env.pop(k, None)
    env["PATH"] = path_value
    resolved = Path(data_root).resolve()
    env[DATA_DIR_ENV] = str(resolved)
    for proxy_key in ("HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy"):
        env[proxy_key] = BLACKHOLE_PROXY
    env["NO_PROXY"] = ""
    env["no_proxy"] = ""
    return env


def run_child_process(
    exe_path: Path,
    env: Dict[str, str],
    cwd: Path,
    timeout: float,
    stdout_path: Path,
    stderr_path: Path,
) -> Tuple[int, float]:
    proc: Optional[subprocess.Popen] = None
    try:
        with open(str(stdout_path), "wb") as out_f, open(str(stderr_path), "wb") as err_f:
            proc = subprocess.Popen(
                [str(exe_path)],
                env=env,
                cwd=str(cwd),
                stdin=subprocess.DEVNULL,
                stdout=out_f,
                stderr=err_f,
                start_new_session=True,
            )
            start = time.monotonic()
            try:
                rc = proc.wait(timeout=timeout)
            except subprocess.TimeoutExpired:
                raise RuntimeError("子进程超时（{}s）：{}".format(timeout, exe_path)) from None
            elapsed = time.monotonic() - start
            return rc, elapsed
    finally:
        if proc is not None and proc.poll() is None:
            try:
                os.killpg(proc.pid, signal.SIGKILL)
            except (ProcessLookupError, PermissionError):
                pass
            try:
                proc.wait(timeout=10)
            except Exception:
                pass


def verify_codesign(app_path: Path) -> bool:
    p = subprocess.run(
        ["codesign", "--verify", "--deep", "--strict", "--verbose=2", str(app_path)],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        timeout=120,
    )
    return p.returncode == 0


def redact(text: str, fake_key: Optional[str]) -> str:
    if fake_key:
        text = text.replace(fake_key, "<REDACTED_KEY>")
    return text


def tail_text(path: Path, max_lines: int = 40, fake_key: Optional[str] = None) -> str:
    if not path.is_file():
        return "<文件不存在: {}>".format(path)
    text = path.read_text(encoding="utf-8", errors="replace")
    lines = text.splitlines()
    return redact("\n".join(lines[-max_lines:]), fake_key)


def run_negative_tests(run_app: Path, work_dir: Path, timeout: float = 20.0) -> Dict[str, int]:
    exe = run_app / "Contents" / "MacOS" / "MyNote"
    results: Dict[str, int] = {}

    neg_cases = [
        ("lock", "neg-lock", 4, 15.0),
        ("logs", "neg-logs", 3, timeout),
        ("config", "neg-config", 2, timeout),
    ]
    for kind, folder, expected_rc, case_timeout in neg_cases:
        root = (work_dir / folder).resolve()
        (root / "data").mkdir(parents=True, exist_ok=True)
        if kind == "logs":
            (root / "logs").write_text("blocked-by-file", encoding="utf-8")
        elif kind == "config":
            (root / "config").write_text("blocked-by-file", encoding="utf-8")

        if kind == "logs" and not (root / "logs").is_file():
            raise AssertionError("logs 负向测试前置条件未就位，拒绝启动可能进入模型下载的 GUI 进程")
        if kind == "config" and not (root / "config").is_file():
            raise AssertionError("config 负向测试前置条件未就位，拒绝启动可能进入模型下载的 GUI 进程")

        env = build_isolated_env(root, path_value=NEGATIVE_PATH_ENV)
        env[SILENT_ERRORS_ENV] = "1"
        out_log = work_dir / (folder + ".stdout.log")
        err_log = work_dir / (folder + ".stderr.log")
        lock_fd: Optional[int] = None
        start = time.monotonic()
        try:
            if kind == "lock":
                lock_path = root / "data" / LOCK_FILE_NAME
                lock_fd = os.open(str(lock_path), os.O_CREAT | os.O_RDWR, 0o600)
                fcntl.flock(lock_fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
            rc, elapsed = run_child_process(exe, env, work_dir, case_timeout, out_log, err_log)
            if rc != expected_rc:
                raise AssertionError(
                    "负向场景 {} 退出码不符：期望 {}，实际 {}（耗时 {:.2f}s）\nstderr:\n{}\nstdout:\n{}".format(
                        kind, expected_rc, rc, elapsed, tail_text(err_log), tail_text(out_log)
                    )
                )
            if kind == "lock" and elapsed > 15.0:
                raise AssertionError("锁冲突退出耗时 {:.2f}s 超过 15s".format(elapsed))
        finally:
            if lock_fd is not None:
                try:
                    fcntl.flock(lock_fd, fcntl.LOCK_UN)
                except OSError:
                    pass
                os.close(lock_fd)

        if kind == "lock" and not (root / "data" / LOCK_FILE_NAME).is_file():
            raise AssertionError("释放 flock 后锁文件 mynote.lock 不应被删除")

        results[kind] = rc
        print("PASS 负向测试：{} 退出码 {}（耗时 {:.2f}s）".format(kind, rc, time.monotonic() - start), flush=True)

    return {
        "lock_exit_code": results["lock"],
        "log_collision_exit_code": results["logs"],
        "config_collision_exit_code": results["config"],
    }


def run_main_scenario(
    run_app: Path,
    clean_app: Path,
    work_dir: Path,
    timeout: float,
    fake_key: str,
    model_src_dir: Path,
) -> Dict[str, Any]:
    data_main = (work_dir / "data-main").resolve()
    data_main.mkdir(parents=True, exist_ok=True)
    prepare_models(data_main, model_src_dir)

    report_path = (work_dir / "smoke-report.json").resolve()
    stdout_path = work_dir / "main.stdout.log"
    stderr_path = work_dir / "main.stderr.log"

    server, thread, port, state = start_llm_server(fake_key)
    problems: List[str] = []
    report: Dict[str, Any] = {}
    main_rc = -1
    llm_snapshot: Dict[str, Any] = {}
    port_closed_ok = False

    try:
        env = build_isolated_env(data_main, path_value=MAIN_PATH_ENV)
        env[SCENARIO_ENV] = "all"
        env[REPORT_ENV] = str(report_path)
        env[LLM_BASE_URL_ENV] = "http://127.0.0.1:{}/v1".format(port)
        env[LLM_API_KEY_ENV] = fake_key
        env[SILENT_ERRORS_ENV] = "1"

        exe = run_app / "Contents" / "MacOS" / "MyNote"
        main_rc, elapsed = run_child_process(exe, env, work_dir, timeout, stdout_path, stderr_path)
        time.sleep(0.5)
        llm_snapshot = state.snapshot()
    except Exception as exc:
        problems.append("主场景进程执行异常：{}".format(exc))
    finally:
        try:
            stop_llm_server(server, thread)
            port_closed_ok = True
        except Exception as exc:
            problems.append("LLM 回环端口回收断言失败：{}".format(exc))

    try:
        llm_snapshot = llm_snapshot or state.snapshot()
        if main_rc != 0:
            problems.append("主场景退出码期望 0，实际 {}".format(main_rc))
        if not report_path.is_file():
            problems.append("冒烟报告不存在：{}".format(report_path))
        else:
            try:
                report = json.loads(report_path.read_text(encoding="utf-8"))
            except Exception as exc:
                problems.append("冒烟报告 JSON 解析失败：{}".format(exc))

        if report:
            if report.get("passed") is not True:
                problems.append("report.passed 非 True：{!r}".format(report.get("passed")))
            if report.get("failures") != []:
                problems.append("report.failures 非空：{}".format(json.dumps(report.get("failures"), ensure_ascii=False)[:2000]))
            assertions = report.get("assertions")
            if not isinstance(assertions, list) or not assertions:
                problems.append("report.assertions 为空或非数组")
            elif not all(isinstance(a, dict) and a.get("passed") is True for a in assertions):
                failed_names = [str(a.get("name")) for a in assertions if not isinstance(a, dict) or a.get("passed") is not True]
                problems.append("以下断言未通过：{}".format(", ".join(failed_names[:30])))
            for flag in ("previewImageLoaded", "previewBridgeRoundTrip", "llmCompleted"):
                if report.get(flag) is not True:
                    problems.append("report.{} 非 True".format(flag))

            data_root_actual = report.get("dataRoot")
            if not isinstance(data_root_actual, str) or os.path.realpath(data_root_actual) != str(data_main.resolve()):
                problems.append("report.dataRoot 不匹配：{} != {}".format(data_root_actual, data_main.resolve()))

            run_macos_real = os.path.realpath(str(run_app / "Contents" / "MacOS"))
            for key in ("baseDirectory", "runtimeDirectory", "loadedOnnxRuntimePath"):
                val = report.get(key)
                inside = False
                if isinstance(val, str) and val:
                    try:
                        inside = os.path.commonpath([os.path.realpath(val), run_macos_real]) == run_macos_real
                    except ValueError:
                        inside = False
                if not inside:
                    problems.append("report.{} 不在运行副本 Contents/MacOS 下：{}".format(key, val))

            onnx_path = report.get("loadedOnnxRuntimePath")
            if not isinstance(onnx_path, str) or Path(onnx_path).name != "libonnxruntime.dylib":
                problems.append("loadedOnnxRuntimePath 文件名不是 libonnxruntime.dylib：{}".format(onnx_path))

            for origin_key in ("previewOrigin", "previewBaseUrl", "previewUrl"):
                origin = report.get(origin_key)
                if isinstance(origin, str) and origin.startswith("http://"):
                    try:
                        parsed = urllib.parse.urlsplit(origin)
                        p_port = parsed.port
                        if parsed.hostname in ("127.0.0.1", "localhost") and p_port:
                            try:
                                with socket.create_connection(("127.0.0.1", p_port), timeout=1.0):
                                    problems.append("预览回环端口 {} 在退出后仍在监听".format(p_port))
                            except OSError:
                                pass
                    except ValueError:
                        pass

        if llm_snapshot.get("llm_requests", 0) < 1:
            problems.append("LLM 桩未收到聊天请求")
        if not llm_snapshot.get("auth_ok"):
            problems.append("LLM 桩 Authorization 头校验未通过")
        if llm_snapshot.get("unexpected_paths"):
            problems.append("LLM 桩收到非聊天路径请求：{}".format(llm_snapshot.get("unexpected_paths")))
        if llm_snapshot.get("llm_requests", 0) >= 1 and not llm_snapshot.get("all_messages_nonempty"):
            problems.append("LLM 请求 messages 为空")

        settings_path = data_main / "config" / "settings.json"
        if not settings_path.is_file():
            problems.append("settings.json 未生成：{}".format(settings_path))
        else:
            mode_low = settings_path.stat().st_mode & 0o777
            if mode_low != 0o600:
                problems.append("settings.json 权限不是 0o600：{:o}".format(mode_low))

        secret_sources = [report_path, stdout_path, stderr_path] + sorted(data_main.rglob("*.log"))
        for src in secret_sources:
            if src.is_file():
                content = src.read_text(encoding="utf-8", errors="replace")
                if fake_key in content:
                    problems.append("检测到假 Key 未脱敏泄露于文件：{}".format(src))

        clean_sig_ok = verify_codesign(clean_app)
        run_sig_ok = verify_codesign(run_app)
        if not clean_sig_ok:
            problems.append("原始干净 .app 在冒烟后 codesign 验签失败")
        if not run_sig_ok:
            problems.append("运行副本 run.app 在冒烟后 codesign 验签失败")

        if problems:
            diag_parts = ["主场景验收失败（{} 项）：\n  - {}".format(len(problems), "\n  - ".join(problems))]
            if stdout_path.is_file():
                diag_parts.append("--- App stdout 末尾 ---\n" + tail_text(stdout_path, 60, fake_key))
            if stderr_path.is_file():
                diag_parts.append("--- App stderr 末尾 ---\n" + tail_text(stderr_path, 60, fake_key))
            if report and report.get("failures"):
                diag_parts.append("--- report.failures ---\n" + redact(json.dumps(report["failures"], ensure_ascii=False, indent=2), fake_key))
            raise AssertionError("\n".join(diag_parts))

        print("PASS 主场景 all：退出码 0，断言 {} 项，LLM 请求 {} 次，运行前后 codesign 验签通过".format(
            len(report.get("assertions", [])), llm_snapshot.get("llm_requests", 0)
        ), flush=True)
        return {
            "main_exit_code": main_rc,
            "assertions_count": len(report.get("assertions", [])),
            "llm_requests": llm_snapshot.get("llm_requests", 0),
            "codesign_before_and_after_run": True,
            "preview_port_released": port_closed_ok,
        }
    except Exception as exc:
        raise AssertionError(redact(str(exc), fake_key)) from None


def build_clean_app_to(work_dir: Path, configuration: str = "Release") -> Path:
    out_app = (work_dir / "built" / "MyNote.app").resolve()
    script = TOOLS_DIR / "package_macos_local.py"
    p = subprocess.run(
        [sys.executable, str(script), "--output", str(out_app), "--configuration", configuration],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        timeout=900,
    )
    if p.returncode != 0:
        tail = "\n".join((p.stdout + "\n" + p.stderr).splitlines()[-80:])
        raise SystemExit("自动调用打包脚本失败（退出码 {}）：\n{}".format(p.returncode, tail))
    return out_app


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="macOS .app 进程级隔离冒烟测试")
    parser.add_argument("--app", type=Path, default=None, help="已构建的 MyNote.app；不传则自动干净打包到临时目录")
    parser.add_argument("--timeout", type=float, default=180.0, help="主场景超时秒数（默认 180）")
    parser.add_argument("--negative-timeout", type=float, default=20.0, help="负向测试超时秒数（默认 20，锁冲突固定 15s 上限）")
    parser.add_argument("--keep-work", action="store_true", help="结束后保留临时工作目录（失败排错用）")
    parser.add_argument("--model-dir", type=Path, default=REPO_ROOT / "models" / MODEL_FOLDER_NAME)
    parser.add_argument("--negative-only", action="store_true", help="仅运行三项负向退出测试（开发自检用）")
    args = parser.parse_args(argv)

    work_dir = Path(tempfile.mkdtemp(prefix="mynote-mac-smoke-")).resolve()
    fake_key = "sk-smoke-" + secrets.token_hex(16)

    try:
        src_app = args.app.expanduser().resolve() if args.app else build_clean_app_to(work_dir)
        exe_rel = Path("Contents") / "MacOS" / "MyNote"
        if not (src_app / exe_rel).is_file():
            raise RuntimeError("指定的 .app 缺少可执行文件：{}".format(src_app / exe_rel))

        run_app = (work_dir / "run.app").resolve()
        packager.copy_bundle_app(src_app, run_app)

        if not verify_codesign(src_app) or not verify_codesign(run_app):
            raise RuntimeError("测试前 codesign 验签失败（原包或运行副本）。")

        neg_results = run_negative_tests(run_app, work_dir, timeout=args.negative_timeout)
        if args.negative_only:
            summary = {
                "app_path": str(src_app),
                "codesign_before_and_after_run": verify_codesign(src_app) and verify_codesign(run_app),
                "passed": True,
            }
            summary.update(neg_results)
            if not summary["codesign_before_and_after_run"]:
                raise AssertionError("负向测试后 codesign 验签失败")
        else:
            main_info = run_main_scenario(
                run_app=run_app,
                clean_app=src_app,
                work_dir=work_dir,
                timeout=args.timeout,
                fake_key=fake_key,
                model_src_dir=args.model_dir.expanduser().resolve(),
            )
            summary = {"app_path": str(src_app), "passed": True}
            summary.update(main_info)
            summary.update(neg_results)
            summary.pop("preview_port_released", None)
            if not (verify_codesign(src_app) and verify_codesign(run_app)):
                raise AssertionError("冒烟结束后 codesign 验签失败")

        if not args.keep_work:
            shutil.rmtree(str(work_dir), ignore_errors=True)
        else:
            print("保留临时工作目录：{}".format(work_dir))
        print("全部冒烟场景 PASS。")
        print(json.dumps(summary, ensure_ascii=False, sort_keys=True))
        return 0
    except SystemExit as exc:
        if exc.code:
            print("冒烟测试失败：{}".format(redact(str(exc.code), fake_key)), file=sys.stderr)
        if args.keep_work:
            print("保留临时工作目录：{}".format(work_dir), file=sys.stderr)
        else:
            shutil.rmtree(str(work_dir), ignore_errors=True)
        return exc.code if isinstance(exc.code, int) else 1
    except Exception as exc:
        msg = redact(str(exc), fake_key)
        print("冒烟测试失败：\n{}".format(msg), file=sys.stderr)
        if args.keep_work:
            print("保留临时工作目录：{}".format(work_dir), file=sys.stderr)
        else:
            shutil.rmtree(str(work_dir), ignore_errors=True)
        return 1


if __name__ == "__main__":
    sys.exit(main())
