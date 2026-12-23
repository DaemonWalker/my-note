"""M2 发布 exe 进程级端到端冒烟脚本（仅开发期验收使用，App 与测试均不调用）。

用法（先执行 dotnet publish -o publish/MyNote 后，在仓库根目录运行）：
    py tools/smoke_m2_publish.py

全部在 %TEMP% 独立隔离目录硬链接发布二进制与开发基准模型 5 文件（模型门禁通过），
不触碰仓库根 models/ 基准模型内容，也不在 publish/MyNote 下遗留模型或运行时目录。
通过真实 UI Automation（按钮 Invoke / TextBox ValuePattern）与 Win32 SendInput 键盘输入、鼠标点击驱动 exe：
1. 新建（选中 2026-11 月份分组）-> 编辑出现 * -> Ctrl+S UTF-8 无 BOM 写盘去 * -> 列表刷新 -> 重命名 -> 删除确认弹窗入 trash（防覆盖已有 trash 文件）。
2. 编辑产生脏草稿 -> 等待 2 秒防抖落盘（断言 .md 仍未自动保存）-> 强杀进程 -> 重启恢复脏 Tab 与 *，原文件未自动写回，内容精确一致，手动保存成功。
3. 干净+脏 Tab 在防抖前立即正常 WM_CLOSE 退出 -> 断言草稿缓存完整未清空且正文未自动保存 -> 重启恢复全部 Tab、顺序、激活项和脏内容。
"""

from __future__ import annotations

import base64
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

WM_CLOSE = 0x0010

user32 = ctypes.windll.user32
user32.SetProcessDPIAware()

EXPECTED_MODEL = {
    "model.onnx": (94_851_877, "69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a"),
    "vocab.txt": (109_540, "45bbac6b341c319adc98a532532882e91a9cefc0329aa57bac9ae761c27b291c"),
    "tokenizer_config.json": (367, "e6f3b96db926a37d4039995fbf5ad17de158dfb8f6343d607e4dbaad18d75f5a"),
    "special_tokens_map.json": (125, "b6d346be366a7d1d48332dbc9fdf3bf8960b5d879522b7799ddba59e76237ee3"),
    "config.json": (716, "d4193ead3a810fd694fa8a31d7fc72fbaebc0668b603e398734bf2f6538ff42f"),
}

RUNTIME_DIRS = ["notes", "trash", "models", "data", "config", "logs"]


class KEYBDINPUT(ctypes.Structure):
    _fields_ = [
        ("wVk", wintypes.WORD),
        ("wScan", wintypes.WORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ctypes.c_size_t),
    ]


class MOUSEINPUT(ctypes.Structure):
    _fields_ = [
        ("dx", wintypes.LONG),
        ("dy", wintypes.LONG),
        ("mouseData", wintypes.DWORD),
        ("dwFlags", wintypes.DWORD),
        ("time", wintypes.DWORD),
        ("dwExtraInfo", ctypes.c_size_t),
    ]


class INPUTUNION(ctypes.Union):
    _fields_ = [("ki", KEYBDINPUT), ("mi", MOUSEINPUT)]


class INPUT(ctypes.Structure):
    _fields_ = [("type", wintypes.DWORD), ("u", INPUTUNION)]


def send_inputs(arr: "INPUT Array") -> None:
    sent = user32.SendInput(len(arr), arr, ctypes.sizeof(INPUT))
    if sent != len(arr):
        raise RuntimeError(f"SendInput 失败：发送 {sent}/{len(arr)}，错误码={ctypes.get_last_error()}")


def type_unicode(text: str) -> None:
    raw = text.encode("utf-16-le")
    units = [raw[i] | (raw[i + 1] << 8) for i in range(0, len(raw), 2)]
    arr = (INPUT * (len(units) * 2))()
    idx = 0
    for u in units:
        arr[idx].type = 1
        arr[idx].u.ki.wScan = u
        arr[idx].u.ki.dwFlags = 4
        idx += 1
        arr[idx].type = 1
        arr[idx].u.ki.wScan = u
        arr[idx].u.ki.dwFlags = 4 | 2
        idx += 1
    send_inputs(arr)


