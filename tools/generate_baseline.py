"""M1 开发期一次性基准生成脚本（App 与 dotnet test 绝不调用）。

仅依赖 onnxruntime、tokenizers（及其自带依赖 numpy），不安装 torch / transformers。
用法（开发机 Python 3.13 隔离 venv，例如 %LOCALAPPDATA%/MyNoteDev/baseline-venv）：
    python tools/generate_baseline.py
模型只读仓库根 models/bge-small-zh-v1.5/model.onnx（可用 MYNOTE_TEST_MODEL_DIR 指定开发基准目录），不复制权重。
"""

from __future__ import annotations

import hashlib
import json
import math
import os
from pathlib import Path

import onnxruntime as ort
import tokenizers
from tokenizers import Tokenizer

REPO_ROOT = Path(__file__).resolve().parent.parent
TOKENIZER_JSON = Path(__file__).resolve().parent / "baseline_assets" / "tokenizer.json"
OUTPUT_JSON = REPO_ROOT / "tests" / "MyNote.Tests" / "Fixtures" / "bge_baseline.json"
QUERY_PREFIX = "为这个句子生成表示以用于检索相关文章："
MAX_LENGTH = 512
EXPECTED_MODEL_SHA256 = "69a0b846f4f116b5e6aabf9546ea6754d02264f3211a13a1bd69b31b8040749a"
EXPECTED_MODEL_SIZE = 94851877

BASE_SENTENCES = [
    "SQLite 的 WAL 模式允许读取与写入并发执行。",
    "如何使用 BertTokenizer 对中文句子进行分词并生成向量？",
    "WAL 日志在事务提交时先写入磁盘，再由后台线程写回数据文件。",
    "GraphQL 与 REST API 在 HTTPS 连接下如何传输 JSON 数据？",
    "C# 代码示例：var items = list.Where(x => x.Score > 0.85f).ToList();",
    "Python 中使用 numpy.linalg.norm 对 float32 向量做 L2 归一化。",
    "全大写缩写测试：HTTP URL JSON ONNX CPU GPU API SDK UTF SQL。",
    "驼峰命名与缩写混排：HttpClient、BertTokenizer、ONNXRuntime、AsyncTask。",
    "中文与 English 混排：SQLite Index B+Tree 优化查询性能。",
    "Café résumé naïve，组合字符 e\u0301 与重音符号的分词行为。",
    "符号与路径测试：C:\\Users\\name\\note.md #标题 [链接](https://example.com) *强调* `代码`。",
    "包含 emoji 😀🚀📚 和特殊标点「」【】、——……～ 的句子。",
    "SQLite 的索引不是越多越好，写入时需要额外维护 B+ 树结构。",
    "ONNX Runtime 的 last_hidden_state 输出形状为 batch、sequence、hidden_size。",
    "检索查询需要加上固定指令前缀，而文档片段侧不加前缀。",
    "Cosine similarity = dot(a, b) / (norm(a) * norm(b))，要求大于 0.999。",
    "换行与回车测试：第一段结束。\r\n\r\n第二段开始。",
    "长段落混排：" + "在桌面笔记软件中，切片器需要按照标题路径分组，利用 BertTokenizer 统计真实 Token 数量，并对正文计算 SHA-256 哈希以便增量复用 Embedding 向量。" * 3,
    "混合技术术语：Embedding、Reranker、Token IDs、AttentionMask、Pooler、CLS。",
    "当输入非常长时，需要按最大长度 512 进行右侧截断并显式添加 CLS 与 SEP。",
]

TRUNCATION_TEXTS = [
    "".join(f"第{i}段：SQLite WAL 与 BertTokenizer 的中文分词测试内容，验证右侧截断不越界。" for i in range(80)),
    "no_sentence_end_" + "_".join(f"seg{i}abcXYZ" for i in range(360)),
    " ".join(f"token{i} 与 value{i}" for i in range(350)),
]


def l2_normalize(values):
    norm = math.sqrt(sum(float(v) * float(v) for v in values))
    if norm <= 0 or not math.isfinite(norm):
        raise RuntimeError(f"非法 L2 范数：{norm}")
    return [float(v / norm) for v in values]


