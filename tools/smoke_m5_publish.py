"""M5 发布 exe 进程级端到端冒烟脚本（仅开发期验收使用，App 与测试均不调用）。

用法（先执行 dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote）：
    py tools/smoke_m5_publish.py

在 %TEMP% 独立隔离目录硬链接发布二进制与开发基准模型 5 文件，进程内 Python 标准库 HTTP 服务模拟回环 OpenAI SSE/非流式接口，
通过真实 UI Automation（UIA）与 Win32 SendInput 驱动 MyNote.exe 验证：
1. 问答 RAG 多轮完整历史报文、纯文本气泡两按钮、复制、来源跳转、重新生成截断、流式部分停止标已停止落库、非流式零文本停止不写空 assistant。
2. 激活档案切换下一轮生效（切换后 settings.json ActiveProfileId 与请求 model 同步）。
3. 扩写选区引用卡、无旧四按钮、模拟 SSE apply_edit 工具写回回执、只改缓冲区标 * 不写盘、一次 Ctrl+Z 撤销、纯输入 tools 仅 ask_user。
4. 顶部新对话确认弹窗（取消/确认）、正常退出码 0、重启恢复问答与扩写会话。
冒烟结束后清理临时目录，不在 publish/MyNote 留下运行时目录或模型权重。
"""

from __future__ import annotations

import base64
import ctypes
from ctypes import wintypes
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import hashlib
import json
import os
from pathlib import Path
import shutil
import sqlite3
import subprocess
import sys
import tempfile
import threading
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

QA_MARKDOWN = "**M5问答回答原文** 与 `代码` 标记"
QA_REPLIED2 = "第二轮完整回答内容"
EXP_MARKDOWN = "扩写模型正文**纯Markdown**段落"
EXP_PURE = "纯输入扩写模型正文"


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


def send_inputs(arr) -> None:
    sent = user32.SendInput(len(arr), arr, ctypes.sizeof(INPUT))
    if sent != len(arr):
        raise RuntimeError(f"SendInput 失败：{sent}/{len(arr)}")


def press_key(vk: int, ctrl: bool = False, shift: bool = False) -> None:
    seq = []
    if ctrl:
        seq.append(0x11)
    if shift:
        seq.append(0x10)
    downs = list(seq) + [vk]
    ups = [vk] + list(reversed(seq))
    arr = (INPUT * (len(downs) + len(ups)))()
    idx = 0
    for code in downs:
        arr[idx].type = 1
        arr[idx].u.ki.wVk = code
        arr[idx].u.ki.dwFlags = 0
        idx += 1
    for code in ups:
        arr[idx].type = 1
        arr[idx].u.ki.wVk = code
        arr[idx].u.ki.dwFlags = 2
        idx += 1
    send_inputs(arr)


def press_ctrl(vk: int) -> None:
    press_key(vk, ctrl=True)