def press_ctrl(vk: int) -> None:
    arr = (INPUT * 4)()
    arr[0].type = 1
    arr[0].u.ki.wVk = 0x11
    arr[1].type = 1
    arr[1].u.ki.wVk = vk
    arr[2].type = 1
    arr[2].u.ki.wVk = vk
    arr[2].u.ki.dwFlags = 2
    arr[3].type = 1
    arr[3].u.ki.wVk = 0x11
    arr[3].u.ki.dwFlags = 2
    send_inputs(arr)


def click_screen(x: int, y: int) -> None:
    user32.SetCursorPos(x, y)
    time.sleep(0.12)
    arr = (INPUT * 2)()
    arr[0].type = 0
    arr[0].u.mi.dwFlags = 0x0002
    arr[1].type = 0
    arr[1].u.mi.dwFlags = 0x0004
    send_inputs(arr)
    time.sleep(0.15)


def b64(s: str) -> str:
    return base64.b64encode(s.encode("utf-8")).decode("ascii")


PS_DRIVER = r"""
param(
    [string]$Action,
    [int]$TargetPid,
    [string]$AutomationId = "",
    [string]$ValueB64 = "",
    [string]$NameB64 = "",
    [string]$TitleB64 = ""
)
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Decode-Utf8([string]$s) {
    if ([string]::IsNullOrEmpty($s)) { return "" }
    return [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($s))
}

function Get-MainWindow {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
    $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
    foreach ($w in $wins) {
        if ($w.Current.Name -eq "MyNote") { return $w }
    }
    return $null
}

$main = Get-MainWindow

switch ($Action) {
    "exists-main" {
        if ($null -ne $main) { Write-Output "YES" } else { Write-Output "NO" }
        break
    }
    "wait-ready" {
        if ($null -eq $main) { Write-Output "NOT_READY"; break }
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "NewNoteButton")
        $btn = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -ne $btn -and -not $btn.Current.IsOffscreen) {
            Write-Output ("READY|" + $main.Current.NativeWindowHandle)
        } else {
            Write-Output "NOT_READY"
        }
        break
    }
    "set-value" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { throw "找不到 AutomationId=$AutomationId 的控件" }
        $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $vp.SetValue((Decode-Utf8 $ValueB64))
        Write-Output ("SET:" + $vp.Current.Value)
        break
    }
    "invoke-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { throw "找不到 AutomationId=$AutomationId 的按钮" }
        $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output "INVOKED"
        break
    }
    "invoke-name" {
        $name = Decode-Utf8 $NameB64
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $nc = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
        $and = New-Object System.Windows.Automation.AndCondition($ct, $nc)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $and)
        if ($null -eq $el) { throw "找不到 Name=$name 的按钮" }
        $el.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output "INVOKED"
        break
    }
    "button-names" {
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $btns = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ct)
        foreach ($b in $btns) { Write-Output ("BTN|" + $b.Current.Name) }
        break
    }
    "editor-rect" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "EditorsItemsControl")
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        $r = $el.Current.BoundingRectangle
        Write-Output ("RECT|" + $r.X + "|" + $r.Y + "|" + $r.Width + "|" + $r.Height + "|" + $main.Current.NativeWindowHandle)
        break
    }
    "dialog-button" {
        if ($null -eq $main) { break }
        $btnName = Decode-Utf8 $NameB64
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $nc = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $btnName)
        $and = New-Object System.Windows.Automation.AndCondition($ct, $nc)
        $b = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $and)
        if ($null -ne $b) {
            $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
            Write-Output "CLICKED_DIALOG"
        }
        break
    }
    "get-clipboard" {
        $clip = Get-Clipboard -Raw
        Write-Output ("CLIP|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$clip)))
        break
    }
}
"""


