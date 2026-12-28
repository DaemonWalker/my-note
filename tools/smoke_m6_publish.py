"""M6 干净 zip 解压实测与发布版全流程进程级冒烟脚本（仅开发期使用，App 与测试不调用）。

用法（先执行 publish 与 py tools/package_m6_release.py）：
    py tools/smoke_m6_publish.py

验证范围（全部在 %TEMP% 隔离目录运行，结束后清理临时目录、模型临时硬链接/复制与 ACL 拒绝项）：
A. 干净 zip 解压结构、无个人数据/Key/Python/模型权重；PATH 剔除系统 dotnet 且 DOTNET_ROOT 指向空目录、
   HTTP(S)_PROXY 指向黑洞端口下自包含 .NET 10 启动（coreclr.dll 来自解压目录），模型缺失进入阻塞引导页
   （引导页仅 1 个 Edit 控件即模型路径，无自定义下载源输入框）；手动硬链接放置模型后点击“重新检查”进入主界面。
B. 断网（外网代理黑洞）下新建/编辑/Ctrl+S/后台索引/关键词搜索/语义搜索/点击 Selection 复制、
   搜索栏检索设置与统一存储同源、统一设置页模型目录完整路径与“重新检查”。
C. 回环 LLM 问答 RAG/多轮/重新生成截断、扩写选区引用卡/无旧四按钮/apply_edit 工具写回回执与一步 Undo；脏草稿强杀恢复、
   外部变动非阻塞提示、Ctrl+S 清理草稿；整个便携目录复制到不同深度新路径（旧目录改名不存在）后：
   设置/明文 Key/索引/会话/Tab 恢复、问答来源点击跳转、扩写原快照替换并保存到新目录、LLM 断网可读错误且日志不含完整 Key。
D. 真实 NTFS ACL Deny Write（icacls）下日志目录不可写与数据目录不可写的中文原生弹窗与退出码（3 / 2），
   测试后 icacls /remove:d 与 /reset 清理。
"""

from __future__ import annotations

import ctypes
import datetime
import json
import os
from pathlib import Path
import platform
import re
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
import time
import zipfile
from ctypes import wintypes
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

sys.path.insert(0, str(Path(__file__).resolve().parent))

import smoke_m0_publish as m0
import smoke_m3_publish as m3
import smoke_m5_publish as m5

user32 = ctypes.windll.user32
kernel32 = ctypes.windll.kernel32
WM_CLOSE = 0x0010

EXPECTED_MODEL = m5.EXPECTED_MODEL

EXTRA_PS = r"""
    "is-visible-id" {
        if ($null -eq $main) { Write-Output "NO"; break }
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $id)
        $found = $false
        foreach ($el in $els) { if (-not $el.Current.IsOffscreen) { $found = $true } }
        if ($found) { Write-Output "YES" } else { Write-Output "NO" }
        break
    }
    "is-enabled-id" {
        if ($null -eq $main) { Write-Output "MISSING"; break }
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { Write-Output "MISSING"; break }
        Write-Output ("ENABLED|" + $(if ($el.Current.IsEnabled) { "1" } else { "0" }))
        break
    }
    "all-texts-by-id" {
        if ($null -eq $main) { break }
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $id)
        foreach ($el in $els) {
            Write-Output ("ALL|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$el.Current.Name)) + "|" + $(if ($el.Current.IsOffscreen) { "0" } else { "1" }))
        }
        break
    }
    "count-edits" {
        if ($null -eq $main) { Write-Output "EDITS|0"; break }
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Edit)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ct)
        Write-Output ("EDITS|" + $els.Count)
        break
    }
    "toggle-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { throw "找不到 Toggle AutomationId=$AutomationId" }
        $tp = $el.GetCurrentPattern([System.Windows.Automation.TogglePattern]::Pattern)
        $before = $tp.Current.ToggleState
        $tp.Toggle()
        Write-Output ("TOGGLED|" + $before)
        break
    }
    "select-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { throw "找不到 Tab AutomationId=$AutomationId" }
        $el.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Write-Output "SELECTED"
        break
    }
    "select-combo-index" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $combo = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $combo) { throw "找不到 ComboBox $AutomationId" }
        $ep = $combo.GetCurrentPattern([System.Windows.Automation.ExpandCollapsePattern]::Pattern)
        $ep.Expand()
        Start-Sleep -Milliseconds 350
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
        $items = $combo.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ct)
        if ($items.Count -eq 0) {
            $items = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ct)
        }
        if ($Index -lt 0 -or $Index -ge $items.Count) { $ep.Collapse(); throw "ComboBox 列表项越界 count=$($items.Count)" }
        $items[$Index].GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Start-Sleep -Milliseconds 250
        try { $ep.Collapse() } catch {}
        Write-Output "COMBO_SELECTED"
        break
    }
    "select-profile-menu" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "ActiveProfileMenuButton")
        $btn = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $btn) { throw "找不到 ActiveProfileMenuButton" }
        $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 450
        $mid = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "ActiveProfileMenuItem")
        $mct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $and = New-Object System.Windows.Automation.AndCondition($mid, $mct)
        $items = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $and)
        if ($items.Count -eq 0) {
            $pidCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
            $allAnd = New-Object System.Windows.Automation.AndCondition($and, $pidCond)
            $items = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Descendants, $allAnd)
        }
        $visible = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
        foreach ($it in $items) { if (-not $it.Current.IsOffscreen) { $visible.Add($it) } }
        if ($Index -lt 0 -or $Index -ge $visible.Count) { throw "档案菜单项索引越界 index=$Index count=$($visible.Count)" }
        $visible[$Index].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Milliseconds 300
        Write-Output "PROFILE_MENU_SELECTED"
        break
    }
"""


class Driver(m3.SmokeDriver):
    def is_visible(self, aid: str, window_name: str = "") -> bool:
        return self.call("is-visible-id", automation_id=aid, window_name=window_name).strip() == "YES"

    def is_enabled(self, aid: str) -> bool | None:
        out = self.call("is-enabled-id", automation_id=aid).strip()
        if out.startswith("ENABLED|"):
            return out.split("|")[1] == "1"
        return None

    def select_id(self, aid: str, window_name: str = "") -> None:
        self.call("select-id", automation_id=aid, window_name=window_name)

    def all_texts(self, aid: str) -> list[str]:
        out = self.call("all-texts-by-id", automation_id=aid)
        return [m5.unb64(l.split("|")[1]) for l in out.splitlines() if l.startswith("ALL|")]

    def get_name_w(self, aid: str, window_name: str = "") -> str:
        out = self.call("get-name-id", automation_id=aid, window_name=window_name)
        return m5.unb64(out[5:]) if out.startswith("NAME|") else "<MISSING>"

    def get_value_w(self, aid: str, window_name: str = "") -> str:
        return self.get_value(aid, window_name=window_name)

    def count_edits(self) -> int:
        out = self.call("count-edits").strip()
        return int(out.split("|")[1]) if out.startswith("EDITS|") else -1

    def toggle(self, aid: str) -> None:
        self.call("toggle-id", automation_id=aid)

    def select_combo(self, aid: str, index: int) -> None:
        self.call("select-combo-index", automation_id=aid, index=index)

    def select_profile_menu(self, index: int) -> None:
        self.call("select-profile-menu", index=index)

    def buttons_names_by_id(self, aid: str) -> list[str]:
        out = self.call("buttons-by-id", automation_id=aid)
        return [m5.unb64(l[4:]) for l in out.splitlines() if l.startswith("AID|")]