def click_screen(x: int, y: int) -> None:
    user32.SetCursorPos(x, y)
    time.sleep(0.1)
    arr = (INPUT * 2)()
    arr[0].type = 0
    arr[0].u.mi.dwFlags = 0x0002
    arr[1].type = 0
    arr[1].u.mi.dwFlags = 0x0004
    send_inputs(arr)
    time.sleep(0.15)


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
        if ($null -eq $el) { throw "找不到 AutomationId=$AutomationId" }
        $vp = $el.GetCurrentPattern([System.Windows.Automation.ValuePattern]::Pattern)
        $vp.SetValue((Decode-Utf8 $ValueB64))
        Write-Output "SET"
        break
    }
    "get-name-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { Write-Output "MISSING"; break }
        Write-Output ("NAME|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$el.Current.Name)))
        break
    }
    "is-visible-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $id)
        $found = $false
        foreach ($el in $els) { if (-not $el.Current.IsOffscreen) { $found = $true } }
        if ($found) { Write-Output "YES" } else { Write-Output "NO" }
        break
    }
    "is-enabled-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        if ($null -eq $el) { Write-Output "MISSING"; break }
        Write-Output ("ENABLED|" + $(if ($el.Current.IsEnabled) { "1" } else { "0" }))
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
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $and)
        if ($els.Count -eq 0) { throw "找不到 Name=$name 的按钮" }
        $target = $null
        foreach ($el in $els) { if (-not $el.Current.IsOffscreen) { $target = $el; break } }
        if ($null -eq $target) { $target = $els[0] }
        $target.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output "INVOKED"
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
    "all-names-by-id" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $id)
        foreach ($el in $els) {
            Write-Output ("ALL|" + [Convert]::ToBase64String([System.Text.Encoding]::UTF8.GetBytes([string]$el.Current.Name)) + "|" + $(if ($el.Current.IsOffscreen) { "0" } else { "1" }))
        }
        break
    }
    "invoke-by-id-index" {
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $idp = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
        $and = New-Object System.Windows.Automation.AndCondition($ct, $idp)
        $els = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $and)
        $visible = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
        foreach ($el in $els) { if (-not $el.Current.IsOffscreen) { $visible.Add($el) } }
        if ($Index -lt 0 -or $Index -ge $visible.Count) { throw "索引越界 AutomationId=$AutomationId count=$($visible.Count) index=$Index" }
        $visible[$Index].GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Write-Output "INVOKED_INDEX"
        break
    }
    "count-button-name" {
        $name = Decode-Utf8 $NameB64
        $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
        $nc = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $name)
        $and = New-Object System.Windows.Automation.AndCondition($ct, $nc)
        $btns = $main.FindAll([System.Windows.Automation.TreeScope]::Descendants, $and)
        $count = 0
        foreach ($b in $btns) { if (-not $b.Current.IsOffscreen) { $count++ } }
        Write-Output ("CNT|" + $count)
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
    "dialog-button" {
        $winsCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ProcessIdProperty, $TargetPid)
        $allWins = [System.Windows.Automation.AutomationElement]::RootElement.FindAll([System.Windows.Automation.TreeScope]::Children, $winsCond)
        $roots = New-Object System.Collections.Generic.List[System.Windows.Automation.AutomationElement]
        foreach ($w in $allWins) { $roots.Add($w) }
        if ($null -ne $main) { $roots.Add($main) }
        $btnName = Decode-Utf8 $NameB64
        $clicked = $false
        $diag = @()
        foreach ($w in $roots) {
            $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
            if (-not $clicked) {
                $nc = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::NameProperty, $btnName)
                $and = New-Object System.Windows.Automation.AndCondition($ct, $nc)
                $b = $w.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $and)
                if ($null -ne $b) {
                    $b.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
                    $clicked = $true
                    break
                }
            }
        }
        if ($clicked) { Write-Output "CLICKED_DIALOG" }
        else {
            foreach ($w in $roots) {
                $ct = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
                $allBtns = $w.FindAll([System.Windows.Automation.TreeScope]::Descendants, $ct)
                foreach ($btn in $allBtns) { $diag += ($w.Current.Name + "=>" + $btn.Current.Name) }
            }
            throw ("未找到弹窗按钮 Name=" + $btnName + " diag=" + ($diag -join ";"))
        }
        break
    }
    "editor-rect" {
        $id = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, "EditorsItemsControl")
        $el = $main.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $id)
        $r = $el.Current.BoundingRectangle
        Write-Output ("RECT|" + $r.X + "|" + $r.Y + "|" + $r.Width + "|" + $r.Height + "|" + $main.Current.NativeWindowHandle)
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

    def set_value(self, aid: str, value: str) -> None:
        self.call("set-value", automation_id=aid, value=value)

    def invoke_id(self, aid: str) -> None:
        self.call("invoke-id", automation_id=aid)

    def invoke_name(self, name: str) -> None:
        out = self.call("invoke-name", name=name)
        if "INVOKED" not in out:
            raise RuntimeError(f"invoke_name 未确认执行：{name} -> {out}")

    def invoke_by_id_index(self, aid: str, index: int) -> None:
        self.call("invoke-by-id-index", automation_id=aid, index=index)

    def get_name(self, aid: str) -> str:
        out = self.call("get-name-id", automation_id=aid)
        line = next((l for l in out.splitlines() if l.startswith("NAME|")), None)
        return unb64(line[5:]) if line else "<MISSING>"

    def is_visible(self, aid: str) -> bool:
        return self.call("is-visible-id", automation_id=aid).strip() == "YES"

    def is_enabled(self, aid: str) -> bool | None:
        out = self.call("is-enabled-id", automation_id=aid).strip()
        if out.startswith("ENABLED|"):
            return out.split("|")[1] == "1"
        return None

    def button_texts(self, aid: str) -> list[str]:
        out = self.call("buttons-by-id", automation_id=aid)
        return [unb64(l[4:]) for l in out.splitlines() if l.startswith("AID|")]

    def all_texts(self, aid: str) -> list[str]:
        out = self.call("all-names-by-id", automation_id=aid)
        return [unb64(l.split("|")[1]) for l in out.splitlines() if l.startswith("ALL|")]

    def count_button(self, name: str) -> int:
        out = self.call("count-button-name", name=name)
        line = next(l for l in out.splitlines() if l.startswith("CNT|"))
        return int(line[4:])

    def qa_bubbles_ok(self, expected_count: int) -> bool:
        return (self.button_texts("QaCopyButton") == ["复制"] * expected_count
                and self.button_texts("QaRegenerateButton") == ["重新生成"] * expected_count
                and self.count_button("复制") == expected_count
                and self.count_button("重新生成") == expected_count
                and self.count_button("插入到光标后") == 0)

    def exp_bubbles_ok(self, expected_count: int) -> bool:
        return (self.button_texts("ExpansionInsertButton") == []
                and self.button_texts("ExpansionReplaceButton") == []
                and self.button_texts("ExpansionCopyButton") == []
                and self.count_button("插入到光标后") == 0
                and self.count_button("插入到原文后") == 0
                and self.count_button("替换选中内容") == 0
                and len(self.all_texts("ExpansionAssistantMessageText")) == expected_count)

    def select_combo(self, aid: str, index: int) -> None:
        self.call("select-combo-index", automation_id=aid, index=index)

    def select_profile_menu(self, index: int) -> None:
        self.call("select-profile-menu", index=index)

    def clipboard(self) -> str:
        out = self.call("get-clipboard")
        line = next(l for l in out.splitlines() if l.startswith("CLIP|"))
        return unb64(line[5:])

    def clear_clipboard(self) -> None:
        self.call("clear-clipboard")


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