class SmokeDriver:
    def __init__(self, script_path: Path, pid: int):
        self.script_path = script_path
        self.pid = pid

    def call(self, action: str, automation_id: str = "", value: str = "", name: str = "", title: str = "") -> str:
        cmd = [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Sta",
            "-File", str(self.script_path),
            "-Action", action,
            "-TargetPid", str(self.pid),
            "-AutomationId", automation_id,
            "-ValueB64", b64(value),
            "-NameB64", b64(name),
            "-TitleB64", b64(title),
        ]
        proc = subprocess.run(cmd, capture_output=True, encoding="utf-8", timeout=45)
        if proc.returncode != 0:
            raise RuntimeError(f"UIA 驱动失败 {action} {name or automation_id}: {proc.stderr}\n{proc.stdout}")
        lines = proc.stdout.replace("\r\n", "\n").split("\n")
        lines = [l for l in lines if l != ""]
        return "\n".join(lines)

    def button_names(self) -> list[str]:
        out = self.call("button-names")
        return [line[4:] for line in out.splitlines() if line.startswith("BTN|")]

    def has_button(self, name: str) -> bool:
        return name in self.button_names()

    def set_value(self, automation_id: str, value: str) -> None:
        self.call("set-value", automation_id=automation_id, value=value)

    def invoke_id(self, automation_id: str) -> None:
        self.call("invoke-id", automation_id=automation_id)

    def invoke_name(self, name: str) -> None:
        self.call("invoke-name", name=name)

    def main_hwnd_and_editor_rect(self) -> tuple[int, tuple[float, float, float, float]]:
        out = self.call("editor-rect")
        line = next(l for l in out.splitlines() if l.startswith("RECT|"))
        _, x, y, w, h, hwnd = line.split("|")
        return int(hwnd), (float(x), float(y), float(w), float(h))

    def focus_and_click_editor(self) -> None:
        hwnd, (x, y, w, h) = self.main_hwnd_and_editor_rect()
        user32.ShowWindow(hwnd, 9)
        user32.SetForegroundWindow(hwnd)
        time.sleep(0.35)
        click_screen(int(x + w * 0.3), int(y + 65))

    def type_into_editor(self, text: str) -> None:
        self.focus_and_click_editor()
        type_unicode(text)
        time.sleep(0.4)

    def select_all_copy_clipboard(self) -> str:
        self.focus_and_click_editor()
        time.sleep(0.2)
        press_ctrl(0x41)
        time.sleep(0.2)
        press_ctrl(0x43)
        time.sleep(0.4)
        out = self.call("get-clipboard")
        line = next(l for l in out.splitlines() if l.startswith("CLIP|"))
        encoded = line[5:].strip()
        return base64.b64decode(encoded).decode("utf-8") if encoded else ""


def hardlink_publish(src: Path, dst: Path) -> None:
    dst.mkdir(parents=True, exist_ok=True)
    for item in src.iterdir():
        if item.name in RUNTIME_DIRS:
            continue
        target = dst / item.name
        if item.is_dir():
            shutil.copytree(item, target, copy_function=os.link)
        else:
            os.link(item, target)


def wait_until(fn, timeout: float, desc: str, interval: float = 0.2):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        last = fn()
        if last:
            return last
        time.sleep(interval)
    raise TimeoutError(f"等待超时（{timeout}s）：{desc}；最后值={last!r}")


def find_note_file(root: Path, filename: str) -> Path | None:
    matches = list((root / "notes").rglob(filename)) if (root / "notes").is_dir() else []
    return matches[0] if matches else None


def read_log(root: Path) -> str:
    logs = root / "logs"
    if not logs.is_dir():
        return ""
    return "\n".join(p.read_text(encoding="utf-8-sig", errors="replace") for p in sorted(logs.glob("mynote-*.log")))


