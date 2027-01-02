#!/bin/bash
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$ROOT"

if [[ -d /usr/local/share/dotnet ]]; then
  export PATH="/usr/local/share/dotnet:$PATH"
  export DOTNET_ROOT="${DOTNET_ROOT:-/usr/local/share/dotnet}"
fi

if ! command -v dotnet >/dev/null 2>&1; then
  echo "错误：未找到 dotnet SDK（已尝试 /usr/local/share/dotnet 与当前 PATH）。请先安装 .NET SDK 后重试。" >&2
  exit 1
fi

REAL_DATA=0
APP_ARGS=()
for arg in "$@"; do
  if [[ "$arg" == "--real-data" ]]; then
    REAL_DATA=1
  else
    APP_ARGS+=("$arg")
  fi
done

MODEL_DIR_NAME="bge-small-zh-v1.5"
MODEL_FILES=(config.json model.onnx special_tokens_map.json tokenizer_config.json vocab.txt)

if [[ "$REAL_DATA" -eq 1 ]]; then
  unset MYNOTE_DATA_DIR
  echo "提示：本次使用默认日常数据目录（~/Library/Application Support/MyNote），请勿用于测试实验。"
else
  DEV_ROOT="$ROOT/publish/dev-data"
  export MYNOTE_DATA_DIR="$DEV_ROOT"
  DEV_MODEL_DIR="$DEV_ROOT/models/$MODEL_DIR_NAME"
  mkdir -p "$DEV_MODEL_DIR"
  SRC_MODEL_DIR="$ROOT/models/$MODEL_DIR_NAME"

  ALL_MODELS_PRESENT=1
  for f in "${MODEL_FILES[@]}"; do
    if [[ ! -f "$SRC_MODEL_DIR/$f" ]]; then
      ALL_MODELS_PRESENT=0
      break
    fi
  done

  if [[ "$ALL_MODELS_PRESENT" -eq 1 ]]; then
    for f in "${MODEL_FILES[@]}"; do
      target="$DEV_MODEL_DIR/$f"
      if [[ -L "$target" ]]; then
        ln -sfn "$SRC_MODEL_DIR/$f" "$target"
      elif [[ -e "$target" ]]; then
        echo "保留已存在的非软链接模型文件（未覆盖）：$target"
      else
        ln -s "$SRC_MODEL_DIR/$f" "$target"
      fi
    done
    echo "开发数据目录：$DEV_ROOT（模型已按文件软链接，不会污染真实日常数据）"
  else
    echo "提示：仓库根模型不完整，首次启动可在模型引导页下载（数据写入 $DEV_ROOT，不会污染真实 Application Support）。"
  fi
fi

DEV_BIN="$ROOT/publish/dev-bin"
mkdir -p "$DEV_BIN"
dotnet build "$ROOT/src/MyNote/MyNote.csproj" -c Debug -r osx-arm64 -o "$DEV_BIN"

APP_BIN="$DEV_BIN/MyNote"
if [[ ! -f "$APP_BIN" ]]; then
  if [[ -f "$DEV_BIN/osx-arm64/MyNote" ]]; then
    APP_BIN="$DEV_BIN/osx-arm64/MyNote"
  else
    echo "错误：构建完成但未找到可执行文件 $DEV_BIN/MyNote" >&2
    exit 1
  fi
fi
if [[ ! -x "$APP_BIN" ]]; then
  chmod 755 "$APP_BIN" 2>/dev/null || true
fi

if [[ ! -x "$APP_BIN" ]]; then
  echo "错误：可执行文件不可执行：$APP_BIN" >&2
  exit 1
fi

if [[ "${#APP_ARGS[@]}" -gt 0 ]]; then
  exec "$APP_BIN" "${APP_ARGS[@]}"
else
  exec "$APP_BIN"
fi