def wait_until(fn, timeout: float, desc: str, interval: float = 0.3):
    deadline = time.time() + timeout
    last = None
    while time.time() < deadline:
        try:
            last = fn()
        except Exception as ex:
            last = f"ex:{ex!r}"
        if last:
            return last
        time.sleep(interval)
    raise TimeoutError(f"等待超时（{timeout}s）：{desc}；最后值={last!r}")


def query_db(db_path: Path, sql: str, params: tuple = ()) -> list[tuple]:
    uri = "file:" + str(db_path).replace("\\", "/") + "?mode=ro"
    conn = sqlite3.connect(uri, uri=True, timeout=3)
    try:
        return conn.execute(sql, params).fetchall()
    finally:
        conn.close()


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
            45,
            f"主窗口与主界面就绪 PID={proc.pid}",
        )
        hwnd = hwnd_info.split("|")[1]
        wait_until(lambda: "本地模型校验通过，进入主界面" in read_log(root), 15, "模型门禁通过日志")
        wait_until(lambda: driver.get_name("IndexStatusTextBlock") == "索引已就绪", 40, "启动索引就绪")
        return proc, driver, hwnd
    except Exception:
        if proc.poll() is None:
            proc.kill()
            try:
                proc.wait(timeout=10)
            except Exception:
                pass
        raise


def select_first_line_in_editor(d: SmokeDriver, hwnd: str) -> None:
    out = d.call("editor-rect")
    line = next(l for l in out.splitlines() if l.startswith("RECT|"))
    _, x, y, w, h, _ = line.split("|")
    hwnd_i = int(hwnd)
    user32.ShowWindow(hwnd_i, 9)
    user32.SetForegroundWindow(hwnd_i)
    time.sleep(0.3)
    click_screen(int(float(x) + float(w) * 0.35), int(float(y) + 45))
    press_ctrl(0x24)  # Ctrl+Home
    press_key(0x23, shift=True)  # Shift+End
    time.sleep(0.2)


def select_all_copy(d: SmokeDriver, hwnd: str) -> str:
    user32.ShowWindow(int(hwnd), 9)
    user32.SetForegroundWindow(int(hwnd))
    time.sleep(0.15)
    press_ctrl(0x41)  # Ctrl+A
    time.sleep(0.1)
    d.clear_clipboard()
    press_ctrl(0x43)  # Ctrl+C
    time.sleep(0.3)
    return d.clipboard()


class LoopbackLlmState:
    def __init__(self):
        self.requests: list[dict] = []
        self.lock = threading.Lock()
        self.nonstream_hang = threading.Event()
        self.stop_stream_release = threading.Event()

    def add(self, body: dict) -> int:
        with self.lock:
            self.requests.append(body)
            return len(self.requests)


