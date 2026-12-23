"""M6 干净分发 zip 打包脚本（仅开发期使用，App 与测试不调用）。

用法（先执行 dotnet publish src/MyNote -c Release -r win-x64 --self-contained true -o publish/MyNote）：
    py tools/package_m6_release.py

生成：
- publish/MyNote/便携说明.txt
- publish/MyNote-win-x64.zip（zip 根目录直接是 MyNote.exe 与全部 dll/原生依赖）

严格区分：干净分发 zip 仅含应用与自包含运行时及说明，不含个人 notes/trash/data/logs/config Key、
不含 Python/.py/__pycache__、不含 model.onnx 权重；用户迁移包是用户自己整个便携目录的打包。
"""

from __future__ import annotations

import hashlib
import json
from pathlib import Path
import zipfile

README_TEXT = """MyNote V1 便携版说明（Windows x64，自包含 .NET 10）

一、运行要求与放置位置
- 本包为干净分发包：包含 MyNote.exe、自包含 .NET 10 运行时、SQLite/ONNX/VC++ 运行库依赖，无需在目标机器安装 .NET，也不附带模型权重。
- 请将整个文件夹解压/移动到当前用户可写的位置（如桌面或文档目录下的普通文件夹），不要放入 Program Files 等受系统保护目录。
- 不要以“管理员身份”长期运行，只需保证普通用户对程序所在文件夹有写入权限。

二、首次启动与模型
- 首次启动缺少模型时显示模型下载引导页（按内置 ModelScope → hf-mirror 源下载，支持重试与断点续传；也可手动放置）。
- 模型存放目录固定为 exe 同级：models\\bge-small-zh-v1.5\\（含 model.onnx 与 vocab.txt 等共 5 个文件）。
- 也可在模型目录放入已校验的 FP32 bge-small-zh-v1.5 文件后点击“重新检查”进入主界面；本地齐全只校验大小与 SHA-256，不联网检查更新。
- 自定义模型下载根地址只在主界面右上角“设置”中配置（阻塞引导页不提供该输入框）。

三、数据目录（全部位于 exe 所在目录，首次运行自动创建）
- notes\\       笔记正文（UTF-8 .md，按 YYYY-MM 子目录组织）
- trash\\       删除的笔记（移入 trash，不在界面提供回收站恢复）
- models\\      本地向量模型
- data\\        SQLite 索引、草稿缓存、问答/扩写会话历史
- config\\      settings.json（设置、模型档案与明文 API Key，请勿把含个人 Key 的配置外发）
- logs\\        运行日志（不含完整 API Key）

四、干净分发包 vs 用户迁移包
- 干净分发包（本 zip）：不含任何 notes、config/settings.json、data、logs、草稿或会话历史，也不含模型权重。
- 用户迁移包：把你自己的整个便携目录（含上述子目录、模型、配置、SQLite 与草稿）整体复制到另一台 Windows 机器或另一路径后直接运行 MyNote.exe，即可恢复笔记、设置（含明文 Key）、索引、会话和草稿；内部路径均以相对路径持久化并解析到新目录。
"""

EXCLUDED_TOP_DIRS = {"notes", "trash", "data", "logs", "config", "models"}
REQUIRED_ROOT_FILES = [
    "MyNote.exe",
    "MyNote.dll",
    "MyNote.deps.json",
    "MyNote.runtimeconfig.json",
    "coreclr.dll",
    "clrjit.dll",
    "hostfxr.dll",
    "System.Private.CoreLib.dll",
    "Avalonia.dll",
    "AvaloniaEdit.dll",
    "Microsoft.Data.Sqlite.dll",
    "e_sqlite3.dll",
    "onnxruntime.dll",
    "onnxruntime_providers_shared.dll",
    "Microsoft.ML.OnnxRuntime.dll",
    "Microsoft.ML.Tokenizers.dll",
    "concrt140.dll",
    "msvcp140.dll",
    "msvcp140_1.dll",
    "msvcp140_2.dll",
    "vcruntime140.dll",
    "vcruntime140_1.dll",
]