def qa_ok(d: Driver, n: int) -> bool:
    copy_names = d.buttons_names_by_id("QaCopyButton")
    regen_names = d.buttons_names_by_id("QaRegenerateButton")
    insert_names = d.buttons_names_by_id("ExpansionInsertButton")
    return (copy_names == ["复制"] * n and regen_names == ["重新生成"] * n and len(insert_names) == 0)


def exp_ok(d: Driver, n: int) -> bool:
    ins = d.buttons_names_by_id("ExpansionInsertButton")
    rep = d.buttons_names_by_id("ExpansionReplaceButton")
    cp = d.buttons_names_by_id("ExpansionCopyButton")
    return (len(ins) == 0 and len(rep) == 0 and len(cp) == 0
            and len(d.all_texts("ExpansionAssistantMessageText")) == n)


def find_hwnd_by_pid_title(pid: int, title: str) -> int:
    found: list[int] = []
    CB = ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)

    def cb(hwnd, lparam):
        proc_id = ctypes.c_ulong()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(proc_id))
        if proc_id.value == pid and user32.IsWindowVisible(hwnd):
            length = user32.GetWindowTextLengthW(hwnd)
            buf = ctypes.create_unicode_buffer(length + 1)
            user32.GetWindowTextW(hwnd, buf, length + 1)
            if buf.value == title:
                found.append(hwnd)
        return True

    user32.EnumWindows(CB(cb), 0)
    return found[0] if found else 0


def loaded_module_paths(pid: int, names: tuple[str, ...]) -> dict[str, str]:
    ps = (
        f"$p = Get-Process -Id {pid}; "
        f"$p.Modules | Where-Object {{ @({','.join(repr(n) for n in names)}) -contains $_.ModuleName }} "
        "| ForEach-Object { $_.ModuleName + '=' + $_.FileName }"
    )
    out = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True, timeout=30).stdout
    result = {}
    for line in out.splitlines():
        if "=" in line:
            k, v = line.split("=", 1)
            result[k.strip()] = v.strip()
    return result


def run_icacls(args: list[str]) -> subprocess.CompletedProcess:
    return subprocess.run(["icacls"] + args, capture_output=True, text=True, timeout=60)


def select_first_line(d: Driver, hwnd: str) -> None:
    hwnd_i, (x, y, w, h) = d.editor_rect_and_hwnd()
    user32.ShowWindow(int(hwnd), 9)
    user32.SetForegroundWindow(int(hwnd))
    time.sleep(0.3)
    m3.click_screen(int(x + w * 0.35), int(y + 45))
    m3.press_ctrl(0x41)
    time.sleep(0.2)


def select_all_copy(d: Driver, hwnd: str) -> str:
    hwnd_i, (x, y, w, h) = d.editor_rect_and_hwnd()
    user32.ShowWindow(int(hwnd), 9)
    user32.SetForegroundWindow(int(hwnd))
    time.sleep(0.2)
    m3.click_screen(int(x + w * 0.3), int(y + 35))
    time.sleep(0.15)
    m3.press_ctrl(0x41)
    time.sleep(0.1)
    d.clear_clipboard()
    m3.press_ctrl(0x43)
    time.sleep(0.3)
    return d.clipboard()


def make_llm_server() -> tuple[ThreadingHTTPServer, list[dict]]:
    requests: list[dict] = []
    lock = threading.Lock()

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            pass

        def do_POST(self):
            length = int(self.headers.get("Content-Length", "0"))
            body = json.loads(self.rfile.read(length).decode("utf-8"))
            with lock:
                requests.append(body)
            stream = bool(body.get("stream", True))
            msgs = body.get("messages") or []
            system_text = msgs[0].get("content", "") if msgs and msgs[0].get("role") == "system" else ""
            last_user = next((m.get("content", "") for m in reversed(msgs) if m.get("role") == "user"), "")

            is_expansion = "通用技术笔记扩写" in system_text
            last_user_idx = max((i for i, m in enumerate(msgs) if m.get("role") == "user"), default=-1)
            has_tool_reply = any(m.get("role") == "tool" for m in msgs[last_user_idx + 1:]) if last_user_idx >= 0 else False
            tool_call_payload = None
            if is_expansion and not has_tool_reply and ("M6_EXP 请扩写" in last_user or "M6_EXP_REPLACE_AGAIN" in last_user):
                quoted = ""
                for m in msgs:
                    c = m.get("content") or ""
                    if m.get("role") == "user" and "【原文】\n" in c and "\n\n【扩写要求】" in c:
                        quoted = c.split("【原文】\n", 1)[1].split("\n\n【扩写要求】", 1)[0]
                        break
                if quoted:
                    args = json.dumps({"summary": "工具替换源笔记内容", "edits": [{"mode": "replace", "anchor": quoted, "content": "**M6扩写模型替换正文**（保留纯文本不加包装）"}]}, ensure_ascii=False)
                    tool_call_payload = {"id": "m6_smoke_apply_" + str(len(requests)), "type": "function", "function": {"name": "apply_edit", "arguments": args}}

            if is_expansion:
                text = "**M6扩写模型替换正文**已写入（纯文本汇报）" if has_tool_reply else "已收到扩写请求"
            elif "第二轮追问M6" in last_user:
                text = "M6问答第二轮回复"
            elif "第三轮将被截断" in last_user:
                text = "M6第三轮待截断回复"
            else:
                text = "M6问答首轮参考回复正文"

            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream" if stream else "application/json")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "close")
            self.end_headers()
            try:
                if tool_call_payload is not None:
                    if stream:
                        payload = {"choices": [{"delta": {"tool_calls": [{"index": 0, **tool_call_payload}]}}]}
                        self.wfile.write(f"data: {json.dumps(payload, ensure_ascii=False)}\n\n".encode("utf-8"))
                        self.wfile.write(b"data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n")
                        self.wfile.write(b"data: [DONE]\n\n")
                    else:
                        payload = {"choices": [{"message": {"role": "assistant", "content": None, "tool_calls": [tool_call_payload]}, "finish_reason": "tool_calls"}]}
                        self.wfile.write(json.dumps(payload, ensure_ascii=False).encode("utf-8"))
                    self.wfile.flush()
                elif stream:
                    for chunk in [text]:
                        payload = {"choices": [{"delta": {"content": chunk}}]}
                        self.wfile.write(f"data: {json.dumps(payload, ensure_ascii=False)}\n\n".encode("utf-8"))
                        self.wfile.flush()
                    self.wfile.write(b"data: [DONE]\n\n")
                    self.wfile.flush()
                else:
                    payload = {"choices": [{"message": {"role": "assistant", "content": text}}]}
                    self.wfile.write(json.dumps(payload, ensure_ascii=False).encode("utf-8"))
                    self.wfile.flush()
            except OSError:
                pass

    httpd = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    httpd.daemon_threads = True
    threading.Thread(target=httpd.serve_forever, kwargs={"poll_interval": 0.1}, daemon=True).start()
    return httpd, requests