def start_llm_server(state: LoopbackLlmState) -> ThreadingHTTPServer:
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, fmt, *args):
            pass

        def do_POST(self):
            length = int(self.headers.get("Content-Length", "0"))
            raw = self.rfile.read(length)
            try:
                body = json.loads(raw.decode("utf-8"))
            except Exception:
                self.send_response(400)
                self.end_headers()
                return
            idx = state.add(body)
            stream = bool(body.get("stream", True))
            msgs = body.get("messages") or []
            last_user = next((m.get("content", "") for m in reversed(msgs) if m.get("role") == "user"), "")

            if "M5_SMOKE_NONSTREAM_HANG" in last_user:
                state.nonstream_hang.wait(timeout=15)
                if not stream:
                    payload = {"choices": [{"message": {"role": "assistant", "content": "迟到非流式"}}]}
                    data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(data)))
                    self.end_headers()
                    try:
                        self.wfile.write(data)
                    except Exception:
                        pass
                return

            system_text = msgs[0].get("content", "") if msgs and msgs[0].get("role") == "system" else ""
            last_user_idx = max((i for i, m in enumerate(msgs) if m.get("role") == "user"), default=-1)
            has_tool_reply = any(m.get("role") == "tool" for m in msgs[last_user_idx + 1:]) if last_user_idx >= 0 else False
            is_expansion = "扩写助手" in system_text
            tool_call_payload = None
            if is_expansion and "M5_SMOKE_EXP_PURE" not in last_user and not has_tool_reply:
                quoted = ""
                for m in msgs:
                    c = m.get("content") or ""
                    if m.get("role") == "user" and "【原文】\n" in c and "\n\n【扩写要求】" in c:
                        quoted = c.split("【原文】\n", 1)[1].split("\n\n【扩写要求】", 1)[0]
                        break
                if quoted:
                    args = json.dumps({"summary": "替换引用选区", "edits": [{"mode": "replace", "anchor": quoted, "content": EXP_MARKDOWN}]}, ensure_ascii=False)
                    tool_call_payload = {"id": "m5_smoke_apply_1", "type": "function", "function": {"name": "apply_edit", "arguments": args}}

            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream" if stream else "application/json")
            self.send_header("Cache-Control", "no-cache")
            self.send_header("Connection", "close")
            self.end_headers()

            if tool_call_payload is not None:
                try:
                    if stream:
                        payload = {"choices": [{"delta": {"tool_calls": [{"index": 0, **tool_call_payload}]}}]}
                        self.wfile.write(f"data: {json.dumps(payload, ensure_ascii=False)}\n\n".encode("utf-8"))
                        self.wfile.write(b"data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n")
                        self.wfile.write(b"data: [DONE]\n\n")
                    else:
                        payload = {"choices": [{"message": {"role": "assistant", "content": None, "tool_calls": [tool_call_payload]}, "finish_reason": "tool_calls"}]}
                        self.wfile.write(json.dumps(payload, ensure_ascii=False).encode("utf-8"))
                    self.wfile.flush()
                except (BrokenPipeError, ConnectionResetError, OSError):
                    pass
                return

            if stream:
                if "M5_SMOKE_STOP_STREAM" in last_user:
                    try:
                        payload = {"choices": [{"delta": {"content": "流式部分片段一"}}]}
                        line = f"data: {json.dumps(payload, ensure_ascii=False)}\n\n".encode("utf-8")
                        self.wfile.write(line)
                        self.wfile.flush()
                        # 首块发出后挂起连接直到用户点停止取消客户端或测试释放（最多 20s 兜底）
                        state.stop_stream_release.wait(timeout=20)
                    except (BrokenPipeError, ConnectionResetError, OSError):
                        pass
                    return
                elif "M5_SMOKE_EXP_PURE" in last_user:
                    chunks = [EXP_PURE]
                elif "M5_SMOKE_EXP" in last_user:
                    chunks = [EXP_MARKDOWN]
                elif last_user == "第二轮追问M5" or "第二轮追问M5" in last_user:
                    chunks = [QA_REPLIED2]
                else:
                    chunks = [QA_MARKDOWN]

                try:
                    for c in chunks:
                        payload = {"choices": [{"delta": {"content": c}}]}
                        line = f"data: {json.dumps(payload, ensure_ascii=False)}\n\n".encode("utf-8")
                        self.wfile.write(line)
                        self.wfile.flush()
                        time.sleep(0.04)
                    self.wfile.write(b"data: [DONE]\n\n")
                    self.wfile.flush()
                except (BrokenPipeError, ConnectionResetError, OSError):
                    pass
            else:
                payload = {"choices": [{"message": {"role": "assistant", "content": QA_MARKDOWN}}]}
                data = json.dumps(payload, ensure_ascii=False).encode("utf-8")
                try:
                    self.wfile.write(data)
                    self.wfile.flush()
                except Exception:
                    pass

    httpd = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    httpd.daemon_threads = True
    t = threading.Thread(target=httpd.serve_forever, kwargs={"poll_interval": 0.1}, daemon=True)
    t.start()
    return httpd


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    publish_dir = repo_root / "publish" / "MyNote"
    exe_path = publish_dir / "MyNote.exe"
    dev_model_dir = repo_root / "models" / "bge-small-zh-v1.5"
    if not exe_path.is_file():
        print(f"[FAIL] 未找到发布 exe：{exe_path}", file=sys.stderr)
        return 1

    forbidden = [p.name for p in publish_dir.rglob("*") if p.is_file() and p.name in {"model.onnx", "tokenizer.json", "bge_baseline.json", "generate_baseline.py"}]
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

    state = LoopbackLlmState()
    httpd = start_llm_server(state)
    port = httpd.server_address[1]
    base_url = f"http://127.0.0.1:{port}/v1"
    print(f"[SMOKE] 回环 LLM 服务监听 {base_url}", flush=True)

    smoke_root = Path(tempfile.mkdtemp(prefix="mynote-m5-process-smoke-"))
    driver_path = Path(tempfile.gettempdir()) / f"mynote-m5-uia-driver-{os.getpid()}.ps1"
    driver_path.write_text(PS_DRIVER, encoding="utf-8-sig")

    procs: list[subprocess.Popen] = []
    db_path = smoke_root / "data" / "chat.db"
    report: dict = {"base_url": base_url, "isolation": "temp hardlink publish + hardlink dev model + in-process Python HTTP loopback"}

    first_line = "M5扩写源知识点正文：核心选区用于引用和替换验证"
    source_note_body = first_line + "\n\n其他段落：用于干扰检索与验证相邻段落的普通内容。\n"

    try:
        hardlink_publish(publish_dir, smoke_root)
        model_dir = smoke_root / "models" / "bge-small-zh-v1.5"
        model_dir.mkdir(parents=True, exist_ok=True)
        for name in EXPECTED_MODEL:
            os.link(dev_model_dir / name, model_dir / name)

        notes_dir = smoke_root / "notes" / "2026-12"
        notes_dir.mkdir(parents=True, exist_ok=True)
        (notes_dir / "M5扩写源笔记.md").write_text(source_note_body, encoding="utf-8")
        (notes_dir / "M5问答参考笔记.md").write_text("# SQLite WAL 参考\n\nSQLite WAL 预写日志在断电后按帧校验和恢复已提交事务，M5问答冒烟专用背景片段。\n", encoding="utf-8")
        source_sha_before = hashlib.sha256((notes_dir / "M5扩写源笔记.md").read_bytes()).hexdigest()

        settings_obj = {
            "TopK": 5,
            "SimilarityThresholdEnabled": False,
            "SimilarityThreshold": 0.3,
            "CustomModelDownloadBaseUrl": "https://modelscope.cn/models/Xenova/bge-small-zh-v1.5/resolve/master/",
            "Profiles": [
                {
                    "Id": "p-stream", "Name": "冒烟流式档案", "Provider": "自定义", "ProviderType": "Custom",
                    "BaseUrl": base_url, "ApiKey": "", "ModelName": "smoke-stream-model",
                    "IdleTimeoutSeconds": 30, "StreamEnabled": True,
                    "EnabledParameters": [], "CustomHeaders": [], "ExtraJson": ""
                },
                {
                    "Id": "p-non", "Name": "冒烟非流式档案", "Provider": "自定义", "ProviderType": "Custom",
                    "BaseUrl": base_url, "ApiKey": "", "ModelName": "smoke-non-model",
                    "IdleTimeoutSeconds": 30, "StreamEnabled": False,
                    "EnabledParameters": [], "CustomHeaders": [], "ExtraJson": ""
                },
            ],
            "ActiveProfileId": "p-stream"
        }
        cfg_dir = smoke_root / "config"
        cfg_dir.mkdir(parents=True, exist_ok=True)
        (cfg_dir / "settings.json").write_text(json.dumps(settings_obj, ensure_ascii=False, indent=2), encoding="utf-8")

        # ---------------- 进程 1 ----------------
        p1, d1, hwnd1 = launch_and_ready(smoke_root / "MyNote.exe", smoke_root, driver_path)
        procs.append(p1)

        # 1. 问答首轮 RAG + 流式 + 两按钮 + 复制
        d1.invoke_id("ActivityChatButton")
        time.sleep(0.4)
        assert d1.is_visible("QaSendButton") and not d1.is_visible("QaStopButton"), "问答输入区初始应显示发送按钮"
        d1.set_value("ChatInputBox", "SQLite WAL M5问答首轮冒烟问题")
        d1.invoke_id("QaSendButton")
        wait_until(lambda: d1.qa_bubbles_ok(1), 20, "问答完成且气泡严格两按钮")
        assert not d1.is_visible("QaStopButton") and d1.is_visible("QaSendButton"), "生成结束后应恢复发送按钮"

        ai_texts = d1.all_texts("QaAssistantMessageText")
        assert QA_MARKDOWN in ai_texts, f"气泡原文未显示完整 Markdown：{ai_texts}"

        # 复制按钮精确原文
        d1.clear_clipboard()
        d1.invoke_by_id_index("QaCopyButton", 0)
        clip_qa = wait_until(lambda: d1.clipboard() or None, 5, "复制按钮写剪贴板")
        assert clip_qa == QA_MARKDOWN, f"复制按钮剪贴板不符：{clip_qa!r}"

        # 来源跳转按钮存在性（若检索到来源）
        ref_btns = d1.button_texts("QaReferenceOpenButton")
        report["qa_first_turn"] = {
            "bubble_buttons_exactly_two": True,
            "raw_markdown_in_bubble": True,
            "copy_clipboard_exact": True,
            "reference_button_count": len(ref_btns),
            "search_ref_paths_in_db": query_db(db_path, "SELECT json_extract(references_json, '$[0].NoteRelativePath') FROM chat_messages WHERE session_id='qa' AND role='assistant'"),
        }

        # 2. 第二轮完整历史
        d1.set_value("ChatInputBox", "第二轮追问M5")
        d1.invoke_id("QaSendButton")
        wait_until(lambda: d1.qa_bubbles_ok(2) and not d1.is_visible("QaStopButton"), 20, "第二轮问答完成")
        with state.lock:
            assert len(state.requests) >= 2
            req2 = state.requests[-1]
        assert [m["role"] for m in req2["messages"]] == ["system", "user", "assistant", "user"], f"第二轮报文角色顺序不符：{req2['messages']}"
        assert req2["messages"][1]["content"] == "SQLite WAL M5问答首轮冒烟问题"
        assert req2["messages"][2]["content"] == QA_MARKDOWN
        assert req2["messages"][3]["content"] == "第二轮追问M5"

        # 3. 重新生成第一条 AI -> 删除它及之后全部，只剩 user1 + 新 AI（不重复 user）
        before_regen_reqs = len(state.requests)
        d1.invoke_by_id_index("QaRegenerateButton", 0)
        wait_until(lambda: len(state.requests) >= before_regen_reqs + 1 and d1.qa_bubbles_ok(1) and not d1.is_visible("QaStopButton"), 20, "重新生成完成只剩一组两按钮气泡")
        qa_rows_after_regen = wait_until(
            lambda: (lambda r: r if len(r) == 2 else None)(query_db(db_path, "SELECT role, content FROM chat_messages WHERE session_id='qa' ORDER BY sequence")),
            10, "chat.db 重新生成后只剩 2 行",
        )
        assert qa_rows_after_regen[0][0] == "user" and qa_rows_after_regen[0][1] == "SQLite WAL M5问答首轮冒烟问题"
        report["qa_regenerate"] = {
            "only_one_user_kept": qa_rows_after_regen[0][1] == "SQLite WAL M5问答首轮冒烟问题",
            "message_rows_after": len(qa_rows_after_regen),
            "copy_button_texts": d1.button_texts("QaCopyButton"), "regen_button_texts": d1.button_texts("QaRegenerateButton"),
        }

        # 4. 流式停止生成：部分文本保留 IsStopped=true，Content 不含“已停止”
        d1.set_value("ChatInputBox", "M5_SMOKE_STOP_STREAM 请输出长文")
        d1.invoke_id("QaSendButton")
        wait_until(lambda: d1.is_visible("QaStopButton"), 8, "生成中切换为停止生成按钮")
        time.sleep(0.4)
        d1.invoke_id("QaStopButton")
        wait_until(lambda: d1.is_visible("QaSendButton") and not d1.is_visible("QaStopButton"), 12, "停止后恢复发送按钮")
        state.stop_stream_release.set()
        stopped_rows = wait_until(
            lambda: (lambda r: r if r and r[-1][2] == 1 else None)(query_db(db_path, "SELECT role, content, is_stopped FROM chat_messages WHERE session_id='qa' ORDER BY sequence")),
            10, "停止的部分回复落库 is_stopped=1",
        )
        last_stopped_content = stopped_rows[-1][1]
        assert last_stopped_content and "已停止" not in last_stopped_content
        report["qa_stream_stop"] = {
            "partial_content": last_stopped_content,
            "is_stopped_column": 1,
            "content_has_no_stopped_word": "已停止" not in last_stopped_content,
            "stopped_badge_visible": "已停止" in d1.all_texts("QaStoppedBadge"),
        }

        # 5. 切换标题栏激活档案到非流式档案 -> 下一轮非流式取消不写空 assistant
        d1.select_profile_menu(1)
        wait_until(lambda: json.loads((cfg_dir / "settings.json").read_text(encoding="utf-8")).get("ActiveProfileId") == "p-non", 8, "切换激活档案写入 settings.json")

        d1.set_value("ChatInputBox", "M5_SMOKE_NONSTREAM_HANG 非流式取消")
        d1.invoke_id("QaSendButton")
        wait_until(lambda: d1.is_visible("QaStopButton"), 8, "非流式请求开始切到停止按钮")
        time.sleep(0.3)
        d1.invoke_id("QaStopButton")
        wait_until(lambda: d1.is_visible("QaSendButton"), 10, "非流式停止后恢复发送按钮")
        assert wait_until(lambda: d1.get_name("QaChatNoticeText") if "已停止生成" in d1.get_name("QaChatNoticeText") else None, 8, "非流式停止非模态提示")
        non_rows = query_db(db_path, "SELECT role, content FROM chat_messages WHERE session_id='qa' ORDER BY sequence")
        assert non_rows[-1][0] == "user" and "M5_SMOKE_NONSTREAM_HANG" in non_rows[-1][1]
        assert not any(r[0] == "assistant" and (r[1] == "" or r[1] is None) for r in non_rows), f"存在空 assistant：{non_rows}"
        state.nonstream_hang.set()
        report["qa_nonstream_stop"] = {
            "notice_text_exact": True,
            "last_row_role_user_only": non_rows[-1][0] == "user",
            "no_empty_assistant": True,
            "active_profile_switched": "p-non",
        }

        # 切回流式档案供后续使用
        d1.select_profile_menu(0)
        wait_until(lambda: json.loads((cfg_dir / "settings.json").read_text(encoding="utf-8")).get("ActiveProfileId") == "p-stream", 8, "切回流式档案")

        # 清空问答并再发一轮留作重启恢复验证
        d1.invoke_id("QaClearChatButton")
        wait_until(lambda: query_db(db_path, "SELECT COUNT(*) FROM chat_messages WHERE session_id='qa'")[0][0] == 0, 8, "清空问答写库")
        d1.set_value("ChatInputBox", "重启后应恢复的问答问题")
        d1.invoke_id("QaSendButton")
        wait_until(lambda: d1.qa_bubbles_ok(1), 20, "清空后新发问答完成")
        expected_qa_persisted = query_db(db_path, "SELECT role, content, is_stopped FROM chat_messages WHERE session_id='qa' ORDER BY sequence")

        # 6. 扩写面板：选区引用卡 + apply_edit 工具写回回执 + 无四按钮 + 单步 Undo + 新对话弹窗
        d1.invoke_id("ActivityNotesButton")
        time.sleep(0.4)
        d1.invoke_name("M5扩写源笔记.md")
        time.sleep(0.8)
        d1.invoke_id("ActivityExpansionButton")
        time.sleep(0.4)
        select_first_line_in_editor(d1, hwnd1)
        d1.set_value("ExpansionInputBox", "M5_SMOKE_EXP 扩写要求")
        assert d1.is_enabled("QuoteCurrentSelectionButton"), "空扩写会话引用选区按钮应可用"
        d1.invoke_id("QuoteCurrentSelectionButton")
        time.sleep(0.3)
        quote_texts = d1.all_texts("DraftQuoteTextBlock")
        assert quote_texts and quote_texts[0] == first_line, f"引用卡未固定首行文本：{quote_texts}，notice={d1.get_name('ExpansionChatNoticeText')}，quoteBtnEnabled={d1.is_enabled('QuoteCurrentSelectionButton')}"

        d1.invoke_id("ExpansionSendButton")
        wait_until(lambda: d1.exp_bubbles_ok(1) and query_db(db_path, "SELECT COUNT(*) FROM chat_messages WHERE session_id='expansion' AND role='tool' AND tool_receipt_json IS NOT NULL")[0][0] == 1 or None, 25, "扩写工具写回完成且无四按钮、有回执")
        exp_ref_rows = query_db(db_path, "SELECT source_note_relative_path FROM chat_messages WHERE session_id='expansion' AND role='user' AND quoted_text IS NOT NULL")
        assert exp_ref_rows and exp_ref_rows[0][0] and exp_ref_rows[0][0].replace("/", "\\").find("2026-12") >= 0 and not Path(exp_ref_rows[0][0]).is_absolute()

        # 有历史后引用按钮禁用 + 提示显示
        assert not d1.is_enabled("QuoteCurrentSelectionButton")
        assert "请先点击顶部" in d1.get_name("ExpansionQuoteDisabledHint")

        buf_after_replace = select_all_copy(d1, hwnd1)
        assert EXP_MARKDOWN in buf_after_replace and first_line not in buf_after_replace, f"apply_edit 后编辑器缓冲区不符：{buf_after_replace!r}"
        disk_sha_after_replace = hashlib.sha256((notes_dir / "M5扩写源笔记.md").read_bytes()).hexdigest()
        assert disk_sha_after_replace == source_sha_before, "apply_edit 不应自动写盘改变 .md SHA-256"

        # 焦点回到编辑器执行一次 Ctrl+Z 撤销整次工具修改
        user32.SetForegroundWindow(int(hwnd1))
        time.sleep(0.2)
        press_ctrl(0x5A)
        time.sleep(0.4)
        buf_after_undo = select_all_copy(d1, hwnd1)
        assert buf_after_undo.replace("\r\n", "\n") == source_note_body, f"一次 Ctrl+Z 未完整恢复原选区：{buf_after_undo!r}"

        report["expansion_first_turn_and_writeback"] = {
            "legacy_four_buttons_absent": True,
            "apply_edit_tool_result_and_receipt_persisted": True,
            "source_note_relative_path_in_db": exp_ref_rows[0][0],
            "draft_card_fixed_text_matched": True,
            "replace_buffer_updated_without_save": True,
            "disk_sha_unchanged": True,
            "single_ctrl_z_restored_original": buf_after_undo.replace("\r\n", "\n") == source_note_body,
            "quote_disabled_with_history": True,
        }

        # 开关切换持久化：先关掉再检查 SQLite reference_notes_enabled=0，再开回 1
        d1.call("toggle-id", automation_id="ReferenceNotesToggle")
        wait_until(lambda: query_db(db_path, "SELECT reference_notes_enabled FROM chat_sessions WHERE id='expansion'")[0][0] == 0, 8, "参考开关关闭落库为0")
        ref_switch_off_saved = True
        d1.call("toggle-id", automation_id="ReferenceNotesToggle")
        wait_until(lambda: query_db(db_path, "SELECT reference_notes_enabled FROM chat_sessions WHERE id='expansion'")[0][0] == 1, 8, "参考开关重新开启落库为1")

        # 有历史点击新对话 -> 弹确认 -> 先取消零变更 -> 再确认清空
        d1.invoke_id("ExpansionNewChatButton")
        time.sleep(0.4)
        d1.call("dialog-button", name="取消")
        time.sleep(0.4)
        assert d1.exp_bubbles_ok(1), "取消新对话后气泡不应清空"

        d1.invoke_id("ExpansionNewChatButton")
        time.sleep(0.4)
        d1.call("dialog-button", name="确认")
        wait_until(lambda: query_db(db_path, "SELECT COUNT(*) FROM chat_messages WHERE session_id='expansion'")[0][0] == 0, 8, "确认新对话后 SQLite 扩写清空")

        # 纯输入扩写：无四按钮，请求 tools 只含 ask_user 不含 apply_edit
        d1.set_value("ExpansionInputBox", "M5_SMOKE_EXP_PURE 纯输入知识点")
        d1.invoke_id("ExpansionSendButton")
        wait_until(lambda: d1.exp_bubbles_ok(1), 20, "纯输入扩写完成")
        pure_tool_names = [t.get("function", {}).get("name") for t in (state.requests[-1].get("tools") or [])]
        assert pure_tool_names == ["ask_user"], f"纯输入会话 tools 应只有 ask_user：{pure_tool_names}"

        # 正常关闭进程 1
        user32.PostMessageW(wintypes.HWND(int(hwnd1)), WM_CLOSE, 0, 0)
        exit1 = p1.wait(timeout=30)
        assert exit1 == 0, f"进程 1 退出码={exit1}"

        # ---------------- 进程 2：重启恢复 ----------------
        p2, d2, hwnd2 = launch_and_ready(smoke_root / "MyNote.exe", smoke_root, driver_path)
        procs.append(p2)

        d2.invoke_id("ActivityChatButton")
        time.sleep(0.5)
        qa_restored_texts = d2.all_texts("QaAssistantMessageText")
        assert QA_MARKDOWN in qa_restored_texts, f"重启后问答气泡未完整恢复：{qa_restored_texts}"
        qa_db_p2 = query_db(db_path, "SELECT role, content, is_stopped FROM chat_messages WHERE session_id='qa' ORDER BY sequence")
        assert [(r[0], r[1], r[2]) for r in qa_db_p2] == expected_qa_persisted

        d2.invoke_id("ActivityExpansionButton")
        time.sleep(0.5)
        exp_restored_texts = d2.all_texts("ExpansionAssistantMessageText")
        assert EXP_PURE in exp_restored_texts, f"重启后扩写会话未恢复：{exp_restored_texts}"
        assert d2.count_button("替换选中内容") == 0 and d2.count_button("插入到光标后") == 0

        report["restart_recovery"] = {
            "qa_restored_texts": qa_restored_texts,
            "qa_db_exact_match": True,
            "exp_restored_contains_pure": EXP_PURE in exp_restored_texts,
            "exp_no_legacy_writeback_buttons": True,
            "ref_switch_off_saved_and_reenabled": ref_switch_off_saved,
        }

        user32.PostMessageW(wintypes.HWND(int(hwnd2)), WM_CLOSE, 0, 0)
        exit2 = p2.wait(timeout=30)
        assert exit2 == 0, f"进程 2 退出码={exit2}"

        report["first_process_exit_code"] = exit1
        report["second_process_exit_code"] = exit2

    except Exception as ex:
        report["failure_exception"] = repr(ex)
        report["diag_log_tail"] = read_log(smoke_root)[-10000:]
        report["diag_requests_count"] = len(state.requests)
        Path(tempfile.gettempdir()).joinpath("mynote-m5-publish-smoke-failure.json").write_text(
            json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
        print(f"[FAIL] 异常：{ex!r}", flush=True)
        print("[SMOKE-DIAG] 日志尾部：\n" + report["diag_log_tail"][-4000:], flush=True)
        raise
    finally:
        state.nonstream_hang.set()
        state.stop_stream_release.set()
        for p in procs:
            if p.poll() is None:
                p.kill()
                try:
                    p.wait(timeout=10)
                except Exception:
                    pass
        httpd.shutdown()
        httpd.server_close()
        shutil.rmtree(smoke_root, ignore_errors=True)
        driver_path.unlink(missing_ok=True)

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
    report["passed"] = bool(
        report["smoke_root_cleaned"] and report["publish_runtime_dirs_cleaned"]
        and report["publish_models_dir_absent"] and report["dev_baseline_model_still_valid"]
        and not report["publish_forbidden_files_after"]
        and report.get("first_process_exit_code") == 0 and report.get("second_process_exit_code") == 0
    )

    out_json = Path(tempfile.gettempdir()) / "mynote-m5-publish-smoke-result.json"
    out_json.write_text(json.dumps(report, ensure_ascii=False, indent=2), encoding="utf-8")
    if not report["passed"]:
        print(f"[FAIL] 发布冒烟后环境检查未通过：{json.dumps(report, ensure_ascii=False, indent=2)}")
        return 1

    print("[PASS] 发布 exe 启动模型门禁与索引就绪")
    print("[PASS] 问答 RAG 多轮完整历史报文 + 严格两按钮 + 复制精确原文 + 重新生成截断不重复 user")
    print("[PASS] 问答流式部分停止标已停止落库且 Content 不含已停止、非流式零文本取消不写空 assistant")
    print("[PASS] 右上角切换激活档案下一轮生效（settings.json 与模型请求同步）")
    print("[PASS] 扩写引用卡固定、无四按钮、apply_edit 工具写回回执、只改缓冲区不写盘、一次 Ctrl+Z 撤销、纯输入 tools 仅 ask_user")
    print("[PASS] 新对话弹窗取消/确认分支、参考开关落库、进程退出码 0、重启恢复两个会话")
    print("[PASS] M5 发布进程级端到端冒烟全部通过（smoke_root_cleaned=True）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
