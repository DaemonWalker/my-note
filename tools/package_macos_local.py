#!/usr/bin/env python3
from __future__ import annotations

import argparse
import fnmatch
import json
import os
import plistlib
import re
import shutil
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path
from typing import Any, Dict, List, Optional, Sequence

REPO_ROOT = Path(__file__).resolve().parent.parent
CSPROJ_PATH = REPO_ROOT / "src" / "MyNote" / "MyNote.csproj"
ICON_SOURCE = REPO_ROOT / "src" / "MyNote" / "Assets" / "AppIcon.png"
DEFAULT_OUTPUT = REPO_ROOT / "publish" / "macos-arm64-local" / "MyNote.app"
DOTNET_DIR = Path("/usr/local/share/dotnet")

PREFIX = "MY" + "NOTE_"
assert len(PREFIX) == 7 and list(PREFIX[:6]) == ['M', 'Y', 'N', 'O', 'T', 'E']
DATA_DIR_ENV = PREFIX + "DATA_DIR"
SCENARIO_ENV = PREFIX + "SMOKE_SCENARIO"
REPORT_ENV = PREFIX + "SMOKE_REPORT"
LLM_BASE_URL_ENV = PREFIX + "SMOKE_LLM_BASE_URL"
LLM_API_KEY_ENV = PREFIX + "SMOKE_LLM_API_KEY"
SILENT_ERRORS_ENV = PREFIX + "SMOKE_SILENT_ERRORS"
LOCK_FILE_NAME = "mynote.lock"

MACHO_MAGICS = (
    b"\xcf\xfa\xed\xfe",
    b"\xfe\xed\xfa\xcf",
    b"\xce\xfa\xed\xfe",
    b"\xfe\xed\xfa\xce",
    b"\xca\xfe\xba\xbe",
    b"\xca\xfe\xba\xbf",
)
FAT_MAGICS = (b"\xca\xfe\xba\xbe", b"\xca\xfe\xba\xbf")
ARM64_THIN_MAGIC = b"\xcf\xfa\xed\xfe"

REQUIRED_FILES = (
    "MyNote",
    "MyNote.dll",
    "MyNote.deps.json",
    "MyNote.runtimeconfig.json",
    "libcoreclr.dylib",
    "libonnxruntime.dylib",
    "libe_sqlite3.dylib",
    "libSkiaSharp.dylib",
    "libAvaloniaNative.dylib",
)
FORBIDDEN_TOP_DIRS = {"notes", "trash", "data", "logs", "config", "models"}
FORBIDDEN_NAMES = {"settings.json", "model.onnx", "mynote.exe", "app.manifest"}
FORBIDDEN_EXACT_WINDOWS_PE = {
    "onnxruntime.dll",
    "onnxruntime_providers_shared.dll",
    "concrt140.dll",
}
ICON_SIZES = (
    ("icon_16x16.png", 16),
    ("icon_16x16@2x.png", 32),
    ("icon_32x32.png", 32),
    ("icon_32x32@2x.png", 64),
    ("icon_128x128.png", 128),
    ("icon_128x128@2x.png", 256),
    ("icon_256x256.png", 256),
    ("icon_256x256@2x.png", 512),
    ("icon_512x512.png", 512),
    ("icon_512x512@2x.png", 1024),
)


def _run_checked(cmd: Sequence[str], timeout: int = 120, env: Optional[Dict[str, str]] = None) -> subprocess.CompletedProcess:
    proc = subprocess.run(
        list(cmd),
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        timeout=timeout,
        env=env,
        shell=False,
    )
    if proc.returncode != 0:
        raise ValueError(
            "命令执行失败（退出码 {}）：{}\n{}".format(
                proc.returncode, " ".join(cmd), (proc.stdout + "\n" + proc.stderr)[-4000:]
            )
        )
    return proc


def read_default_version(csproj_path: Path = CSPROJ_PATH) -> str:
    try:
        root = ET.parse(str(csproj_path)).getroot()
        for elem in root.iter():
            tag = elem.tag.split("}")[-1]
            if tag in ("Version", "VersionPrefix") and elem.text and elem.text.strip():
                return elem.text.strip()
    except Exception:
        pass
    return "1.0.0"