def main() -> None:
    model_dir = Path(os.environ.get("MYNOTE_TEST_MODEL_DIR", str(REPO_ROOT / "models" / "bge-small-zh-v1.5")))
    model_path = model_dir / "model.onnx"
    if not model_path.is_file():
        raise FileNotFoundError(f"未找到基准模型：{model_path}")

    model_sha = hashlib.sha256()
    with model_path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            model_sha.update(chunk)
    model_sha_hex = model_sha.hexdigest()
    if model_sha_hex != EXPECTED_MODEL_SHA256 or model_path.stat().st_size != EXPECTED_MODEL_SIZE:
        raise RuntimeError(f"模型哈希或大小不匹配：size={model_path.stat().st_size}, sha={model_sha_hex}")

    raw_tok_json = json.loads(TOKENIZER_JSON.read_text(encoding="utf-8"))
    normalizer = raw_tok_json["normalizer"]
    post_processor = raw_tok_json["post_processor"]
    lowercase = bool(normalizer["lowercase"])
    strip_accents_cfg = normalizer["strip_accents"]
    # HF BertNormalizer：strip_accents=None 时取 lowercase；本模型 lowercase=False -> 不去除重音符号。
    effective_strip_accents = lowercase if strip_accents_cfg is None else bool(strip_accents_cfg)

    plain_tok = Tokenizer.from_file(str(TOKENIZER_JSON))
    trunc_tok = Tokenizer.from_file(str(TOKENIZER_JSON))
    trunc_tok.enable_truncation(max_length=MAX_LENGTH, direction="right", stride=0, strategy="longest_first")

    sess = ort.InferenceSession(str(model_path), providers=["CPUExecutionProvider"])
    input_names = [i.name for i in sess.get_inputs()]
    output_names = [o.name for o in sess.get_outputs()]
    if input_names != ["input_ids", "attention_mask", "token_type_ids"] or output_names != ["last_hidden_state"]:
        raise RuntimeError(f"ONNX 输入输出名称与预期不符：{input_names} / {output_names}")

    import numpy as np

    cases: list[dict] = []

    def add_case(case_id: str, text: str, is_query: bool, is_truncation: bool) -> None:
        input_text = (QUERY_PREFIX + text) if is_query else text
        content_ids = plain_tok.encode(input_text, add_special_tokens=False).ids
        enc = trunc_tok.encode(input_text, add_special_tokens=True)
        expected_ids = [101] + content_ids[: MAX_LENGTH - 2] + [102]
        if list(enc.ids) != expected_ids:
            raise RuntimeError(f"{case_id}：Python 截断与显式 CLS/SEP 构造不一致")
        if list(enc.attention_mask) != [1] * len(enc.ids) or list(enc.type_ids) != [0] * len(enc.ids):
            raise RuntimeError(f"{case_id}：mask 或 token_type_ids 异常")
        if not is_truncation and len(enc.ids) >= MAX_LENGTH:
            raise RuntimeError(f"常规用例 {case_id} 加前缀后长度 {len(enc.ids)} 未 < 512")
        if is_truncation and len(content_ids) <= MAX_LENGTH - 2:
            raise RuntimeError(f"截断用例 {case_id} 截断前正文 Token 数 {len(content_ids)} 未超过 {MAX_LENGTH - 2}")

        n = len(enc.ids)
        feeds = {
            "input_ids": np.array([enc.ids], dtype=np.int64),
            "attention_mask": np.array([[1] * n], dtype=np.int64),
            "token_type_ids": np.array([[0] * n], dtype=np.int64),
        }
        hidden = sess.run(["last_hidden_state"], feeds)[0]
        cls_vec = hidden[0, 0, :].astype(np.float64)
        vector = l2_normalize(cls_vec)
        cases.append({
            "id": case_id,
            "text": text,
            "inputText": input_text,
            "isQuery": is_query,
            "isTruncationCase": is_truncation,
            "contentTokenCount": len(content_ids),
            "inputIds": list(enc.ids),
            "attentionMask": list(enc.attention_mask),
            "tokenTypeIds": list(enc.type_ids),
            "vector": vector,
        })

    for i, sentence in enumerate(BASE_SENTENCES, start=1):
        add_case(f"s{i:02d}_doc", sentence, False, False)
        add_case(f"s{i:02d}_query", sentence, True, False)

    for i, long_text in enumerate(TRUNCATION_TEXTS, start=1):
        add_case(f"t{i:02d}_doc", long_text, False, True)
        add_case(f"t{i:02d}_query", long_text, True, True)

    payload = {
        "model": "bge-small-zh-v1.5",
        "modelSha256": model_sha_hex,
        "modelSizeBytes": model_path.stat().st_size,
        "onnxRuntimeVersion": ort.__version__,
        "tokenizersVersion": tokenizers.__version__,
        "maxLength": MAX_LENGTH,
        "truncationDirection": "right",
        "queryPrefix": QUERY_PREFIX,
        "tokenizerConfig": {
            "source": "tools/baseline_assets/tokenizer.json (Xenova/bge-small-zh-v1.5 @ 75c43b069aac4d136ba6bc1122f995fedcfd2781)",
            "normalizer": normalizer,
            "postProcessorType": post_processor.get("type"),
            "singleSpecialIds": [101, 102],
            "tokenizeChineseChars": raw_tok_json.get("normalizer", {}).get("handle_chinese_chars"),
            "cleanText": normalizer.get("clean_text"),
            "stripAccentsConfig": strip_accents_cfg,
            "effectiveStripAccents": effective_strip_accents,
            "doLowerCase": lowercase,
            "truncation": {
                "max_length": MAX_LENGTH,
                "direction": "right",
                "strategy": "longest_first",
                "stride": 0,
            },
        },
        "baseSentenceCount": len(BASE_SENTENCES),
        "regularCaseCount": len(BASE_SENTENCES) * 2,
        "truncationCaseCount": len(TRUNCATION_TEXTS) * 2,
        "caseCount": len(cases),
        "cases": cases,
    }

    OUTPUT_JSON.parent.mkdir(parents=True, exist_ok=True)
    OUTPUT_JSON.write_text(json.dumps(payload, ensure_ascii=False, indent=2), encoding="utf-8")
    print(f"[OK] 基准句 {len(BASE_SENTENCES)} 条，生成 {len(cases)} 个用例（常规 {len(BASE_SENTENCES)*2} + 截断 {len(TRUNCATION_TEXTS)*2}）")
    print(f"[OK] 输出：{OUTPUT_JSON} ({OUTPUT_JSON.stat().st_size} 字节)")
    print(f"[OK] strip_accents={strip_accents_cfg}, effective={effective_strip_accents}, lowercase={lowercase}")


if __name__ == "__main__":
    main()