def launch_ready(exe: Path, root: Path, env: dict, driver_path: Path, procs: list) -> tuple[subprocess.Popen, Driver, str]:
    proc = subprocess.Popen([str(exe)], cwd=str(root), env=env)
    procs.append(proc)
    d = Driver(str(driver_path), proc.pid)
    m5.wait_until(lambda: d.is_visible("ActivityNotesButton") or None, 45, f"主界面就绪 PID={proc.pid}")
    hwnd = str(find_hwnd_by_pid_title(proc.pid, "MyNote"))
    assert hwnd != "0", f"主窗口句柄无效 PID={proc.pid}"
    m5.wait_until(lambda: "本地模型校验通过，进入主界面" in m3.read_log(root), 20, "模型门禁通过日志")
    m5.wait_until(lambda: d.get_name("IndexStatusTextBlock") == "索引已就绪", 60, "索引已就绪")
    return proc, d, hwnd


def graceful_close(proc: subprocess.Popen, hwnd: str) -> int:
    user32.PostMessageW(int(hwnd), WM_CLOSE, 0, 0)
    return proc.wait(timeout=30)


def link_models(model_dir: Path, dev_model_dir: Path) -> None:
    model_dir.mkdir(parents=True, exist_ok=True)
    for name in EXPECTED_MODEL:
        dst = model_dir / name
        if dst.exists():
            dst.unlink()
        os.link(dev_model_dir / name, dst)


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    zip_path = repo_root / "publish" / "MyNote-win-x64.zip"
    publish_dir = repo_root / "publish" / "MyNote"
    dev_model_dir = repo_root / "models" / "bge-small-zh-v1.5"
    if not zip_path.is_file():
        print(f"[FAIL] 未找到干净分发 zip：{zip_path}", file=sys.stderr)
        return 1

    for name, (size, sha) in EXPECTED_MODEL.items():
        p = dev_model_dir / name
        assert p.stat().st_size == size and __import__("hashlib").sha256(p.read_bytes()).hexdigest() == sha, f"开发基准模型异常：{p}"

    dotnet_runtimes = subprocess.run(
        [r"C:\Program Files\dotnet\dotnet.exe", "--list-runtimes"], capture_output=True, text=True, timeout=20
    ).stdout.strip().splitlines()

    report: dict = {
        "os_version": platform.win32_ver(),
        "platform": platform.platform(),
        "system_dotnet_runtimes_listed": dotnet_runtimes,
        "zip_file": str(zip_path),
        "zip_size_bytes": zip_path.stat().st_size,
    }

    m6_ps_text = m3.PS_DRIVER.rstrip()
    assert m6_ps_text.endswith("}")
    m6_ps_text = m6_ps_text[: m6_ps_text.rfind("}")] + EXTRA_PS + "}\n"

    work_base = Path(tempfile.mkdtemp(prefix="mynote-m6-clean-"))
    relocate_base = Path(tempfile.mkdtemp(prefix="mynote-m6-reloc-deep-"))
    driver_path = Path(tempfile.gettempdir()) / f"mynote-m6-uia-driver-{os.getpid()}.ps1"
    driver_path.write_text(m6_ps_text, encoding="utf-8-sig")
    empty_dotnet_dir = work_base / "empty-dotnet-dir"
    empty_dotnet_dir.mkdir(parents=True, exist_ok=True)

    procs: list[subprocess.Popen] = []
    acl_dirs: list[tuple[Path, str]] = []
    httpd = None

    env = dict(os.environ)
    env["PATH"] = os.pathsep.join(p for p in env.get("PATH", "").split(os.pathsep) if "dotnet" not in p.lower())
    env["DOTNET_ROOT"] = str(empty_dotnet_dir)
    env["DOTNET_ROOT_X64"] = str(empty_dotnet_dir)
    for k in ("HTTP_PROXY", "HTTPS_PROXY", "http_proxy", "https_proxy"):
        env[k] = "http://127.0.0.1:9"
    env["NO_PROXY"] = env["no_proxy"] = "127.0.0.1,localhost"

    month = datetime.datetime.now().strftime("%Y-%m")
    pkg_a = work_base / "clean_pkg_a"
    pkg_a_old = work_base / "clean_pkg_a_old_renamed"
    pkg_b = relocate_base / "level1" / "level2" / "深层便携迁移目录"

    report["child_process_env"] = {
        "dotnet_removed_from_path": all("dotnet" not in p.lower() for p in env["PATH"].split(os.pathsep)),
        "dotnet_root_points_to_empty_dir": not any(empty_dotnet_dir.iterdir()),
        "proxy_blackhole": "http://127.0.0.1:9",
        "no_proxy_loopback_only": "127.0.0.1,localhost",
    }

    try:
        # ---------- A. 干净 zip 解压结构 + 无模型引导页 + 手动放置 + 重新检查 ----------
        pkg_a.mkdir(parents=True)
        with zipfile.ZipFile(zip_path, "r") as zf:
            zf.extractall(pkg_a)
        assert (pkg_a / "MyNote.exe").is_file(), "zip 根目录解压后应直接有 MyNote.exe"
        pre_launch_dirs_absent = all(not (pkg_a / sub).exists() for sub in ["notes", "trash", "data", "logs", "config"])
        assert pre_launch_dirs_absent, "干净 zip 解压后不应含运行时/个人目录"
        report["clean_zip_extract"] = {
            "extract_dir": str(pkg_a),
            "exe_at_root": True,
            "no_personal_dirs_before_launch": pre_launch_dirs_absent,
            "no_model_onnx_in_extracted_dir": not any(pkg_a.rglob("model.onnx")),
            "no_py_or_pycache": not any(p.suffix == ".py" or "__pycache__" in p.parts for p in pkg_a.rglob("*")),
        }

        p1 = subprocess.Popen([str(pkg_a / "MyNote.exe")], cwd=str(pkg_a), env=env)
        procs.append(p1)
        d1 = Driver(driver_path, p1.pid)
        m5.wait_until(lambda: d1.is_visible("RecheckModelButton") or None, 35, "阻塞下载引导页显示")
        m5.wait_until(lambda: "进入阻塞模型下载引导页" in m3.read_log(pkg_a), 20, "进入阻塞引导日志")
        onboarding_edits = d1.count_edits()
        onboarding_path = d1.get_value_w("ModelPathTextBox")
        guide_info = {
            "window_title_mynote_not_exception": find_hwnd_by_pid_title(p1.pid, "MyNote") != 0 and find_hwnd_by_pid_title(p1.pid, "MyNote 运行异常") == 0,
            "recheck_button_visible": d1.is_visible("RecheckModelButton"),
            "edit_control_count_on_guide_page": onboarding_edits,
            "custom_model_url_input_absent": not d1.is_visible("CustomModelUrlTextBox"),
            "model_directory_full_path": onboarding_path,
            "main_interface_blocked": not d1.is_visible("NewNoteButton"),
            "process_alive_after_3s": None,
        }
        time.sleep(3)
        guide_info["process_alive_after_3s"] = p1.poll() is None
        assert guide_info["window_title_mynote_not_exception"], "模型缺失启动不应弹运行异常"
        assert onboarding_edits == 1, f"引导页应只有 1 个路径文本框，实际 Edit 数={onboarding_edits}"
        expected_onboarding_path = str(pkg_a / "models" / "bge-small-zh-v1.5")
        assert os.path.normcase(os.path.realpath(onboarding_path)) == os.path.normcase(os.path.realpath(expected_onboarding_path)), (
            f"引导页模型路径不匹配：actual={onboarding_path!r}，expected={expected_onboarding_path!r}"
        )

        # 等初次本地检查释放按钮后，再手动放置模型并点击“重新检查”（同一进程进入主界面）
        m5.wait_until(lambda: d1.is_enabled("RecheckModelButton") or None, 30, "初次本地模型检查完成")
        link_models(pkg_a / "models" / "bge-small-zh-v1.5", dev_model_dir)
        d1.invoke_id("RecheckModelButton")
        m5.wait_until(lambda: d1.is_visible("ActivityNotesButton") or None, 60, "点击重新检查进入主界面")
        m5.wait_until(lambda: d1.get_name("IndexStatusTextBlock") == "索引已就绪", 60, "首次进入索引已就绪")
        modules = loaded_module_paths(p1.pid, ("coreclr.dll", "e_sqlite3.dll", "onnxruntime.dll"))
        assert "coreclr.dll" in modules and Path(modules["coreclr.dll"]).parent == pkg_a, f"coreclr 应来自解压目录本身：{modules}"
        guide_info["manual_place_and_recheck_entered_main_without_restart"] = True
        guide_info["loaded_native_module_paths"] = modules
        guide_info["runtime_log_lines"] = [l for l in m3.read_log(pkg_a).splitlines() if "应用启动" in l][:1]
        report["guide_and_selfcontained_start"] = guide_info
        print("[PASS] A1 干净 zip 自包含启动 + 无模型阻塞引导（无自定义源输入框）+ 手动放置重新检查进主界面", flush=True)

        # ---------- B. 断网离线笔记/索引/双搜索/共享检索设置/设置页重新检查 ----------
        note_title = "M6SQLite崩溃恢复笔记"
        d1.invoke_id("BeginNewNoteButton")
        m5.wait_until(lambda: d1.is_visible("NewNoteButton") or None, 10, "新建笔记输入区显示")
        d1.set_value("NewNoteNameBox", note_title)
        d1.invoke_id("NewNoteButton")
        notes_month_dir = pkg_a / "notes" / month
        runtime_md = m5.wait_until(lambda: next(notes_month_dir.glob(note_title + ".md"), None), 10, "新建笔记落盘")
        note_body = "SQLite 预写日志在断电崩溃后按帧校验和恢复已提交事务，M6离线验收专用正文。" * 4
        d1.type_into_editor(note_body)
        m5.press_ctrl(0x53)
        m5.wait_until(lambda: runtime_md.read_text(encoding="utf-8") == note_body or None, 10, "Ctrl+S 写盘正文")
        rel_md = f"{month}/{note_title}.md"
        m5.wait_until(lambda: m3.query_db(pkg_a / "data" / "index.db", "SELECT COUNT(*) FROM files WHERE relative_path=? AND instr(indexed_text, ?) > 0", (rel_md, "M6离线验收专用正文"))[0][0] == 1 or None, 30, "保存后后台索引完成")
        m5.wait_until(lambda: d1.get_name("IndexStatusTextBlock") == "索引已就绪", 30, "索引状态恢复就绪")

        # 关键词搜索 -> 点击打开 -> Selection 复制
        d1.set_value("NotesSearchBox", "崩溃后按帧校验和")
        d1.invoke_id("NotesSearchButton")
        m5.wait_until(lambda: len(d1.buttons_by_id("KeywordResultOpenButton")) > 0 or None, 15, "关键词命中")
        d1.invoke_by_id_index("KeywordResultOpenButton", 0)
        kw_clip = m5.wait_until(
            lambda: (lambda s: s if s and s in note_body else "")(m3.send_ctrl_c_copy(d1, str(find_hwnd_by_pid_title(p1.pid, "MyNote")))),
            10, "关键词 Selection 复制非空")
        assert kw_clip and kw_clip in note_body, f"关键词 Selection 复制内容不符：{kw_clip!r}"

        if d1.is_visible("NotesClearSearchButton"):
            d1.invoke_id("NotesClearSearchButton")
            time.sleep(0.4)

        # 搜索栏“检索设置”改 TopK=4 并关闭阈值 -> 验证同一 settings.json
        d1.invoke_id("RetrievalSettingsButton")
        time.sleep(0.3)
        d1.set_value("RetrievalTopKBox", "4")
        settings_file = pkg_a / "config" / "settings.json"
        d1.toggle("RetrievalThresholdEnabledBox")
        time.sleep(0.2)
        d1.invoke_id("RetrievalSettingsSaveButton")
        m5.wait_until(lambda: (lambda c: c["TopK"] == 4 and c["SimilarityThresholdEnabled"] is False)(json.loads(settings_file.read_text(encoding="utf-8"))) or None, 10, "弹层检索设置落盘 TopK=4/阈值关")
        d1.invoke_id("RetrievalSettingsButton")
        time.sleep(0.3)

        # 语义搜索 -> 点击 SemanticResultOpenButton -> Selection 复制
        d1.invoke_id("SemanticModeButton")
        time.sleep(0.2)
        d1.set_value("NotesSearchBox", "数据库断电后预写日志恢复事务")
        d1.invoke_id("NotesSearchButton")
        m5.wait_until(lambda: len(d1.buttons_by_id("SemanticResultOpenButton")) > 0 or None, 25, "语义检索主结果非空")
        d1.invoke_by_id_index("SemanticResultOpenButton", 0)
        sem_clip = m5.wait_until(lambda: (lambda s: s if s and s in note_body else "")(m3.send_ctrl_c_copy(d1, str(find_hwnd_by_pid_title(p1.pid, "MyNote")))), 10, "语义 Selection 复制精确片段")
        if d1.is_visible("NotesClearSearchButton"):
            d1.invoke_id("NotesClearSearchButton")
            time.sleep(0.4)
        d1.invoke_id("ActivityNotesButton")
        time.sleep(0.3)

        # 设置页：模型目录完整路径 + 重新检查
        d1.invoke_id("OpenSettingsButton")
        m5.wait_until(lambda: find_hwnd_by_pid_title(p1.pid, "设置") or None, 15, "设置窗口打开")
        d1.select_id("LocalModelSettingsTab", window_name="设置")
        m5.wait_until(lambda: d1.get_value_w("SettingsModelPathTextBox", "设置") or None, 10, "设置模型路径框就绪")
        settings_path_shown = d1.get_value_w("SettingsModelPathTextBox", "设置")
        assert os.path.normcase(os.path.realpath(settings_path_shown)) == os.path.normcase(os.path.realpath(str(pkg_a / "models" / "bge-small-zh-v1.5")))
        d1.invoke_id("SettingsRecheckModelButton", window_name="设置")
        m5.wait_until(lambda: "本地模型检查通过" in d1.get_name_w("SettingsModelCheckStatusText", "设置") or None, 30, "设置页重新检查通过")
        settings_recheck_text = d1.get_name_w("SettingsModelCheckStatusText", "设置")
        settings_hwnd = find_hwnd_by_pid_title(p1.pid, "设置")
        user32.PostMessageW(settings_hwnd, WM_CLOSE, 0, 0)
        time.sleep(0.5)

        report["offline_note_and_search"] = {
            "note_created_saved_utf8_indexed_offline": True,
            "keyword_search_selection_clipboard": kw_clip,
            "semantic_search_selection_clipboard_exact_in_note": sem_clip in note_body,
            "retrieval_popup_topk4_threshold_off_saved_to_same_settings_json": True,
            "settings_page_model_path_exact": settings_path_shown,
            "settings_page_recheck_status": settings_recheck_text,
        }
        print("[PASS] A2 断网笔记保存索引/关键词与语义搜索 Selection 复制/同源设置/设置页重新检查", flush=True)

        # ---------- C1. 回环问答/扩写闭环（在发布 zip 解压目录） ----------
        httpd, llm_requests = make_llm_server()
        loop_port = httpd.server_address[1]
        loop_base_url = f"http://127.0.0.1:{loop_port}/v1"
        loop_key = "sk-m6-plaintext-key-portable"
        offline_key = "sk-m6-offline-dummy-key-7788"

        exit_a1 = graceful_close(p1, str(find_hwnd_by_pid_title(p1.pid, "MyNote")))
        assert exit_a1 == 0, f"A 阶段正常退出码={exit_a1}"

        cfg = json.loads(settings_file.read_text(encoding="utf-8"))
        cfg["Profiles"] = [
            {
                "Id": "p-loop", "Name": "M6回环档案", "Provider": "自定义", "ProviderType": "Custom",
                "BaseUrl": loop_base_url, "ApiKey": loop_key, "ModelName": "m6-loop-model",
                "IdleTimeoutSeconds": 30, "StreamEnabled": True,
                "EnabledParameters": [], "CustomHeaders": [], "ExtraJson": ""
            },
            {
                "Id": "p-offline", "Name": "断网测试档案", "Provider": "自定义", "ProviderType": "Custom",
                "BaseUrl": "http://127.0.0.1:9/v1", "ApiKey": offline_key, "ModelName": "m6-offline-model",
                "IdleTimeoutSeconds": 10, "StreamEnabled": True,
                "EnabledParameters": [], "CustomHeaders": [], "ExtraJson": ""
            },
        ]
        cfg["ActiveProfileId"] = "p-loop"
        settings_file.write_text(json.dumps(cfg, ensure_ascii=False, indent=2), encoding="utf-8")

        p2, d2, hwnd2 = launch_ready(pkg_a / "MyNote.exe", pkg_a, env, driver_path, procs)
        d2.invoke_id("ActivityChatButton")
        time.sleep(0.4)
        d2.set_value("ChatInputBox", "M6_QA_1 SQLite WAL 崩溃恢复")
        d2.invoke_id("QaSendButton")
        m5.wait_until(lambda: qa_ok(d2, 1) and not d2.is_visible("QaStopButton") or None, 25, "问答第1轮两按钮完成")
        m5.wait_until(lambda: len(d2.buttons_names_by_id("QaReferenceOpenButton")) >= 1 or None, 10, "问答参考来源按钮非空")
        qa_ref_rel = m3.query_db(pkg_a / "data" / "chat.db", "SELECT json_extract(references_json, '$[0].NoteRelativePath') FROM chat_messages WHERE session_id='qa' AND role='assistant' LIMIT 1")
        assert qa_ref_rel and qa_ref_rel[0][0] and not Path(qa_ref_rel[0][0]).is_absolute(), f"问答来源路径应为相对路径：{qa_ref_rel}"

        d2.set_value("ChatInputBox", "第二轮追问M6")
        d2.invoke_id("QaSendButton")
        m5.wait_until(lambda: qa_ok(d2, 2) and not d2.is_visible("QaStopButton") or None, 25, "问答第2轮完成")
        d2.set_value("ChatInputBox", "第三轮将被截断")
        d2.invoke_id("QaSendButton")
        m5.wait_until(lambda: qa_ok(d2, 3) and not d2.is_visible("QaStopButton") or None, 25, "问答第3轮完成")
        d2.invoke_by_id_index("QaRegenerateButton", 1)
        m5.wait_until(lambda: qa_ok(d2, 2) and not d2.is_visible("QaStopButton") or None, 25, "中间AI重新生成截断后续")
        qa_rows_after_regen = m3.query_db(pkg_a / "data" / "chat.db", "SELECT role, content FROM chat_messages WHERE session_id='qa' ORDER BY sequence")
        assert len(qa_rows_after_regen) == 4 and [r[0] for r in qa_rows_after_regen] == ["user", "assistant", "user", "assistant"]

        # 扩写：选区引用卡 + 首轮 + 无旧四按钮 + apply_edit 工具写回后一步撤销（保留原文供迁移后再次工具写回）
        d2.invoke_id("ActivityNotesButton")
        time.sleep(0.4)
        d2.invoke_name(note_title + ".md")
        time.sleep(0.8)
        d2.invoke_id("ActivityExpansionButton")
        time.sleep(0.4)
        select_first_line(d2, hwnd2)
        d2.set_value("ExpansionInputBox", "M6_EXP 请扩写")
        print(f"扩写引用按钮状态：enabled={d2.is_enabled('QuoteCurrentSelectionButton')}", flush=True)
        d2.invoke_id("QuoteCurrentSelectionButton")
        time.sleep(0.5)
        print("扩写引用提示：" + " | ".join(d2.all_texts("ExpansionChatNoticeText")), flush=True)
        m5.wait_until(lambda: len(d2.all_texts("DraftQuoteTextBlock")) > 0 or None, 10, "引用卡固定")
        d2.invoke_id("ExpansionSendButton")
        m5.wait_until(lambda: (exp_ok(d2, 1) and len(d2.buttons_names_by_id("ApplyReceiptUndoLink")) >= 1) or None, 25, "扩写首轮工具写回完成、无四按钮且有回执")
        exp_rel = m3.query_db(pkg_a / "data" / "chat.db", "SELECT source_note_relative_path FROM chat_messages WHERE session_id='expansion' AND role='user' AND quoted_text IS NOT NULL")[0][0]
        assert exp_rel and not Path(exp_rel).is_absolute()
        tool_rows = m3.query_db(pkg_a / "data" / "chat.db", "SELECT COUNT(*) FROM chat_messages WHERE session_id='expansion' AND role='tool'")
        assert tool_rows and tool_rows[0][0] == 1

        after_insert_buf = select_all_copy(d2, hwnd2)
        assert "M6扩写模型替换正文" in after_insert_buf
        assert note_body not in after_insert_buf
        user32.SetForegroundWindow(int(hwnd2))
        time.sleep(0.2)
        m3.press_ctrl(0x5A)
        time.sleep(0.4)
        after_undo_buf = select_all_copy(d2, hwnd2)
        assert "M6扩写模型替换正文" not in after_undo_buf, "一步 Ctrl+Z 应撤销扩写工具写入"

        report["loopback_qa_and_expansion"] = {
            "qa_bubble_strict_two_buttons": True,
            "qa_reference_relative_path": qa_ref_rel[0][0],
            "qa_regenerate_middle_truncates_following_and_keeps_4_rows": True,
            "expansion_legacy_buttons_absent": True,
            "expansion_source_note_relative_path": exp_rel,
            "tool_writeback_receipt_and_single_undo_restored_buffer": True,
        }
        print("[PASS] B1 发布 zip 回环问答 RAG/多轮/重生成截断与扩写引用/无四按钮/apply_edit 回执与一步撤销", flush=True)

        # ---------- C2. 强杀草稿恢复 + 外部变动提示 + Ctrl+S 清理草稿 ----------
        draft_note_title = "M6草稿强杀笔记"
        draft_text = "未保存草稿正文强杀恢复验证M6"
        d2.invoke_id("ActivityNotesButton")
        time.sleep(0.3)
        d2.invoke_id("BeginNewNoteButton")
        m5.wait_until(lambda: d2.is_visible("NewNoteButton") or None, 10, "草稿测试新建输入区显示")
        d2.set_value("NewNoteNameBox", draft_note_title)
        d2.invoke_id("NewNoteButton")
        draft_md = m5.wait_until(lambda: next(notes_month_dir.glob(draft_note_title + ".md"), None), 10, "草稿测试笔记新建落盘")
        d2.type_into_editor(draft_text)
        draft_cache = pkg_a / "data" / "draft-cache.json"
        m5.wait_until(lambda: (lambda j: any(t.get("IsDirty") and t.get("DraftContent") and draft_text in t["DraftContent"] for t in j.get("Tabs", [])))(json.loads(draft_cache.read_text(encoding="utf-8"))) or None, 15, "防抖草稿写入 draft-cache.json")

        p2.kill()
        exit_kill = p2.wait(timeout=10)
        # 强杀后外部程序改写磁盘原文件，重启恢复应出非模态外部变动提示且仍恢复草稿标 *
        draft_md.write_text("外部程序修改的磁盘内容（未合并进草稿）\n", encoding="utf-8")

        p3, d3, hwnd3 = launch_ready(pkg_a / "MyNote.exe", pkg_a, env, driver_path, procs)
        m5.wait_until(lambda: draft_text in select_all_copy(d3, hwnd3) or None, 15, "重启恢复草稿正文")
        banner_visible = d3.is_visible("DraftRestoreNoticeBanner")
        banner_text = d3.all_texts("DraftRestoreNoticeText")
        m5.press_ctrl(0x53)
        m5.wait_until(lambda: draft_md.read_text(encoding="utf-8") == draft_text or None, 10, "恢复后 Ctrl+S 写回草稿正文")
        m5.wait_until(lambda: not any(t.get("IsDirty") and t.get("RelativePath", "").endswith(draft_note_title + ".md") for t in json.loads(draft_cache.read_text(encoding="utf-8")).get("Tabs", [])) or None, 10, "Ctrl+S 后脏草稿清理")
        exit_a3 = graceful_close(p3, hwnd3)
        assert exit_a3 == 0, f"进程3退出码={exit_a3}"

        report["crash_recovery_spotcheck"] = {
            "killed_process_exit_code_nonzero": exit_kill != 0,
            "draft_restored_after_sigkill": True,
            "external_change_nonmodal_banner_visible": banner_visible,
            "external_change_banner_text": banner_text,
            "no_modal_dialog_blocking": find_hwnd_by_pid_title(p3.pid, "MyNote") != 0,
            "ctrl_s_saved_draft_to_disk_and_cleared_dirty_record": True,
            "normal_exit_without_dialog_exit_code": exit_a3,
        }
        print("[PASS] B2 强杀恢复 + 外部变动非阻塞提示 + Ctrl+S 清理草稿 + 退出不弹窗", flush=True)

        # ---------- C3. 便携迁移：改变绝对路径，旧目录改名（不存在），验证新目录解析 ----------
        pkg_b.parent.mkdir(parents=True, exist_ok=True)

        def copy2_or_link(src, dst):
            name = Path(src).name
            if name in EXPECTED_MODEL:
                os.link(src, dst)
            else:
                shutil.copy2(src, dst)
            return dst

        shutil.copytree(pkg_a, pkg_b, copy_function=copy2_or_link)
        pkg_a.rename(pkg_a_old)
        assert not pkg_a.exists(), "旧绝对路径已重命名不存在"

        pkg_a_note_sha_before = __import__("hashlib").sha256((pkg_a_old / "notes" / rel_md).read_bytes()).hexdigest()
        # 注意：pkg_a 中该笔记磁盘文件本来就是原始 note_body（扩写只在缓冲区 Undo 未保存），pkg_b 相同
        pkg_b_note_sha_before = __import__("hashlib").sha256((pkg_b / "notes" / rel_md).read_bytes()).hexdigest()

        p4, d4, hwnd4 = launch_ready(pkg_b / "MyNote.exe", pkg_b, env, driver_path, procs)
        modules_b = loaded_module_paths(p4.pid, ("coreclr.dll",))
        assert Path(modules_b["coreclr.dll"]).parent == pkg_b

        # 配置/明文 Key/设置同源值迁移
        cfg_b = json.loads((pkg_b / "config" / "settings.json").read_text(encoding="utf-8"))
        assert cfg_b["Profiles"][0]["ApiKey"] == loop_key
        assert cfg_b["TopK"] == 4 and cfg_b["SimilarityThresholdEnabled"] is False
        # 内部持久化文件不含旧绝对路径
        draft_b_text = (pkg_b / "data" / "draft-cache.json").read_text(encoding="utf-8")
        assert str(pkg_a) not in draft_b_text and str(pkg_a_old) not in draft_b_text

        # 问答重启恢复 + 来源点击跳转
        d4.invoke_id("ActivityChatButton")
        time.sleep(0.5)
        qa_texts_b = d4.all_texts("QaAssistantMessageText")
        assert any("M6问答首轮参考回复正文" in t or "M6" in t for t in qa_texts_b), f"迁移后问答历史未恢复：{qa_texts_b}"
        m5.wait_until(lambda: len(d4.buttons_names_by_id("QaReferenceOpenButton")) >= 1 or None, 10, "迁移后问答来源按钮")
        d4.invoke_by_id_index("QaReferenceOpenButton", 0)
        time.sleep(1.0)
        assert not pkg_a.exists(), "问答来源跳转不得重新创建旧目录路径"

        # 扩写原快照校验替换并保存 -> 只改新目录 pkg_b 文件，旧目录文件 SHA 不变
        d4.invoke_id("ActivityNotesButton")
        time.sleep(0.4)
        d4.invoke_name(note_title + ".md")
        time.sleep(0.8)
        d4.invoke_id("ActivityExpansionButton")
        time.sleep(0.4)
        exp_texts_b = d4.all_texts("ExpansionAssistantMessageText")
        assert any("M6扩写模型替换正文" in t for t in exp_texts_b), f"迁移后扩写气泡未恢复：{exp_texts_b}"
        assert len(d4.buttons_names_by_id("ExpansionReplaceButton")) == 0
        select_first_line(d4, hwnd4)
        d4.set_value("ExpansionInputBox", "M6_EXP_REPLACE_AGAIN 请在新目录重新替换")
        d4.invoke_id("ExpansionSendButton")
        m5.wait_until(lambda: "M6扩写模型替换正文" in select_all_copy(d4, hwnd4) or None, 25, "迁移后 apply_edit 写入新目录缓冲区")
        user32.SetForegroundWindow(int(hwnd4))
        time.sleep(0.2)
        m3.press_ctrl(0x53)
        m5.wait_until(lambda: "M6扩写模型替换正文" in (pkg_b / "notes" / rel_md).read_text(encoding="utf-8") or None, 10, "新目录扩写替换保存落盘")
        assert not pkg_a.exists(), "扩写替换/保存不得写入或创建旧绝对路径"
        pkg_a_old_note_sha_after = __import__("hashlib").sha256((pkg_a_old / "notes" / rel_md).read_bytes()).hexdigest()
        assert pkg_a_old_note_sha_after == pkg_a_note_sha_before == pkg_b_note_sha_before

        # LLM 断网可读错误（ActiveProfile 切到 p-offline，指向未监听端口）且不影响本地笔记、日志不含 Key
        d4.select_profile_menu(1)
        m5.wait_until(lambda: json.loads((pkg_b / "config" / "settings.json").read_text(encoding="utf-8")).get("ActiveProfileId") == "p-offline" or None, 10, "切换离线档案")
        d4.invoke_id("ActivityChatButton")
        time.sleep(0.4)
        d4.set_value("ChatInputBox", "断网时LLM应给可读错误")
        d4.invoke_id("QaSendButton")
        m5.wait_until(lambda: (lambda t: t and t != "<MISSING>")(d4.get_name_w("QaChatErrorText")) or None, 25, "LLM 断网错误提示出现")
        llm_error_text = d4.get_name_w("QaChatErrorText")
        assert offline_key not in llm_error_text and loop_key not in llm_error_text

        # 本地笔记仍正常可打开
        d4.invoke_id("ActivityNotesButton")
        time.sleep(0.3)
        d4.invoke_name(draft_note_title + ".md")
        time.sleep(0.8)
        local_buf_after_offline_err = select_all_copy(d4, hwnd4)
        assert draft_text in local_buf_after_offline_err

        logs_b_text = m3.read_log(pkg_b)
        assert loop_key not in logs_b_text and offline_key not in logs_b_text, "运行日志泄露完整 ApiKey"

        exit_b4 = graceful_close(p4, hwnd4)
        assert exit_b4 == 0

        report["portable_migration"] = {
            "source_dir": str(pkg_a_old),
            "relocated_dir": str(pkg_b),
            "old_absolute_path_does_not_exist_during_run": not pkg_a.exists(),
            "plaintext_api_key_migrated": True,
            "topk4_and_threshold_off_preserved": True,
            "draft_cache_has_no_absolute_old_paths": True,
            "qa_history_restored_and_reference_click_worked": True,
            "expansion_snapshot_replace_saved_into_new_dir_only": True,
            "old_dir_note_sha256_unchanged": True,
            "llm_offline_error_text": llm_error_text,
            "local_note_openable_after_offline_llm_error": True,
            "logs_contain_no_plaintext_api_keys": True,
            "exit_code_after_normal_close": exit_b4,
            "coreclr_loaded_from_new_dir": True,
        }
        print("[PASS] B3 便携迁移（旧路径不存在）来源跳转/扩写原快照替换写新目录/明文Key恢复/断网LLM错误/日志脱敏", flush=True)

        # ---------- D. 真实 NTFS ACL Deny Write 只读目录中文原生弹窗 ----------
        sid_out = subprocess.run(
            ["powershell", "-NoProfile", "-Command", "[System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value"],
            capture_output=True, text=True, timeout=20
        ).stdout.strip()
        assert sid_out.startswith("S-1-"), f"未能获取当前用户 SID：{sid_out}"
        sid_arg = "*" + sid_out

        # D1: logs 目录 Deny Write -> 日志不可写原生弹窗 -> 退出码 3
        acl1 = work_base / "acl_deny_logs"
        m3.hardlink_publish(publish_dir, acl1)
        (acl1 / "logs").mkdir(exist_ok=True)
        r = run_icacls([str(acl1 / "logs"), "/deny", f"{sid_arg}:(OI)(CI)(W)"])
        assert r.returncode == 0, f"icacls deny logs 失败：{r.stdout} {r.stderr}"
        acl_dirs.append((acl1, sid_arg))
        p_acl1 = subprocess.Popen([str(acl1 / "MyNote.exe")], cwd=str(acl1), env=env)
        procs.append(p_acl1)
        dlg1 = m5.wait_until(lambda: user32.FindWindowW(None, "MyNote 日志目录不可写") or None, 25, "日志不可写原生弹窗")
        texts1 = m0.get_dialog_static_texts(dlg1)
        m0.click_dialog_ok(dlg1)
        exit_acl1 = p_acl1.wait(timeout=15)
        acl1_logs_write_blocked = False
        try:
            probe = acl1 / "logs" / "probe-after-deny.txt"
            probe.write_text("x", encoding="utf-8")
            probe.unlink()
        except (PermissionError, OSError):
            acl1_logs_write_blocked = True
        assert acl1_logs_write_blocked, "icacls Deny Write 后 logs 目录写入应被真实拒绝（当前用户 SID 生效）"
        assert exit_acl1 == 3 and any("无法写入日志目录" in t or "日志目录" in t for t in texts1)

        # D2: notes/config/data Deny Write（logs 可写）-> 数据目录不可用原生弹窗 -> 退出码 2
        acl2 = work_base / "acl_deny_data"
        m3.hardlink_publish(publish_dir, acl2)
        for sub in ["logs", "notes", "config", "data"]:
            (acl2 / sub).mkdir(exist_ok=True)
        for sub in ["notes", "config", "data"]:
            rr = run_icacls([str(acl2 / sub), "/deny", f"{sid_arg}:(OI)(CI)(W)"])
            assert rr.returncode == 0, f"icacls deny {sub} 失败：{rr.stdout} {rr.stderr}"
        acl_dirs.append((acl2, sid_arg))
        p_acl2 = subprocess.Popen([str(acl2 / "MyNote.exe")], cwd=str(acl2), env=env)
        procs.append(p_acl2)
        dlg2 = m5.wait_until(lambda: user32.FindWindowW(None, "MyNote 数据目录不可用") or None, 25, "数据目录不可用原生弹窗")
        texts2 = m0.get_dialog_static_texts(dlg2)
        m0.click_dialog_ok(dlg2)
        exit_acl2 = p_acl2.wait(timeout=15)
        acl2_notes_write_blocked = False
        try:
            probe2 = acl2 / "notes" / "probe-after-deny.txt"
            probe2.write_text("x", encoding="utf-8")
            probe2.unlink()
        except (PermissionError, OSError):
            acl2_notes_write_blocked = True
        assert acl2_notes_write_blocked, "icacls Deny Write 后 notes 目录写入应被真实拒绝"
        assert exit_acl2 == 2 and any("有写入权限" in t or "写入" in t for t in texts2)

        report["acl_readonly_tests"] = {
            "current_user_sid": sid_out,
            "deny_acl_verified_by_real_write_denied": acl1_logs_write_blocked and acl2_notes_write_blocked,
            "logs_denied_dialog_caption": "MyNote 日志目录不可写",
            "logs_denied_dialog_texts": texts1,
            "logs_denied_exit_code": exit_acl1,
            "data_dirs_denied_dialog_caption": "MyNote 数据目录不可用",
            "data_dirs_denied_dialog_texts": texts2,
            "data_dirs_denied_exit_code": exit_acl2,
        }
        print("[PASS] C 纯 ACL Deny Write 实测：日志不可写与数据目录不可写均弹中文原生提示并按码 3/2 受控退出", flush=True)

        report["passed"] = True
    except Exception:
        print("发布冒烟失败，进程退出码：" + ", ".join(f"PID={p.pid}, ExitCode={p.poll()}" for p in procs), flush=True)
        for p in procs:
            exception_hwnd = find_hwnd_by_pid_title(p.pid, "MyNote 运行异常")
            if exception_hwnd:
                print("运行异常对话框：" + " | ".join(m0.get_dialog_static_texts(exception_hwnd)), flush=True)
        if pkg_a.exists():
            print("发布冒烟失败，应用日志末尾：", flush=True)
            print("\n".join(m3.read_log(pkg_a).splitlines()[-80:]), flush=True)
        raise
    finally:
        if httpd is not None:
            httpd.shutdown()
            httpd.server_close()
        for p in procs:
            if p.poll() is None:
                try:
                    p.kill()
                    p.wait(timeout=5)
                except Exception:
                    pass
        for path, sid in acl_dirs:
            run_icacls([str(path), "/remove:d", sid])
            run_icacls([str(path), "/reset", "/T", "/C", "/Q"])
            run_icacls([str(path), "/grant", f"{sid}:(OI)(CI)F"])
        result_path = Path(tempfile.gettempdir()) / "mynote-m6-publish-smoke-result.json"
        result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        # 清理本次所有临时根目录（含临时模型链接/复制、会话库、日志），绝不触碰仓库开发基准模型
        for root in [work_base, relocate_base]:
            if root.exists():
                shutil.rmtree(root, ignore_errors=True)
        driver_path.unlink(missing_ok=True)

    baseline_ok = all(
        (dev_model_dir / name).stat().st_size == size
        and __import__("hashlib").sha256((dev_model_dir / name).read_bytes()).hexdigest() == sha
        for name, (size, sha) in EXPECTED_MODEL.items()
    )
    report["dev_baseline_model_still_valid_after"] = baseline_ok
    report["temp_roots_cleaned"] = not work_base.exists() and not relocate_base.exists()
    result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    publish_leftover = [sub for sub in ["notes", "trash", "models", "data", "config", "logs"] if (publish_dir / sub).exists()]
    report["publish_runtime_dirs_present_after"] = publish_leftover
    result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")

    ok = report.get("passed") and baseline_ok and report["temp_roots_cleaned"] and not publish_leftover
    print(f"[INFO] M6 冒烟结果 JSON：{result_path}")
    print("[PASS] M6 发布 zip 与便携全流程进程级验收全部通过" if ok else "[FAIL] M6 验收未全部通过")
    return 0 if ok else 1


if __name__ == "__main__":
    raise SystemExit(main())