def build_info_plist(bundle_id: str, version: str) -> Dict[str, Any]:
    return {
        "CFBundleDevelopmentRegion": "zh_CN",
        "CFBundleLocalizations": ["zh_CN"],
        "CFBundleDisplayName": "MyNote",
        "CFBundleExecutable": "MyNote",
        "CFBundleIconFile": "AppIcon.icns",
        "CFBundleIdentifier": bundle_id,
        "CFBundleInfoDictionaryVersion": "6.0",
        "CFBundleName": "MyNote",
        "CFBundlePackageType": "APPL",
        "CFBundleShortVersionString": version,
        "CFBundleVersion": version,
        "LSMinimumSystemVersion": "15.0",
        "NSHighResolutionCapable": True,
        "NSPrincipalClass": "NSApplication",
        "LSApplicationCategoryType": "public.app-category.productivity",
        "NSAppTransportSecurity": {"NSAllowsLocalNetworking": True},
    }


def is_macho_file(path: Path) -> bool:
    try:
        if not path.is_file() or path.is_symlink():
            return False
        with open(str(path), "rb") as f:
            return f.read(4) in MACHO_MAGICS
    except OSError:
        return False


def find_macho_files(root: Path) -> List[Path]:
    result = []
    for dirpath, _dirnames, filenames in os.walk(str(root)):
        for name in filenames:
            p = Path(dirpath) / name
            if is_macho_file(p):
                result.append(p)
    return sorted(result, key=lambda p: str(p))


def assert_clean_publish(publish_dir: Path) -> None:
    publish_dir = Path(publish_dir)
    if not publish_dir.is_dir():
        raise ValueError("发布目录不存在：{}".format(publish_dir))

    missing = [name for name in REQUIRED_FILES if not (publish_dir / name).is_file()]
    if missing:
        raise ValueError("发布目录缺少必要文件：{}".format(", ".join(missing)))

    main_bin = publish_dir / "MyNote"
    with open(str(main_bin), "rb") as f:
        magic = f.read(4)
    if magic != ARM64_THIN_MAGIC:
        raise ValueError("MyNote 不是 arm64 小端 Mach-O 64 可执行文件（magic={}）".format(magic.hex()))
    archs = _run_checked(["lipo", "-archs", str(main_bin)]).stdout.strip()
    if "arm64" not in archs.split():
        raise ValueError("MyNote 架构不包含 arm64：{}".format(archs))

    deps_path = publish_dir / "MyNote.deps.json"
    with open(str(deps_path), "r", encoding="utf-8") as f:
        deps = json.load(f)
    rt_name = str((deps.get("runtimeTarget") or {}).get("name") or "")
    runtimes = list((deps.get("runtimes") or {}).keys())
    if "osx-arm64" not in rt_name:
        if not ("osx" in rt_name and not any("win" in r.lower() for r in runtimes)):
            raise ValueError("MyNote.deps.json runtimeTarget 非 osx-arm64：{}".format(rt_name))

    problems = []
    for dirpath, dirnames, filenames in os.walk(str(publish_dir)):
        rel_dir = Path(dirpath).relative_to(publish_dir)
        for d in list(dirnames):
            rel = rel_dir / d
            if "__pycache__" in rel.parts:
                problems.append(str(rel) + "（含 __pycache__）")
                continue
            if rel.parts and rel.parts[0].lower() in FORBIDDEN_TOP_DIRS:
                problems.append(str(rel) + "（禁止的顶层目录）")
        for name in filenames:
            rel = rel_dir / name
            low = name.lower()
            reasons = []
            if rel.parts and rel.parts[0].lower() in FORBIDDEN_TOP_DIRS:
                reasons.append("位于禁止的顶层目录")
            if "__pycache__" in rel.parts or "__pycache__" in low:
                reasons.append("包含 __pycache__")
            if low in FORBIDDEN_NAMES:
                reasons.append("禁止的文件名")
            if low.endswith((".part", ".tmp", ".py")):
                reasons.append("禁止的扩展名")
            if low in FORBIDDEN_EXACT_WINDOWS_PE:
                reasons.append("Windows 原生 PE")
            if fnmatch.fnmatch(low, "msvcp*.dll") or fnmatch.fnmatch(low, "vcruntime*.dll"):
                reasons.append("Windows VC++ 运行时 DLL")
            if reasons:
                problems.append("{}（{}）".format(rel, "、".join(reasons)))

    if problems:
        raise ValueError("发布目录内容安全断言失败：\n  " + "\n  ".join(problems[:50]))


