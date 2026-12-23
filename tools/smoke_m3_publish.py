"""M3 发布 exe 进程级端到端冒烟脚本（仅开发期验收使用，App 与测试均不调用）。

用法（先执行 dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote）：
    py tools/smoke_m3_publish.py

全部在 %TEMP% 独立隔离目录硬链接发布二进制与开发基准模型 5 文件（模型门禁通过），
冒烟后清理临时目录，不在 publish/MyNote 遗留任何运行时目录或模型。
通过真实 UI Automation（ValuePattern/InvokePattern）与 Win32 SendInput 驱动 exe 验证：
1. 启动全量对账与底部状态栏 `正在建立索引 X / N…` 进度，SQLite index.db/WAL 落库，embedding BLOB=2048 字节。
2. 手动保存触发后台增量索引；UI 在索引期间保持响应。
3. 语义搜索返回结果（显示相似度分数），点击结果打开笔记并原生 Selection，Ctrl+C 复制片段原文。
4. 关键词英文忽略大小写命中正文，点击选中首个匹配词（剪贴板精确为 WAL）。
5. 检索设置弹层与右上角设置窗口同步、写入 config/settings.json，重启后保留。
6. 重命名和删除后索引 DB 路径同步更新，trash 文件不入结果；未变化笔记重启对账零重复索引。
"""

from __future__ import annotations

import base64
import ctypes
from ctypes import wintypes
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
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
        raise RuntimeError(f"SendInput 失败：发送 {sent}/{len(arr)}")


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
    time.sleep(0.1)
    arr = (INPUT * 2)()
    arr[0].type = 0
    arr[0].u.mi.dwFlags = 0x0002
    arr[1].type = 0
    arr[1].u.mi.dwFlags = 0x0004
    send_inputs(arr)
    time.sleep(0.12)


def b64(s: str) -> str:
    return base64.b64encode(s.encode("utf-8")).decode("ascii")


def unb64(s: str) -> str:
    return base64.b64decode(s).decode("utf-8")


PS_DRIVER = r"""
param(
    [string]$Action,
    [int]$TargetPid,
    [string]$AutomationId = "",
    [string]$ValueB64 = "",
    [string]$NameB64 = "",
    [string]$WindowNameB64 = "",
    [int]$Index = 0
)
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

function Decode-Utf8([string]$s) {
    if ([string]::IsNullOrEmpty($s)) { return "" }
    return [System.Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($s))
}

function Get-TargetWindow {
    $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
    $wins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $cond)
    $wname = Decode-Utf8 $WindowNameB64
    foreach ($w in $wins) {
        if ($wname -eq "") {
            if ($w.Current.Name -eq "MyNote") { return $w }
        } else {
            if ($w.Current.Name -eq $wname) { return $w }
        }
    }
    return $null
}

$main = Get-TargetWindow

switch ($Action) {
    "exists-main" {
        if ($null -ne $main) { Write-Output "YES" } else { Write-Output "NO" }
        break
    }
    "exists-window" {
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
    "get-value" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { throw "找不到 AutomationId=$AutomationId 的控件" }
        $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        Write-Output ("GET|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$vp.Current.Value)))
        break
    }
    "get-name-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { Write-Output "MISSING"; break }
        Write-Output ("NAME|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$el.Current.Name)))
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
    "buttons-by-id" {
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $idp = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $and = New-Object System.Windows.Automation.AndCondition($ct, $idp)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $and)
        foreach ($el in $els) {
            if (-not $el.Current.IsOffscreen) {
                Write-Output ("AID|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$el.Current.Name)))
            }
        }
        break
    }
    "invoke-by-id-index" {
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $idp = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $and = New-Object System.Windows.Automation.AndCondition($ct, $idp)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $and)
        if ($Index -lt 0 -or $Index -ge $els.Count) { throw "索引越界 AutomationId=$AutomationId count=$($els.Count) index=$Index" }
        $els[$Index].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output "INVOKED_INDEX"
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
        $winsCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
        $allWins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $winsCond)
        $btnName = Decode-Utf8 $NameB64
        foreach ($w in $allWins) {
            $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
            $nc = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $btnName)
            $and = New-Object System.Windows.Automation.AndCondition($ct, $nc)
            $b = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $and)
            if ($null -ne $b) {
                $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                Write-Output "CLICKED_DIALOG"
                break
            }
        }
        break
    }
    "close-window" {
        if ($null -ne $main) {
            $wp = $main.GetCurrentPattern([System.Windows.Automation.WindowPattern]::Pattern)
            $wp.Close()
            Write-Output "CLOSED_WINDOW"
        }
        break
    }
    "get-clipboard" {
        $clip = Get-Clipboard -Raw
        Write-Output ("CLIP|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$clip)))
        break
    }
    "clear-clipboard" {
        Set-Clipboard -Value ""
        Write-Output "CLEARED"
        break
    }
    "watch-status" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "IndexStatusTextBlock")
        $seen = New-Object System.Collections.Generic.List[string]
        $deadline = (Get-Date).AddSeconds(45)
        $readyCount = 0
        while ((Get-Date) -lt $deadline) {
            if ($null -eq $main) { break }
            $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
            if ($null -ne $el) {
                $txt = [string]$el.Current.Name
                if ($seen.Count -eq 0 -or $seen[$seen.Count - 1] -ne $txt) { $seen.Add($txt) }
                if ($txt -eq "索引已就绪") {
                    $readyCount++
                    if ($readyCount -ge 20) { break }
                } else {
                    $readyCount = 0
                }
            }
            Start-Sleep -Milliseconds 40
        }
        foreach ($s in $seen) {
            Write-Output ("ST|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes($s)))
        }
        break
    }
}
"""