def launch_and_ready(exe: Path, root: Path, driver_path: Path) -> tuple[subprocess.Popen, SmokeDriver, str]:
    proc = subprocess.Popen([str(exe)], cwd=str(root))
    driver = SmokeDriver(driver_path, proc.pid)
    try:
        hwnd_info = wait_until(
            lambda: (lambda s: s if s.startswith("READY|") else None)(driver.call("wait-ready")),
            30,
            f"主窗口与主界面就绪 PID={proc.pid}",
        )
        hwnd = hwnd_info.split("|")[1]
        wait_until(lambda: "本地模型校验通过，进入主界面" in read_log(root), 15, "模型门禁通过日志")
        return proc, driver, hwnd
    except Exception:
        if proc.poll() is None:
            proc.kill()
            proc.wait(timeout=10)
        raise


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    publish_dir = repo_root / "publish" / "MyNote"
    exe_path = publish_dir / "MyNote.exe"
    dev_model_dir = repo_root / "models" / "bge-small-zh-v1.5"
    if not exe_path.is_file():
        print(f"[FAIL] 未找到发布 exe：{exe_path}", file=sys.stderr)
        return 1

    report: dict = {
        "publish_dir": str(publish_dir),
        "isolation_mode": "temp hardlink publish + hardlink dev model 5 files, cleaned afterwards",
    }

    forbidden = [p.name for p in publish_dir.rglob("*") if p.is_file() and p.name in {"model.onnx", "tokenizer.json", "bge_baseline.json", "generate_baseline.py"}]
    report["publish_forbidden_files_before"] = forbidden
    assert not forbidden, f"发布目录含禁用文件：{forbidden}"

    for name, (size, sha) in EXPECTED_MODEL.items():
        p = dev_model_dir / name
        assert p.stat().st_size == size and hashlib.sha256(p.read_bytes()).hexdigest() == sha, f"开发基准模型异常：{p}"

    # 清理可能残留的发布目录运行时目录（确保后续检查纯发布目录未被写入）
    for sub in RUNTIME_DIRS:
        stale = publish_dir / sub
        if stale.is_dir():
            shutil.rmtree(stale)
        elif stale.exists():
            stale.unlink()

    smoke_root = Path(tempfile.mkdtemp(prefix="mynote-m2-process-smoke-"))
    driver_path = Path(tempfile.gettempdir()) / f"mynote-m2-uia-driver-{os.getpid()}.ps1"
    driver_path.write_text(PS_DRIVER, encoding="utf-8-sig")

    selected_month = "2026-11"
    current_month = time.strftime("%Y-%m")
    procs: list[subprocess.Popen] = []

    try:
        hardlink_publish(publish_dir, smoke_root)
        model_dir = smoke_root / "models" / "bge-small-zh-v1.5"
        model_dir.mkdir(parents=True, exist_ok=True)
        for name in EXPECTED_MODEL:
            os.link(dev_model_dir / name, model_dir / name)

        # 预置一个 2026-11 月份分组，用于在 UI 上显式选中月份分组后新建
        month_dir = smoke_root / "notes" / selected_month
        month_dir.mkdir(parents=True, exist_ok=True)
        (month_dir / "预置十一月.md").write_text("十一月预置正文", encoding="utf-8")

        smoke_exe = smoke_root / "MyNote.exe"
        assert smoke_exe.is_file(), "隔离目录硬链接 exe 不存在"

        # ---------- 进程 1：新建 -> 编辑 -> Ctrl+S -> 列表刷新 -> 重命名 -> 删除入 trash ----------
        p1, d1, hwnd1 = launch_and_ready(smoke_exe, smoke_root, driver_path)
        procs.append(p1)

        d1.invoke_name(selected_month)  # 点击月份分组标题按钮
        time.sleep(0.4)
        d1.set_value("NewNoteNameBox", "冒烟笔记")
        d1.invoke_id("NewNoteButton")

        target_note = Path(selected_month and smoke_root) / "notes" / selected_month / "冒烟笔记.md"
        wait_until(lambda: target_note.is_file() and d1.has_button("冒烟笔记"), 10, "选中月份分组下新建文件并打开 Tab")
        list_has_created = wait_until(lambda: d1.has_button("冒烟笔记.md"), 8, "左侧列表刷新显示新建笔记")
        report["create_in_selected_month"] = {
            "selected_month": selected_month,
            "file_path": str(target_note.relative_to(smoke_root)),
            "created_in_selected_month_not_default": selected_month != current_month and target_note.is_file(),
            "tab_opened": True,
            "list_refreshed": bool(list_has_created),
            "selected_month_state_selected": True,
        }

        typed_body = "冒烟正文 Alpha Beta 草稿文本"
        d1.type_into_editor(typed_body)
        dirty_title_shown = wait_until(lambda: d1.has_button("冒烟笔记*"), 5, "编辑后标签标题出现 *")
        report["edit_dirty"] = {
            "dirty_star_shown": bool(dirty_title_shown),
            "md_still_empty_before_save": target_note.read_bytes() == b"",
        }

        user32.SetForegroundWindow(int(hwnd1))
        time.sleep(0.2)
        press_ctrl(0x53)  # Ctrl+S
        wait_until(lambda: target_note.read_bytes() == typed_body.encode("utf-8"), 8, "Ctrl+S 写入 UTF-8 正文")
        wait_until(lambda: d1.has_button("冒烟笔记") and not d1.has_button("冒烟笔记*"), 5, "保存后去除 *")
        raw_bytes = target_note.read_bytes()
        report["ctrl_s_save"] = {
            "utf8_no_bom": not raw_bytes.startswith(b"\xef\xbb\xbf"),
            "content_matches": raw_bytes.decode("utf-8") == typed_body,
            "star_cleared": True,
        }

        # 列表刷新按钮（M3 搜索前列表刷新可用）
        d1.invoke_name("刷新")
        time.sleep(0.4)
        report["manual_refresh_keeps_note_in_list"] = d1.has_button("冒烟笔记.md")

        # 选中左侧列表项后重命名（已打开干净 Tab 同步更新路径与标题）
        d1.invoke_name("冒烟笔记.md")
        time.sleep(0.5)
        d1.set_value("RenameNoteNameBox", "冒烟改名")
        d1.invoke_id("RenameNoteButton")

        renamed_file = smoke_root / "notes" / selected_month / "冒烟改名.md"
        wait_until(
            lambda: renamed_file.is_file() and not target_note.exists() and d1.has_button("冒烟改名"),
            10,
            "重命名成功更新磁盘与 Tab 标题",
        )
        report["rename_flow"] = {
            "old_md_removed": not target_note.exists(),
            "new_md_exists": renamed_file.is_file(),
            "content_unchanged": renamed_file.read_bytes() == raw_bytes,
            "tab_title_updated": d1.has_button("冒烟改名") and d1.has_button("冒烟改名.md"),
        }

        # 预置同名 trash 文件验证时间戳后缀防覆盖
        trash_dir = smoke_root / "trash"
        trash_dir.mkdir(parents=True, exist_ok=True)
        pre_trash = trash_dir / "冒烟改名.md"
        pre_trash.write_text("预置 trash 文件内容不得覆盖", encoding="utf-8")

        d1.invoke_name("冒烟改名.md")  # 确保 SelectedNote 指向被删笔记
        time.sleep(0.5)
        d1.invoke_id("DeleteNoteButton")
        wait_until(lambda: "CLICKED_DIALOG" in d1.call("dialog-button", name="移入 trash", title="删除确认"), 10, "删除确认弹窗点击移入 trash")

        wait_until(lambda: not renamed_file.exists() and not d1.has_button("冒烟改名"), 10, "删除后原文件与打开 Tab 均移除")
        trash_new_files = [p for p in trash_dir.glob("*.md") if p.name != pre_trash.name]
        report["delete_flow"] = {
            "source_md_removed": not renamed_file.exists(),
            "open_tab_closed": not d1.has_button("冒烟改名"),
            "removed_from_list": not d1.has_button("冒烟改名.md"),
            "preexisting_trash_preserved": pre_trash.read_text(encoding="utf-8") == "预置 trash 文件内容不得覆盖",
            "new_trash_file_with_timestamp_suffix": len(trash_new_files) == 1 and trash_new_files[0].name != pre_trash.name,
            "trash_content_matches_saved": len(trash_new_files) == 1 and trash_new_files[0].read_text(encoding="utf-8") == typed_body,
        }

        # ---------- 进程 1：2 秒防抖落盘后强杀 -> 进程 2 恢复 ----------
        d1.set_value("NewNoteNameBox", "崩溃草稿")
        d1.invoke_id("NewNoteButton")
        crash_md = smoke_root / "notes" / selected_month / "崩溃草稿.md"
        wait_until(lambda: crash_md.is_file() and d1.has_button("崩溃草稿"), 10, "新建崩溃测试笔记并打开")
        crash_draft_text = "强杀前未保存正文Killer123"
        d1.type_into_editor(crash_draft_text)
        wait_until(lambda: d1.has_button("崩溃草稿*"), 5, "崩溃测试笔记标脏 *")

        draft_file = smoke_root / "data" / "draft-cache.json"
        wait_until(
            lambda: draft_file.is_file() and crash_draft_text in draft_file.read_text(encoding="utf-8"),
            15,
            "等待 2 秒防抖将脏草稿写入 data/draft-cache.json",
        )
        pre_crash_json_text = draft_file.read_text(encoding="utf-8")
        report["debounce_before_crash"] = {
            "draft_cache_contains_dirty_text": crash_draft_text in pre_crash_json_text,
            "draft_cache_uses_relative_path": f"{selected_month}/崩溃草稿.md" in pre_crash_json_text,
            "draft_cache_no_absolute_root": str(smoke_root).lower() not in pre_crash_json_text.lower(),
            "original_md_not_autosaved": crash_md.read_bytes() == b"",
        }

        p1.kill()
        crash_exit_code = p1.wait(timeout=10)
        report["forced_kill_exit_code"] = crash_exit_code

        p2, d2, hwnd2 = launch_and_ready(smoke_exe, smoke_root, driver_path)
        procs.append(p2)
        wait_until(lambda: d2.has_button("崩溃草稿*"), 10, "强杀重启后恢复带 * 的脏草稿 Tab")
        d2.invoke_name("崩溃草稿*")
        time.sleep(0.4)
        restored_crash_clip = d2.select_all_copy_clipboard()
        crash_md_bytes_before_save = crash_md.read_bytes()
        d2.invoke_id("SaveActiveButton")
        wait_until(lambda: crash_md.read_bytes().decode("utf-8") == crash_draft_text, 8, "恢复草稿手动保存写回 .md")

        report["crash_restart_recovery"] = {
            "dirty_tab_restored_with_star": d2.has_button("崩溃草稿"),
            "clipboard_exact_restored_text": restored_crash_clip == crash_draft_text,
            "md_not_written_on_startup": crash_md_bytes_before_save == b"",
            "manual_save_writes_exact_text": crash_md.read_text(encoding="utf-8") == crash_draft_text,
            "tab_star_cleared_after_manual_save": d2.has_button("崩溃草稿") and not d2.has_button("崩溃草稿*"),
        }

        # ---------- 进程 2：未等防抖立即正常退出全量写 -> 进程 3 恢复全部与激活项 ----------
        d2.set_value("NewNoteNameBox", "退出干净")
        d2.invoke_id("NewNoteButton")
        clean_exit_md = smoke_root / "notes" / selected_month / "退出干净.md"
        wait_until(lambda: clean_exit_md.is_file() and d2.has_button("退出干净"), 10, "新建干净退出 Tab")

        d2.set_value("NewNoteNameBox", "退出脏")
        d2.invoke_id("NewNoteButton")
        dirty_exit_md = smoke_root / "notes" / selected_month / "退出脏.md"
        wait_until(lambda: dirty_exit_md.is_file() and d2.has_button("退出脏"), 10, "新建脏退出 Tab")
        exit_draft_text = "正常退出全量写入XYZ999"
        d2.type_into_editor(exit_draft_text)
        wait_until(lambda: d2.has_button("退出脏*"), 4, "退出脏 Tab 标脏")

        # 立即 WM_CLOSE（不等待 2 秒防抖），退出流程应完整写入缓存
        t_close = time.perf_counter()
        user32.PostMessageW(wintypes.HWND(int(hwnd2)), WM_CLOSE, 0, 0)
        exit_code2 = p2.wait(timeout=20)
        close_elapsed = time.perf_counter() - t_close
        time.sleep(0.3)

        exit_json_text = draft_file.read_text(encoding="utf-8")
        exit_state = json.loads(exit_json_text)
        dirty_entry = next((t for t in exit_state.get("Tabs", []) if t.get("RelativePath", "").endswith("退出脏.md")), None)
        clean_entry = next((t for t in exit_state.get("Tabs", []) if t.get("RelativePath", "").endswith("退出干净.md")), None)

        report["normal_exit_full_write"] = {
            "exit_code": exit_code2,
            "elapsed_seconds": round(close_elapsed, 3),
            "graceful_log": "应用正常退出，退出码=0" in read_log(smoke_root),
            "draft_cache_not_cleared_after_exit": draft_file.stat().st_size > 0 and dirty_entry is not None,
            "dirty_draft_content_complete": bool(dirty_entry and exit_draft_text in (dirty_entry.get("DraftContent") or "")),
            "dirty_flag_kept": bool(dirty_entry and dirty_entry.get("IsDirty") is True),
            "clean_open_tab_record_kept": bool(clean_entry and clean_entry.get("IsDirty") is False),
            "active_note_relative_path": exit_state.get("ActiveNoteRelativePath"),
            "original_dirty_md_not_autosaved": dirty_exit_md.read_bytes() == b"",
        }

        p3, d3, hwnd3 = launch_and_ready(smoke_exe, smoke_root, driver_path)
        procs.append(p3)
        wait_until(lambda: d3.has_button("退出干净") and d3.has_button("退出脏*"), 10, "正常退出后重启恢复干净与脏 Tab")
        # 激活项应为退出脏*：直接读取当前编辑器全选内容无需先点 Tab
        restored_exit_clip = d3.select_all_copy_clipboard()
        report["graceful_restart_recovery"] = {
            "clean_tab_present": d3.has_button("退出干净"),
            "dirty_tab_present_with_star": d3.has_button("退出脏*"),
            "active_tab_restored_content_matches": restored_exit_clip == exit_draft_text,
        }

        # 再次正常退出验证绝不清空缓存
        user32.PostMessageW(wintypes.HWND(int(hwnd3)), WM_CLOSE, 0, 0)
        exit_code3 = p3.wait(timeout=20)
        report["second_normal_exit_keeps_drafts"] = {
            "exit_code": exit_code3,
            "draft_cache_still_nonempty": draft_file.stat().st_size > 0 and exit_draft_text in draft_file.read_text(encoding="utf-8"),
        }

    finally:
        for p in procs:
            if p.poll() is None:
                p.kill()
                try:
                    p.wait(timeout=10)
                except Exception:
                    pass
        shutil.rmtree(smoke_root, ignore_errors=True)
        try:
            driver_path.unlink(missing_ok=True)
        except Exception:
            pass

    # 发布目录与开发基准模型清洁核对
    report["smoke_root_cleaned"] = not smoke_root.exists()
    report["publish_runtime_dirs_cleaned"] = all(not (publish_dir / sub).exists() for sub in RUNTIME_DIRS)
    report["publish_models_dir_absent"] = not (publish_dir / "models").exists()
    report["dev_baseline_model_still_valid"] = all(
        (dev_model_dir / name).stat().st_size == size and hashlib.sha256((dev_model_dir / name).read_bytes()).hexdigest() == sha
        for name, (size, sha) in EXPECTED_MODEL.items()
    )
    report["publish_forbidden_files_after"] = [
        p.name for p in publish_dir.rglob("*") if p.is_file() and p.name in {"model.onnx", "tokenizer.json", "bge_baseline.json", "generate_baseline.py"}
    ]

    c1 = report.get("create_in_selected_month", {})
    e1 = report.get("edit_dirty", {})
    s1 = report.get("ctrl_s_save", {})
    r1 = report.get("rename_flow", {})
    del1 = report.get("delete_flow", {})
    dc = report.get("debounce_before_crash", {})
    cr = report.get("crash_restart_recovery", {})
    ne = report.get("normal_exit_full_write", {})
    gr = report.get("graceful_restart_recovery", {})
    sn = report.get("second_normal_exit_keeps_drafts", {})

    report["passed"] = bool(
        not report["publish_forbidden_files_before"]
        and not report["publish_forbidden_files_after"]
        and c1.get("created_in_selected_month_not_default")
        and c1.get("list_refreshed")
        and e1.get("dirty_star_shown") and e1.get("md_still_empty_before_save")
        and s1.get("utf8_no_bom") and s1.get("content_matches") and s1.get("star_cleared")
        and report.get("manual_refresh_keeps_note_in_list")
        and r1.get("old_md_removed") and r1.get("new_md_exists") and r1.get("content_unchanged") and r1.get("tab_title_updated")
        and del1.get("source_md_removed") and del1.get("open_tab_closed") and del1.get("removed_from_list")
        and del1.get("preexisting_trash_preserved") and del1.get("new_trash_file_with_timestamp_suffix") and del1.get("trash_content_matches_saved")
        and dc.get("draft_cache_contains_dirty_text") and dc.get("draft_cache_uses_relative_path") and dc.get("draft_cache_no_absolute_root") and dc.get("original_md_not_autosaved")
        and report.get("forced_kill_exit_code") != 0
        and cr.get("dirty_tab_restored_with_star") and cr.get("clipboard_exact_restored_text") and cr.get("md_not_written_on_startup") and cr.get("manual_save_writes_exact_text")
        and ne.get("exit_code") == 0 and ne.get("graceful_log") and ne.get("draft_cache_not_cleared_after_exit")
        and ne.get("dirty_draft_content_complete") and ne.get("dirty_flag_kept") and ne.get("clean_open_tab_record_kept")
        and ne.get("active_note_relative_path", "").endswith("退出脏.md") and ne.get("original_dirty_md_not_autosaved")
        and gr.get("clean_tab_present") and gr.get("dirty_tab_present_with_star") and gr.get("active_tab_restored_content_matches")
        and sn.get("exit_code") == 0 and sn.get("draft_cache_still_nonempty")
        and report["smoke_root_cleaned"] and report["publish_runtime_dirs_cleaned"] and report["publish_models_dir_absent"]
        and report["dev_baseline_model_still_valid"]
    )

    result_path = Path(tempfile.gettempdir()) / "mynote-m2-publish-smoke-result.json"
    result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print(f"[INFO] 结果 JSON：{result_path}")
    print("[PASS] M2 发布进程级端到端冒烟全部通过" if report["passed"] else "[FAIL] M2 发布冒烟存在未通过项")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