def _build_dotnet_env() -> Dict[str, str]:
    env = dict(os.environ)
    path_entries = env.get("PATH", "").split(os.pathsep) if env.get("PATH") else []
    if DOTNET_DIR.is_dir():
        dotnet_str = str(DOTNET_DIR)
        if dotnet_str not in path_entries:
            path_entries.insert(0, dotnet_str)
        env["DOTNET_ROOT"] = dotnet_str
    env["PATH"] = os.pathsep.join(path_entries) if path_entries else "/usr/bin:/bin"
    env["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1"
    env["DOTNET_NOLOGO"] = "1"
    return env


def _write_osx_strip_targets(work_dir: Path) -> Path:
    targets_path = work_dir / "mynote-osx-clean.targets"
    condition = (
        "'%(Filename)%(Extension)' == 'onnxruntime.dll' "
        "Or '%(Filename)%(Extension)' == 'onnxruntime_providers_shared.dll' "
        "Or '%(Filename)%(Extension)' == 'concrt140.dll' "
        "Or $([System.String]::Copy('%(Filename)%(Extension)').ToLowerInvariant().EndsWith('.dll')) And ("
        "$([System.String]::Copy('%(Filename)').ToLowerInvariant().StartsWith('msvcp')) Or "
        "$([System.String]::Copy('%(Filename)').ToLowerInvariant().StartsWith('vcruntime')))"
    )
    content = (
        "<Project>\n"
        '  <Target Name="MyNoteStripWindowsNativeFromPublish" AfterTargets="ComputeFilesToPublish">\n'
        "    <ItemGroup>\n"
        '      <ResolvedFileToPublish Remove="@(ResolvedFileToPublish)" Condition="' + condition + '" />\n'
        "    </ItemGroup>\n"
        "  </Target>\n"
        "</Project>\n"
    )
    targets_path.write_text(content, encoding="utf-8")
    return targets_path


def run_dotnet_publish(publish_dir: Path, configuration: str, env: Dict[str, str], work_dir: Path) -> None:
    dotnet_exe = shutil.which("dotnet", path=env.get("PATH"))
    if not dotnet_exe:
        candidate = DOTNET_DIR / "dotnet"
        if candidate.is_file():
            dotnet_exe = str(candidate)
    if not dotnet_exe:
        raise SystemExit("未找到 dotnet CLI（已检查 PATH 与 /usr/local/share/dotnet）。")

    publish_dir.mkdir(parents=True, exist_ok=True)
    artifacts_dir = work_dir / "artifacts"
    strip_targets = _write_osx_strip_targets(work_dir)
    cmd = [
        dotnet_exe,
        "publish",
        str(CSPROJ_PATH),
        "-c",
        configuration,
        "-r",
        "osx-arm64",
        "--self-contained",
        "true",
        "-p:UseAppHost=true",
        "--artifacts-path",
        str(artifacts_dir),
        "-p:CustomAfterMicrosoftCommonTargets=" + str(strip_targets),
        "-o",
        str(publish_dir),
    ]
    try:
        proc = subprocess.run(
            cmd,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            encoding="utf-8",
            errors="replace",
            timeout=600,
            env=env,
            shell=False,
        )
    except subprocess.TimeoutExpired as exc:
        raise SystemExit("dotnet publish 超时（600 秒）：\n{}".format(str(exc))) from None

    if proc.returncode != 0:
        combined = (proc.stdout or "") + "\n" + (proc.stderr or "")
        tail = "\n".join(combined.splitlines()[-80:])
        raise SystemExit("dotnet publish 失败（退出码 {}）：\n{}".format(proc.returncode, tail))


def populate_bundle_payload(publish_dir: Path, app_path: Path) -> None:
    macos_dir = app_path / "Contents" / "MacOS"
    shutil.copytree(str(publish_dir), str(macos_dir))
    for name in ("MyNote", "createdump"):
        exe_file = macos_dir / name
        if exe_file.is_file():
            os.chmod(str(exe_file), 0o755)


def thin_macho_files_to_arm64(macos_dir: Path) -> int:
    machos = find_macho_files(macos_dir)
    thinned = 0
    for f in machos:
        mode = f.stat().st_mode & 0o777
        with open(str(f), "rb") as fh:
            magic = fh.read(4)
        archs = _run_checked(["lipo", "-archs", str(f)]).stdout.split()
        info_out = _run_checked(["lipo", "-info", str(f)]).stdout
        need_thin = magic in FAT_MAGICS or set(archs) != {"arm64"} or ("x86_64" in info_out and "arm64" in info_out)
        if need_thin:
            tmp_out = f.with_name(f.name + ".arm64-thin-" + uuid.uuid4().hex[:8])
            try:
                _run_checked(["lipo", "-thin", "arm64", str(f), "-output", str(tmp_out)])
                os.chmod(str(tmp_out), mode)
                os.replace(str(tmp_out), str(f))
                thinned += 1
            finally:
                if tmp_out.exists():
                    tmp_out.unlink()

    for f in machos:
        arch_line = _run_checked(["lipo", "-archs", str(f)]).stdout.strip()
        if arch_line != "arm64":
            raise ValueError("Mach-O 架构断言失败（非纯 arm64）：{} -> {}".format(f, arch_line))
    return thinned


def build_app_icon(app_path: Path, icon_source: Path = ICON_SOURCE) -> Path:
    if not icon_source.is_file():
        raise ValueError("缺少图标源文件：{}".format(icon_source))
    iconset = app_path.parent / "AppIcon.iconset"
    iconset.mkdir(parents=True, exist_ok=True)
    for name, size in ICON_SIZES:
        out_file = iconset / name
        _run_checked(["sips", "-z", str(size), str(size), str(icon_source), "--out", str(out_file)])
        if not out_file.is_file() or out_file.stat().st_size == 0:
            raise ValueError("sips 未生成图标文件：{}".format(out_file))
        dims = _run_checked(["sips", "-g", "pixelWidth", "-g", "pixelHeight", str(out_file)]).stdout
        w_m = re.search(r"pixelWidth:\s*(\d+)", dims)
        h_m = re.search(r"pixelHeight:\s*(\d+)", dims)
        if not w_m or not h_m or int(w_m.group(1)) != size or int(h_m.group(1)) != size:
            raise ValueError("图标尺寸不符：{} -> {}".format(name, dims.strip()))

    icns_path = app_path / "Contents" / "Resources" / "AppIcon.icns"
    icns_path.parent.mkdir(parents=True, exist_ok=True)
    _run_checked(["iconutil", "-c", "icns", str(iconset), "-o", str(icns_path)])
    if not icns_path.is_file() or icns_path.stat().st_size == 0:
        raise ValueError("iconutil 生成的 AppIcon.icns 为空。")
    shutil.rmtree(str(iconset), ignore_errors=True)
    return icns_path


def codesign_file(file_path: Path, identifier: str) -> None:
    _run_checked(["codesign", "--force", "--sign", "-", "-i", identifier, str(file_path)], timeout=300)


def sign_and_verify_bundle(app_path: Path, bundle_id: str) -> None:
    macos_dir = app_path / "Contents" / "MacOS"
    machos = find_macho_files(macos_dir)
    macho_set = set(machos)
    main_exe = macos_dir / "MyNote"
    if main_exe not in macho_set:
        raise ValueError("签名前未找到主可执行文件：{}".format(main_exe))

    data_files = []
    for dirpath, _dirnames, filenames in os.walk(str(macos_dir)):
        for name in filenames:
            p = Path(dirpath) / name
            if p.is_symlink() or not p.is_file():
                continue
            if p in macho_set:
                os.chmod(str(p), 0o755)
            else:
                os.chmod(str(p), 0o644)
                data_files.append(p)

    subitems = sorted(machos + data_files, key=lambda p: str(p))
    for idx, p in enumerate(subitems):
        if p == main_exe:
            continue
        kind = "lib" if p in macho_set else "res"
        short = re.sub(r"[^A-Za-z0-9]", "-", p.stem).strip("-") or "bin"
        codesign_file(p, "{}.{}.{}.{}".format(bundle_id, kind, idx, short[:40]))

    codesign_file(main_exe, bundle_id)
    codesign_file(app_path, bundle_id)
    verify_bundle_signature(app_path)


def copy_bundle_app(src_app: Path, dst_app: Path) -> None:
    if dst_app.exists():
        shutil.rmtree(str(dst_app))
    proc = subprocess.run(
        ["ditto", str(src_app), str(dst_app)],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        timeout=180,
    )
    if proc.returncode != 0:
        raise RuntimeError("ditto 复制 .app 失败：{}".format(proc.stderr.strip()))


def verify_bundle_signature(app_path: Path) -> None:
    _run_checked(["codesign", "--verify", "--deep", "--strict", "--verbose=2", str(app_path)], timeout=300)
    _run_checked_adhoc_info(app_path)


def _run_checked_adhoc_info(app_path: Path) -> None:
    p = subprocess.run(
        ["codesign", "-dv", "--verbose=4", str(app_path)],
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        encoding="utf-8",
        errors="replace",
        timeout=120,
    )
    text = (p.stdout or "") + "\n" + (p.stderr or "")
    if p.returncode != 0 or not ("Signature=adhoc" in text or "flags=0x2(adhoc)" in text or "adhoc)" in text):
        raise ValueError("codesign -dv 未确认 ad-hoc 签名：\n{}".format(text[-2000:]))


def compute_tree_digest(app_path: Path) -> Dict[str, Any]:
    import hashlib

    rel_files = []
    for dirpath, _dirnames, filenames in os.walk(str(app_path)):
        for name in filenames:
            full = Path(dirpath) / name
            rel_files.append((full.relative_to(app_path).as_posix(), full))
    rel_files.sort(key=lambda item: item[0])
    hasher = hashlib.sha256()
    size_bytes = 0
    for rel, full in rel_files:
        file_hash = hashlib.sha256()
        with open(str(full), "rb") as fh:
            while True:
                chunk = fh.read(1024 * 1024)
                if not chunk:
                    break
                file_hash.update(chunk)
        size_bytes += full.stat().st_size
        hasher.update(rel.encode("utf-8"))
        hasher.update(file_hash.hexdigest().encode("ascii"))
    return {
        "file_count": len(rel_files),
        "size_bytes": size_bytes,
        "tree_sha256": hasher.hexdigest(),
    }


def package_app(
    output: Path,
    configuration: str = "Release",
    version: Optional[str] = None,
    bundle_id: str = "com.mynote.desktop",
    keep_publish: Optional[Path] = None,
) -> Dict[str, Any]:
    output = Path(output).expanduser().resolve()
    if not output.name.endswith(".app") or output.name == ".app":
        raise SystemExit("--output 必须以 .app 结尾：{}".format(output))
    output.parent.mkdir(parents=True, exist_ok=True)
    version = version or read_default_version()

    work_dir = Path(tempfile.mkdtemp(prefix="mynote-mac-pkg-")).resolve()
    bundle_parent = Path(tempfile.mkdtemp(prefix=".mynote-app-stage-", dir=str(output.parent))).resolve()
    staged_app = bundle_parent / output.name
    backup_path: Optional[Path] = None

    try:
        publish_dir = work_dir / "publish"
        run_dotnet_publish(publish_dir, configuration, _build_dotnet_env(), work_dir)
        assert_clean_publish(publish_dir)

        if keep_publish is not None:
            keep_publish = Path(keep_publish).expanduser().resolve()
            keep_publish.parent.mkdir(parents=True, exist_ok=True)
            shutil.copytree(str(publish_dir), str(keep_publish), dirs_exist_ok=True)

        macos_dir = staged_app / "Contents" / "MacOS"
        populate_bundle_payload(publish_dir, staged_app)

        assert_clean_publish(macos_dir)
        thin_macho_files_to_arm64(macos_dir)

        (staged_app / "Contents" / "Resources").mkdir(parents=True, exist_ok=True)
        build_app_icon(staged_app)
        info = build_info_plist(bundle_id, version)
        if "LSUIElement" in info or "NSAllowsArbitraryLoads" in info.get("NSAppTransportSecurity", {}):
            raise ValueError("Info.plist 包含禁止键")
        plist_path = staged_app / "Contents" / "Info.plist"
        with open(str(plist_path), "wb") as fh:
            plistlib.dump(info, fh, fmt=plistlib.FMT_XML, sort_keys=False)
        _run_checked(["plutil", "-lint", str(plist_path)])

        sign_and_verify_bundle(staged_app, bundle_id)
        assert_clean_publish(staged_app / "Contents" / "MacOS")

        if output.exists():
            backup_path = output.parent / (".mynote-backup-" + uuid.uuid4().hex + ".app")
            os.rename(str(output), str(backup_path))

        try:
            os.rename(str(staged_app), str(output))
        except OSError:
            copy_bundle_app(staged_app, output)
            verify_bundle_signature(output)

        if backup_path is not None and backup_path.exists():
            shutil.rmtree(str(backup_path))
            backup_path = None

        digest = compute_tree_digest(output)
        summary = {
            "app_path": str(output),
            "version": version,
            "bundle_id": bundle_id,
            "min_system_version": "15.0",
            "signature": "adhoc",
            "file_count": digest["file_count"],
            "size_bytes": digest["size_bytes"],
            "tree_sha256": digest["tree_sha256"],
            "codesign_verify_after_build": True,
        }
        summary_path = Path(str(output) + ".summary.json")
        with open(str(summary_path), "w", encoding="utf-8") as fh:
            json.dump(summary, fh, ensure_ascii=False, indent=2, sort_keys=True)
            fh.write("\n")
        return summary
    except Exception:
        if backup_path is not None and backup_path.exists() and not output.exists():
            try:
                os.rename(str(backup_path), str(output))
            except Exception:
                pass
        raise
    finally:
        shutil.rmtree(str(work_dir), ignore_errors=True)
        shutil.rmtree(str(bundle_parent), ignore_errors=True)


def main(argv: Optional[Sequence[str]] = None) -> int:
    parser = argparse.ArgumentParser(description="从干净隔离 publish 组装 macOS arm64 ad-hoc 本地签名 MyNote.app")
    parser.add_argument("--output", type=Path, default=DEFAULT_OUTPUT, help="目标 .app 路径（必须以 .app 结尾）")
    parser.add_argument("--configuration", default="Release")
    parser.add_argument("--version", default=None, help="默认从 csproj 读取，回退 1.0.0")
    parser.add_argument("--bundle-id", default="com.mynote.desktop")
    parser.add_argument("--keep-publish", type=Path, default=None, help="额外保留干净 dotnet publish 目录到指定路径")
    args = parser.parse_args(argv)

    try:
        summary = package_app(
            output=args.output,
            configuration=args.configuration,
            version=args.version,
            bundle_id=args.bundle_id,
            keep_publish=args.keep_publish,
        )
    except SystemExit as exc:
        print(str(exc), file=sys.stderr)
        return int(exc.code) if isinstance(exc.code, int) else 1
    except Exception as exc:
        print("打包失败：{}".format(exc), file=sys.stderr)
        return 1

    print("已生成并验签 ad-hoc MyNote.app：{}".format(summary["app_path"]))
    print(json.dumps(summary, ensure_ascii=False, sort_keys=True))
    return 0


if __name__ == "__main__":
    sys.exit(main())