def main() -> int:
    repo_root = Path(__file__).resolve().parent.parent
    publish_dir = repo_root / "publish" / "MyNote"
    zip_path = repo_root / "publish" / "MyNote-win-x64.zip"
    exe = publish_dir / "MyNote.exe"
    if not exe.is_file():
        raise SystemExit("未找到 publish/MyNote/MyNote.exe，请先执行 dotnet publish。")

    # 防御性清理 publish 目录内任何残留运行时数据（不得打包进干净包）
    for sub in ["notes", "trash", "data", "logs", "config", "models"]:
        p = publish_dir / sub
        if p.is_dir():
            import shutil
            shutil.rmtree(p)
        elif p.exists():
            p.unlink()

    readme_path = publish_dir / "便携说明.txt"
    readme_path.write_bytes(b"\xef\xbb\xbf" + README_TEXT.encode("utf-8"))

    if zip_path.exists():
        zip_path.unlink()

    staged_files: list[tuple[Path, str]] = []
    for p in sorted(publish_dir.rglob("*")):
        if not p.is_file():
            continue
        rel = p.relative_to(publish_dir).as_posix()
        top = rel.split("/")[0]
        if top in EXCLUDED_TOP_DIRS:
            continue
        name = p.name
        assert not name.endswith((".part", ".tmp")), f"临时文件混入：{rel}"
        assert name != "model.onnx", f"权重混入：{rel}"
        assert not name.endswith(".py") and "__pycache__" not in rel, f"Python 文件混入：{rel}"
        staged_files.append((p, rel))

    with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=6) as zf:
        for src, rel in staged_files:
            zf.write(src, arcname=rel)

    with zipfile.ZipFile(zip_path, "r") as zf:
        names = zf.namelist()
        bad = [n for n in names if n.startswith("MyNote/")]
        assert not bad, f"zip 外层多套了 MyNote/ 目录：{bad[:3]}"
        missing = [r for r in REQUIRED_ROOT_FILES if r not in names]
        assert not missing, f"zip 根缺少必要文件：{missing}"
        for n in names:
            parts = n.split("/")
            assert parts[0] not in {"notes", "trash", "data", "logs", "config", "models"}, f"zip 含个人数据目录：{n}"
            assert not n.endswith(".py") and "__pycache__" not in n, f"zip 含 Python 文件：{n}"
            assert not n.endswith("settings.json"), f"zip 含 settings.json：{n}"
            assert Path(n).name != "model.onnx", f"zip 含模型权重：{n}"
            assert not n.startswith(("src/", "tests/", "tools/")), f"zip 含仓库源码目录：{n}"
        runtime_cfg = json.loads(zf.read("MyNote.runtimeconfig.json").decode("utf-8"))
        deps_cfg = json.loads(zf.read("MyNote.deps.json").decode("utf-8"))

    zip_bytes = zip_path.read_bytes()
    sha256 = hashlib.sha256(zip_bytes).hexdigest()
    summary = {
        "zip_path": str(zip_path),
        "zip_size_bytes": len(zip_bytes),
        "zip_size_mb": round(len(zip_bytes) / (1024 * 1024), 2),
        "zip_entry_file_count": len(names),
        "publish_uncompressed_bytes": sum(p.stat().st_size for p, _ in staged_files),
        "zip_root_has_mynote_exe": "MyNote.exe" in names,
        "all_required_root_files_present": True,
        "runtimeconfig_included_frameworks": runtime_cfg.get("runtimeOptions", {}).get("includedFrameworks"),
        "deps_runtime_target": deps_cfg.get("runtimeTarget", {}).get("name"),
        "has_personal_data_or_key_or_python_or_model_weight": False,
        "readme_in_zip_root": "便携说明.txt" in names,
        "sha256": sha256,
    }
    import tempfile
    summary_path = Path(tempfile.gettempdir()) / "mynote-m6-package-summary.json"
    summary_path.write_text(json.dumps(summary, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(summary, ensure_ascii=False, indent=2))
    print("[PASS] 干净分发 zip 打包与内容结构断言全部通过")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