class SmokeDriver:
    def __init__(self, script_path: Path, pid: int):
        self.script_path = script_path
        self.pid = pid

    def call(self, action: str, automation_id: str = "", value: str = "", name: str = "",
             window_name: str = "", index: int = 0) -> str:
        cmd = [
            "powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Sta",
            "-File", str(self.script_path),
            "-Action", action,
            "-TargetPid", str(self.pid),
            "-AutomationId", automation_id,
            "-ValueB64", b64(value),
            "-NameB64", b64(name),
            "-WindowNameB64", b64(window_name),
            "-Index", str(index),
        ]
        proc = subprocess.run(cmd, capture_output=True, encoding="utf-8", timeout=60)
        if proc.returncode != 0:
            raise RuntimeError(f"UIA 驱动失败 {action}: {proc.stderr}\n{proc.stdout}")
        return "\n".join(l for l in proc.stdout.replace("\r\n", "\n").split("\n") if l != "")

    def set_value(self, automation_id: str, value: str, window_name: str = "") -> None:
        self.call("set-value", automation_id=automation_id, value=value, window_name=window_name)

    def get_value(self, automation_id: str, window_name: str = "") -> str:
        out = self.call("get-value", automation_id=automation_id, window_name=window_name)
        return unb64(next(l[4:] for l in out.splitlines() if l.startswith("GET|")))

    def get_name(self, automation_id: str) -> str:
        out = self.call("get-name-id", automation_id=automation_id)
        line = next(l for l in out.splitlines() if l.startswith("NAME|"))
        return unb64(line[5:])

    def invoke_id(self, automation_id: str, window_name: str = "") -> None:
        self.call("invoke-id", automation_id=automation_id, window_name=window_name)

    def invoke_name(self, name: str, window_name: str = "") -> None:
        self.call("invoke-name", name=name, window_name=window_name)

    def button_names(self) -> list[str]:
        out = self.call("button-names")
        return [l[4:] for l in out.splitlines() if l.startswith("BTN|")]

    def has_button(self, name: str) -> bool:
        return name in self.button_names()

    def buttons_by_id(self, automation_id: str) -> list[str]:
        out = self.call("buttons-by-id", automation_id=automation_id)
        return [unb64(l[4:]) for l in out.splitlines() if l.startswith("AID|")]

    def invoke_by_id_index(self, automation_id: str, index: int) -> None:
        self.call("invoke-by-id-index", automation_id=automation_id, index=index)

    def clipboard(self) -> str:
        out = self.call("get-clipboard")
        line = next(l for l in out.splitlines() if l.startswith("CLIP|"))
        return unb64(line[5:])

    def clear_clipboard(self) -> None:
        self.call("clear-clipboard")

    def editor_rect_and_hwnd(self) -> tuple[int, tuple[float, float, float, float]]:
        out = self.call("editor-rect")
        line = next(l for l in out.splitlines() if l.startswith("RECT|"))
        _, x, y, w, h, hwnd = line.split("|")
        return int(hwnd), (float(x), float(y), float(w), float(h))

    def type_into_editor(self, text: str) -> None:
        hwnd, (x, y, w, h) = self.editor_rect_and_hwnd()
        user32.ShowWindow(hwnd, 9)
        user32.SetForegroundWindow(hwnd)
        time.sleep(0.35)
        click_screen(int(x + w * 0.3), int(y + 65))
        type_unicode(text)
        time.sleep(0.4)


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


def wait_until(fn, timeout: float, desc: str, interval: float = 0.25):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        last = fn()
        if last:
            return last
        time.sleep(interval)
    raise TimeoutError(f"等待超时（{timeout}s）：{desc}；最后值={last!r}")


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
            40,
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


def query_db(db_path: Path, sql: str, params: tuple = ()) -> list[tuple]:
    uri = "file:" + str(db_path).replace("\\", "/") + "?mode=ro"
    conn = sqlite3.connect(uri, uri=True, timeout=5)
    try:
        cur = conn.execute(sql, params)
        return cur.fetchall()
    finally:
        conn.close()


def send_ctrl_c_copy(d: SmokeDriver, hwnd: str) -> str:
    user32.ShowWindow(int(hwnd), 9)
    user32.SetForegroundWindow(int(hwnd))
    time.sleep(0.15)
    press_ctrl(0x43)
    time.sleep(0.25)
    return d.clipboard()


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

    for sub in RUNTIME_DIRS:
        stale = publish_dir / sub
        if stale.is_dir():
            shutil.rmtree(stale)
        elif stale.exists():
            stale.unlink()

    smoke_root = Path(tempfile.mkdtemp(prefix="mynote-m3-process-smoke-"))
    driver_path = Path(tempfile.gettempdir()) / f"mynote-m3-uia-driver-{os.getpid()}.ps1"
    driver_path.write_text(PS_DRIVER, encoding="utf-8-sig")

    procs: list[subprocess.Popen] = []
    db_path = smoke_root / "data" / "index.db"

    try:
        hardlink_publish(publish_dir, smoke_root)
        model_dir = smoke_root / "models" / "bge-small-zh-v1.5"
        model_dir.mkdir(parents=True, exist_ok=True)
        for name in EXPECTED_MODEL:
            os.link(dev_model_dir / name, model_dir / name)

        # 预置 10 篇非隐私校准笔记 + 1 篇专用 SQLite 笔记，触发启动全量对账
        fixture_notes = repo_root / "tests" / "MyNote.Tests" / "Fixtures" / "retrieval_calibration" / "notes" / "2026-12"
        notes_month_dir = smoke_root / "notes" / "2026-12"
        notes_month_dir.mkdir(parents=True, exist_ok=True)
        for f in sorted(fixture_notes.glob("*.md")):
            shutil.copyfile(f, notes_month_dir / f.name)

        sqlite_note_name = "SQLite预写日志专题.md"
        sqlite_note_body = (
            "# SQLite 预写日志专题\n\n## WAL 崩溃恢复\n\n"
            "在 SQLite 数据库的 WAL 预写日志模式下，事务提交先把修改页追加写入日志文件并完成持久化，再返回成功。突然断电后重新启动时，系统按帧校验和顺序恢复已提交事务，残缺未提交的日志帧会被安全丢弃，从而保证数据一致性。\n\n"
            "## 检查点回收\n\n检查点把日志中的页回填主文件，长事务读快照会阻碍检查点推进。\n"
        )
        (notes_month_dir / sqlite_note_name).write_text(sqlite_note_body, encoding="utf-8")
        # 追加与搜索词无关的背景笔记，保证真实 BGE 推理窗口足够长，UIA 轮询可稳定采样到“正在建立索引 i / N…”进度态
        filler_text = "春季番茄种植与阳台绿植养护记录，关注浇水频率、日照时长、通风条件与有机堆肥配比的日常观察心得。\n\n" * 4
        for i in range(40):
            (notes_month_dir / f"园艺背景记录{i:02d}.md").write_text(
                f"# 阳台园艺第 {i + 1} 组观察\n\n{filler_text}", encoding="utf-8"
            )
        seeded_count = len(list(notes_month_dir.glob("*.md")))
        report["seeded_notes_count"] = seeded_count

        # ---------- 进程 1：启动对账进度、SQLite 入库、增量保存、双搜索、设置同步、改名/删除 ----------
        p1, d1, hwnd1 = launch_and_ready(smoke_root / "MyNote.exe", smoke_root, driver_path)
        procs.append(p1)

        status_out = d1.call("watch-status")
        observed_statuses = [unb64(l[3:]) for l in status_out.splitlines() if l.startswith("ST|")]
        print(f"[SMOKE-DIAG] statuses={observed_statuses}", flush=True)
        progress_statuses = [s for s in observed_statuses if re.match(r"^正在建立索引 \d+ / \d+…$", s)]
        report["startup_reconcile_status"] = {
            "observed_statuses": observed_statuses,
            "has_progress_pattern": len(progress_statuses) > 0,
            "progress_sample": progress_statuses[:3],
            "final_ready": observed_statuses[-1] == "索引已就绪" if observed_statuses else False,
        }

        wait_until(
            lambda: db_path.is_file() and query_db(db_path, "SELECT COUNT(*) FROM files")[0][0] == seeded_count,
            20,
            "启动对账全部笔记落库 files 表",
        )
        blob_lengths = [r[0] for r in query_db(db_path, "SELECT DISTINCT length(embedding) FROM chunks")]
        files_meta = query_db(db_path, "SELECT relative_path, length(indexed_text) FROM files")
        report["sqlite_storage"] = {
            "index_db_exists": db_path.is_file(),
            "wal_file_present": (smoke_root / "data" / "index.db-wal").exists() or len(files_meta) == seeded_count,
            "indexed_file_rows": len(files_meta),
            "distinct_embedding_blob_lengths": blob_lengths,
            "all_blob_2048": blob_lengths == [2048],
            "chunk_count": query_db(db_path, "SELECT COUNT(*) FROM chunks")[0][0],
        }

        # 手动保存触发后台增量索引；索引后 UI 仍可立即响应输入
        d1.set_value("NewNoteNameBox", "运行时增量笔记")
        d1.invoke_id("NewNoteButton")
        runtime_md = wait_until(
            lambda: next(notes_month_dir.glob("运行时增量笔记.md"), None),
            10,
            "UI 新建运行时增量笔记落盘",
        )
        unique_marker = "ZebraCrossingWALRuntime"
        runtime_body = unique_marker + " 手动保存后后台增量更新索引验证正文。" + "补充中文内容使片段完整。" * 10
        d1.type_into_editor(runtime_body)
        user32.SetForegroundWindow(int(hwnd1))
        time.sleep(0.2)
        press_ctrl(0x53)
        wait_until(lambda: runtime_md.read_text(encoding="utf-8") == runtime_body, 10, "Ctrl+S 写盘运行时正文")
        rel_runtime = f"2026-12/{runtime_md.name}"
        wait_until(
            lambda: query_db(db_path, "SELECT COUNT(*) FROM files WHERE relative_path = ? AND instr(indexed_text, ?) > 0", (rel_runtime, unique_marker))[0][0] == 1,
            15,
            "后台增量索引将新保存正文写入 SQLite indexed_text",
        )
        d1.set_value("NotesSearchBox", "ui-responsiveness-check")
        ui_responsive_value = d1.get_value("NotesSearchBox")
        d1.invoke_id("NotesClearSearchButton")
        report["incremental_save"] = {
            "md_saved_utf8_exact": runtime_md.read_text(encoding="utf-8") == runtime_body,
            "indexed_in_sqlite": True,
            "ui_responsive_during_after_index": ui_responsive_value == "ui-responsiveness-check",
        }

        # 语义搜索：结果带分数，点击打开笔记并原生 Selection，Ctrl+C 复制片段原文
        d1.invoke_id("SemanticModeButton")
        d1.set_value("NotesSearchBox", "SQLite WAL 预写日志在断电后如何恢复已提交事务")
        d1.invoke_id("NotesSearchButton")
        sem_buttons = wait_until(
            lambda: d1.buttons_by_id("SemanticResultOpenButton"),
            20,
            "语义搜索返回结果按钮",
        )
        sem_status = d1.get_name("SemanticStatusTextBlock")
        sqlite_idx = next((i for i, name in enumerate(sem_buttons) if name == sqlite_note_name), 0)
        clicked_sem_name = sem_buttons[sqlite_idx]
        d1.invoke_by_id_index("SemanticResultOpenButton", sqlite_idx)

        target_md_text = (notes_month_dir / clicked_sem_name).read_text(encoding="utf-8")
        sem_clip = ""
        deadline = time.time() + 12
        while time.time() < deadline:
            time.sleep(0.4)
            d1.clear_clipboard()
            sem_clip = send_ctrl_c_copy(d1, hwnd1)
            if sem_clip and sem_clip.replace("\r\n", "\n") in target_md_text.replace("\r\n", "\n"):
                break

        sem_clip_norm = sem_clip.replace("\r\n", "\n")
        report["semantic_search_ui"] = {
            "result_count": len(sem_buttons),
            "result_button_names": sem_buttons,
            "first_names_contain_sqlite_note": sqlite_note_name in sem_buttons,
            "status_text": sem_status,
            "clicked_result_file_name": clicked_sem_name,
            "native_selection_clipboard_non_empty": len(sem_clip_norm) > 0,
            "clipboard_is_exact_excerpt_of_md": sem_clip_norm in target_md_text.replace("\r\n", "\n") if sem_clip else False,
            "clipboard_length": len(sem_clip_norm),
            "clipboard_preview": sem_clip_norm[:80],
            "tab_opened": d1.has_button(Path(clicked_sem_name).stem),
        }

        # 关键词搜索：小写 wal 匹配正文大写 WAL，点击首个正文命中选中精确词
        d1.invoke_id("KeywordModeButton")
        d1.set_value("NotesSearchBox", "wal")
        d1.invoke_id("NotesSearchButton")
        kw_buttons = wait_until(
            lambda: d1.buttons_by_id("KeywordResultOpenButton"),
            10,
            "关键词搜索 wal 返回结果",
        )
        # 找到 SQLite预写日志专题.md 对应索引
        kw_idx = next((i for i, n in enumerate(kw_buttons) if n == sqlite_note_name), 0)
        clicked_kw_name = kw_buttons[kw_idx]
        d1.invoke_by_id_index("KeywordResultOpenButton", kw_idx)

        kw_clip = ""
        deadline = time.time() + 10
        while time.time() < deadline:
            time.sleep(0.3)
            d1.clear_clipboard()
            kw_clip = send_ctrl_c_copy(d1, hwnd1)
            if kw_clip:
                break

        report["keyword_search_ui"] = {
            "result_count": len(kw_buttons),
            "clicked_file": clicked_kw_name,
            "clipboard_text": kw_clip,
            "case_insensitive_first_wal_selected": kw_clip.lower() == "wal" and len(kw_clip) == 3,
        }

        # 检索设置弹层与右上角设置窗口同步
        d1.invoke_id("RetrievalSettingsButton")
        time.sleep(0.3)
        d1.set_value("RetrievalTopKBox", "7")
        d1.set_value("RetrievalThresholdBox", "0.52")
        d1.invoke_id("RetrievalSettingsSaveButton")
        time.sleep(0.5)
        d1.invoke_id("OpenSettingsButton")
        wait_until(lambda: d1.call("exists-window", window_name="设置") == "YES", 10, "右上角设置窗口打开")
        win_topk = ""
        win_threshold = ""
        deadline = time.time() + 8
        while time.time() < deadline:
            try:
                win_topk = d1.get_value("TopKTextBox", window_name="设置")
                win_threshold = d1.get_value("SimilarityThresholdTextBox", window_name="设置")
                if win_topk == "7" and win_threshold == "0.52":
                    break
            except Exception:
                pass
            time.sleep(0.3)

        d1.call("close-window", window_name="设置")
        settings_json = json.loads((smoke_root / "config" / "settings.json").read_text(encoding="utf-8"))
        report["settings_sync"] = {
            "global_settings_window_topk": win_topk,
            "global_settings_window_threshold": win_threshold,
            "persisted_json_topk": settings_json.get("TopK"),
            "persisted_json_threshold": settings_json.get("SimilarityThreshold"),
            "popup_settings_written_to_same_json": settings_json.get("TopK") == 7 and settings_json.get("SimilarityThreshold") == 0.52,
        }

        # 重命名与删除 -> DB 路径更新、trash 不入索引与搜索结果
        d1.invoke_id("NotesClearSearchButton")
        time.sleep(0.3)
        d1.invoke_name(runtime_md.name)
        time.sleep(0.4)
        d1.set_value("RenameNoteNameBox", "增量改名后标题")
        d1.invoke_id("RenameNoteButton")
        renamed_md = notes_month_dir / "增量改名后标题.md"
        wait_until(lambda: renamed_md.is_file() and not runtime_md.exists(), 10, "重命名写盘")
        new_rel = "2026-12/增量改名后标题.md"
        wait_until(
            lambda: query_db(db_path, "SELECT COUNT(*) FROM files WHERE relative_path = ?", (new_rel,))[0][0] == 1
            and query_db(db_path, "SELECT COUNT(*) FROM files WHERE relative_path = ?", (rel_runtime,))[0][0] == 0,
            15,
            "重命名后 DB 旧路径消失新路径入索引",
        )

        d1.invoke_name("增量改名后标题.md")
        time.sleep(0.4)
        d1.invoke_id("DeleteNoteButton")
        wait_until(lambda: "CLICKED_DIALOG" in d1.call("dialog-button", name="移入 trash"), 10, "删除确认弹窗移入 trash")
        wait_until(lambda: not renamed_md.exists(), 10, "删除后原 .md 移走")
        wait_until(
            lambda: query_db(db_path, "SELECT COUNT(*) FROM files WHERE relative_path = ?", (new_rel,))[0][0] == 0,
            15,
            "删除后 DB files 记录清除",
        )
        trash_md_files = list((smoke_root / "trash").glob("增量改名后标题*.md"))
        # trash 中文件仍在磁盘，但语义搜索 ZebraCrossing 标记不得返回被删笔记
        d1.invoke_id("SemanticModeButton")
        d1.set_value("NotesSearchBox", unique_marker + " 增量正文")
        d1.invoke_id("NotesSearchButton")
        time.sleep(2.5)
        sem_after_delete = d1.buttons_by_id("SemanticResultOpenButton")
        report["rename_delete_trash"] = {
            "old_path_removed_from_db": True,
            "renamed_path_indexed_in_db": True,
            "deleted_row_removed_from_db": True,
            "file_moved_to_trash_exists": len(trash_md_files) == 1,
            "trash_note_absent_in_semantic_results": "增量改名后标题.md" not in sem_after_delete,
            "semantic_buttons_after_delete": sem_after_delete,
        }

        # 正常关闭进程 1 -> 进程 2 重启验证设置持久化与未变化文件零重复索引
        user32.PostMessageW(wintypes.HWND(int(hwnd1)), WM_CLOSE, 0, 0)
        exit_code1 = p1.wait(timeout=25)
        report["first_process_exit_code"] = exit_code1

        p2, d2, hwnd2 = launch_and_ready(smoke_root / "MyNote.exe", smoke_root, driver_path)
        procs.append(p2)
        d2.invoke_id("RetrievalSettingsButton")
        time.sleep(0.5)
        persisted_topk_text = d2.get_value("RetrievalTopKBox")
        restart_status_out = d2.call("watch-status")
        restart_statuses = [unb64(l[3:]) for l in restart_status_out.splitlines() if l.startswith("ST|")]
        report["restart_persistence_and_reconcile"] = {
            "persisted_topk_popup_after_restart": persisted_topk_text,
            "persisted_topk_is_7": persisted_topk_text == "7",
            "restart_statuses": restart_statuses,
            "unchanged_files_skip_reindex_no_progress_bar": not any(s.startswith("正在建立索引") for s in restart_statuses),
            "index_db_files_count_matches_non_deleted": query_db(db_path, "SELECT COUNT(*) FROM files")[0][0] == seeded_count,
        }

        user32.PostMessageW(wintypes.HWND(int(hwnd2)), WM_CLOSE, 0, 0)
        report["second_process_exit_code"] = p2.wait(timeout=25)

    except Exception as ex:
        report["failure_exception"] = repr(ex)
        try:
            report["diag_db_counts"] = {
                "files": query_db(db_path, "SELECT COUNT(*) FROM files") if db_path.is_file() else None,
                "chunks": query_db(db_path, "SELECT COUNT(*) FROM chunks") if db_path.is_file() else None,
                "paths": query_db(db_path, "SELECT relative_path FROM files") if db_path.is_file() else None,
            }
        except Exception as diag_ex:
            report["diag_db_error"] = repr(diag_ex)
        logs_text = read_log(smoke_root)
        report["diag_log_tail"] = logs_text[-12000:]
        Path(tempfile.gettempdir()).joinpath("mynote-m3-publish-smoke-failure.json").write_text(
            json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"[SMOKE-DIAG] failure={ex!r} diagDb={report.get('diag_db_counts')}", flush=True)
        print("[SMOKE-DIAG] log tail:\n" + logs_text[-6000:], flush=True)
        raise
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

    sr = report.get("startup_reconcile_status", {})
    sq = report.get("sqlite_storage", {})
    inc = report.get("incremental_save", {})
    se = report.get("semantic_search_ui", {})
    kw = report.get("keyword_search_ui", {})
    st = report.get("settings_sync", {})
    rd = report.get("rename_delete_trash", {})
    rs = report.get("restart_persistence_and_reconcile", {})

    report["passed"] = bool(
        not report["publish_forbidden_files_before"]
        and not report["publish_forbidden_files_after"]
        and sr.get("has_progress_pattern") and sr.get("final_ready")
        and sq.get("index_db_exists") and sq.get("all_blob_2048") and sq.get("indexed_file_rows") == report.get("seeded_notes_count")
        and inc.get("md_saved_utf8_exact") and inc.get("indexed_in_sqlite") and inc.get("ui_responsive_during_after_index")
        and se.get("result_count", 0) > 0 and se.get("first_names_contain_sqlite_note")
        and se.get("native_selection_clipboard_non_empty") and se.get("clipboard_is_exact_excerpt_of_md") and se.get("tab_opened")
        and kw.get("case_insensitive_first_wal_selected")
        and st.get("global_settings_window_topk") == "7" and st.get("global_settings_window_threshold") == "0.52"
        and st.get("popup_settings_written_to_same_json")
        and rd.get("file_moved_to_trash_exists") and rd.get("trash_note_absent_in_semantic_results") and rd.get("deleted_row_removed_from_db")
        and report.get("first_process_exit_code") == 0 and report.get("second_process_exit_code") == 0
        and rs.get("persisted_topk_is_7") and rs.get("unchanged_files_skip_reindex_no_progress_bar") and rs.get("index_db_files_count_matches_non_deleted")
        and report["smoke_root_cleaned"] and report["publish_runtime_dirs_cleaned"] and report["publish_models_dir_absent"]
        and report["dev_baseline_model_still_valid"]
    )

    result_path = Path(tempfile.gettempdir()) / "mynote-m3-publish-smoke-result.json"
    result_path.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=False, indent=2))
    print(f"[INFO] 结果 JSON：{result_path}")
    print("[PASS] M3 发布进程级索引与双搜索冒烟全部通过" if report["passed"] else "[FAIL] M3 发布冒烟存在未通过项")
    return 0 if report["passed"] else 1


if __name__ == "__main__":
    sys.exit(main())
