using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AvaloniaEdit.Document;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.ViewModels;

namespace MyNote.Services;

public sealed class ApplyEditReceiptData
{
    public string ToolCallId { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string NoteRelativePath { get; set; } = string.Empty;
    public bool IsUndone { get; set; }
    public List<ApplyEditReceiptItemData> Items { get; set; } = new();

    public ApplyEditReceiptData Clone()
        => (ApplyEditReceiptData)MemberwiseCloneWithItems();

    private object MemberwiseCloneWithItems()
    {
        var copy = (ApplyEditReceiptData)MemberwiseClone();
        copy.Items = Items.Select(i => i.Clone()).ToList();
        return copy;
    }
}

public sealed class ApplyEditReceiptItemData
{
    public int Index { get; set; }
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;
    public string ErrorCode { get; set; } = string.Empty;
    public int ReplacedChars { get; set; }
    public int FinalStart { get; set; }
    public string WrittenText { get; set; } = string.Empty;
    public string OriginalText { get; set; } = string.Empty;
    public string ContextBefore { get; set; } = string.Empty;
    public string ContextAfter { get; set; } = string.Empty;

    public ApplyEditReceiptItemData Clone() => (ApplyEditReceiptItemData)MemberwiseClone();
}

public sealed class ApplyEditExecutionOutcome
{
    public string ResultJson { get; init; } = string.Empty;
    public ApplyEditReceiptData? Receipt { get; init; }
    public bool AllSucceeded { get; init; }
    public int SuccessfulItemCount { get; init; }
    public string SummaryForLog { get; init; } = string.Empty;
}

public sealed class ExpansionEditExecutor
{
    public const int MaxReplaceSpanChars = 10000;
    public const string EditNotAllowedCode = "EDIT_NOT_ALLOWED";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly WorkspaceViewModel _workspace;
    private readonly AppPaths? _paths;
    private readonly IAppLogger? _logger;

    public ExpansionEditExecutor(WorkspaceViewModel workspace, AppPaths? paths = null, IAppLogger? logger = null)
    {
        _workspace = workspace;
        _paths = paths ?? workspace.Paths;
        _logger = logger;
    }

    public async Task<ApplyEditExecutionOutcome> ExecuteAsync(
        string? argumentsJson,
        string? toolCallId,
        string? sourceNoteRelativePath,
        bool allowApplyEdit,
        CancellationToken cancellationToken = default)
    {
        long started = Environment.TickCount64;
        if (!allowApplyEdit)
        {
            _logger?.Log(AppLogLevel.Info, $"apply_edit 拒绝：纯输入会话，耗时 0ms");
            return BuildWholeCallError("EDIT_NOT_ALLOWED", "纯输入会话不允许修改笔记，请只用文字讨论。");
        }

        JsonObject? root;
        string? parseError = null;
        try
        {
            root = string.IsNullOrWhiteSpace(argumentsJson) ? null : JsonNode.Parse(argumentsJson) as JsonObject;
            if (root == null) parseError = "arguments 根节点不是 JSON 对象或为空";
        }
        catch (JsonException ex)
        {
            root = null;
            parseError = "arguments JSON 不完整或非法：" + ex.Message;
        }

        if (root == null)
        {
            return BuildWholeCallError("INVALID_ARGUMENTS", parseError ?? "arguments 解析失败", new List<string>());
        }

        var receivedKeys = root.Select(kv => kv.Key).ToList();
        string summary = ReadString(root["summary"])?.Trim() ?? string.Empty;
        if (summary.Length > 40) summary = summary[..40];
        if (string.IsNullOrEmpty(summary)) summary = "修改笔记";

        if (root["edits"] is not JsonArray editsArray || editsArray.Count == 0)
        {
            return BuildWholeCallError("INVALID_ARGUMENTS", "缺少必填的 edits 非空数组。", receivedKeys);
        }

        string? notesDirectory = _paths?.NotesDirectory;
        string fullPath;
        try
        {
            if (string.IsNullOrWhiteSpace(sourceNoteRelativePath) || notesDirectory == null)
            {
                throw new NoteOperationException("会话未绑定源笔记相对路径。");
            }
            fullPath = NotePathUtility.ResolveFromNotesRelativePath(notesDirectory, sourceNoteRelativePath);
        }
        catch (Exception ex) when (ex is NoteOperationException or ArgumentException or NotSupportedException)
        {
            return BuildWholeCallError("INVALID_PATH", "源笔记相对路径非法或不在 notes/ 目录内：" + ex.Message, receivedKeys);
        }

        var items = new List<ParsedItem>();
        for (int i = 0; i < editsArray.Count; i++)
        {
            var parsed = new ParsedItem { Index = i };
            if (editsArray[i] is not JsonObject obj)
            {
                parsed.InvalidMessage = "edit 项必须是 JSON 对象。";
                items.Add(parsed);
                continue;
            }

            parsed.Mode = ReadString(obj["mode"]) ?? string.Empty;
            parsed.Anchor = ReadString(obj["anchor"]);
            parsed.StartAnchor = ReadString(obj["start_anchor"]);
            parsed.EndAnchor = ReadString(obj["end_anchor"]);
            parsed.ContextBefore = ReadString(obj["contextBefore"]);
            if (!obj.ContainsKey("content") || obj["content"] is not JsonValue contentVal || !contentVal.TryGetValue<string>(out string? contentText) || contentText == null)
            {
                parsed.InvalidMessage = "缺少必填字符串字段 content。";
            }
            else
            {
                parsed.Content = contentText;
            }

            bool hasAnchor = !string.IsNullOrWhiteSpace(parsed.Anchor);
            bool hasSpanAnchors = !string.IsNullOrWhiteSpace(parsed.StartAnchor) && !string.IsNullOrWhiteSpace(parsed.EndAnchor);
            if (parsed.InvalidMessage == null && !hasAnchor && !hasSpanAnchors)
            {
                parsed.InvalidMessage = "必须提供非空 anchor，或同时提供非空 start_anchor 与 end_anchor。";
            }

            items.Add(parsed);
        }

        string pathForLog = Path.GetFileName(fullPath);
        EditorTabViewModel? tab = await WorkspaceViewModel.RunOnUiAsync(() =>
            _workspace.Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath))).ConfigureAwait(false);
        if (tab == null)
        {
            if (!File.Exists(fullPath))
            {
                return BuildItemFailureOutcome(0, "NOTE_FILE_NOT_FOUND", $"源笔记文件不存在或已被删除：{pathForLog}");
            }

            tab = await _workspace.OpenNoteAsync(fullPath, cancellationToken, ensureEditMode: false).ConfigureAwait(false);
        }

        if (tab == null)
        {
            return BuildItemFailureOutcome(0, "NOTE_OPEN_FAILED", $"无法打开源笔记标签页：{pathForLog}");
        }

        ApplyEditOutcomeDocument docOutcome = await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            if (!_workspace.Tabs.Contains(tab))
            {
                return ApplyEditOutcomeDocument.FailWhole("NOTE_OPEN_FAILED", $"源笔记标签页已关闭：{pathForLog}");
            }

            using (_workspace.BeginPreviewUpdateBatch())
            {
                return ApplyDocumentEdits(tab.Document, items);
            }
        }).ConfigureAwait(false);

        return BuildOutcome(docOutcome, toolCallId, summary, sourceNoteRelativePath!, started, argumentsJson?.Length ?? 0);
    }

    public async Task<ApplyEditExecutionOutcome> ExecuteLocalReplacementAsync(
        string replacementContent,
        string summary,
        string? toolCallId,
        string? sourceNoteRelativePath,
        bool allowApplyEdit,
        int? expectedStartOffset = null,
        int? expectedEndOffset = null,
        string? expectedOriginalText = null,
        CancellationToken cancellationToken = default)
    {
        long started = Environment.TickCount64;
        if (!allowApplyEdit)
        {
            return BuildWholeCallError("EDIT_NOT_ALLOWED", "纯输入会话不允许修改笔记，请只用文字讨论。");
        }

        summary = string.IsNullOrWhiteSpace(summary) ? "扩写替换源选区" : summary.Trim();
        if (summary.Length > 40) summary = summary[..40];
        if (string.IsNullOrWhiteSpace(replacementContent))
        {
            return BuildWholeCallError("INVALID_ARGUMENTS", "本地替换正文不能为空。");
        }

        string? notesDirectory = _paths?.NotesDirectory;
        string fullPath;
        try
        {
            if (string.IsNullOrWhiteSpace(sourceNoteRelativePath) || notesDirectory == null)
            {
                throw new NoteOperationException("会话未绑定源笔记相对路径。");
            }
            fullPath = NotePathUtility.ResolveFromNotesRelativePath(notesDirectory, sourceNoteRelativePath);
        }
        catch (Exception ex) when (ex is NoteOperationException or ArgumentException or NotSupportedException)
        {
            return BuildWholeCallError("INVALID_PATH", "源笔记相对路径非法或不在 notes/ 目录内：" + ex.Message);
        }

        string pathForLog = Path.GetFileName(fullPath);
        EditorTabViewModel? tab = await WorkspaceViewModel.RunOnUiAsync(() =>
            _workspace.Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath))).ConfigureAwait(false);
        if (tab == null)
        {
            if (!File.Exists(fullPath))
            {
                return BuildItemFailureOutcome(0, "NOTE_FILE_NOT_FOUND", $"源笔记文件不存在或已被删除：{pathForLog}");
            }

            tab = await _workspace.OpenNoteAsync(fullPath, cancellationToken, ensureEditMode: false).ConfigureAwait(false);
        }

        if (tab == null)
        {
            return BuildItemFailureOutcome(0, "NOTE_OPEN_FAILED", $"无法打开源笔记标签页：{pathForLog}");
        }

        ApplyEditOutcomeDocument docOutcome = await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            if (!_workspace.Tabs.Contains(tab))
            {
                return ApplyEditOutcomeDocument.FailWhole("NOTE_OPEN_FAILED", $"源笔记标签页已关闭：{pathForLog}");
            }

            using (_workspace.BeginPreviewUpdateBatch())
            {
                TextDocument document = tab.Document;
                string docText = document.Text;
                if (string.IsNullOrEmpty(expectedOriginalText))
                {
                    return ApplyEditOutcomeDocument.SingleFail(0, "ANCHOR_NOT_FOUND", "源选区原文为空，无法定位替换区间。");
                }

                SpanResolution resolution = ResolveSelectionSpan(
                    new NormalizedTextMap(docText), expectedOriginalText, expectedStartOffset, expectedEndOffset);
                if (!resolution.Success)
                {
                    return ApplyEditOutcomeDocument.SingleFail(
                        0, resolution.ErrorCode, resolution.Message, resolution.AnchorPreview,
                        resolution.MatchCount, resolution.MatchesContext);
                }

                if (resolution.Length > MaxReplaceSpanChars)
                {
                    return ApplyEditOutcomeDocument.SingleFail(
                        0, "SPAN_TOO_LARGE", $"目标选区长度 {resolution.Length} 超过单次替换上限 {MaxReplaceSpanChars}。", resolution.AnchorPreview);
                }

                string originalText = docText;
                document.UndoStack.StartUndoGroup();
                try
                {
                    document.Replace(resolution.Start, resolution.Length, replacementContent);
                }
                finally
                {
                    document.UndoStack.EndUndoGroup();
                }

                return new ApplyEditOutcomeDocument
                {
                    AllSucceeded = true,
                    Items = new List<ApplyReceiptItemOutcome>
                    {
                        BuildSuccessOutcome(document, originalText, 0, resolution.Start, resolution.Length, replacementContent, resolution.Start)
                    }
                };
            }
        }).ConfigureAwait(false);

        return BuildOutcome(docOutcome, toolCallId, summary, sourceNoteRelativePath!, started, 0);
    }

    private static SpanResolution ResolveSelectionSpan(
        NormalizedTextMap map,
        string expectedText,
        int? expectedStartOffset,
        int? expectedEndOffset)
    {
        string anchorPreview = Preview(expectedText);
        if (expectedStartOffset is >= 0 && expectedEndOffset > expectedStartOffset
            && expectedEndOffset.Value <= map.SourceText.Length)
        {
            int len = expectedEndOffset.Value - expectedStartOffset.Value;
            if (len == expectedText.Length
                && string.CompareOrdinal(map.SourceText, expectedStartOffset.Value, expectedText, 0, len) == 0)
            {
                return SpanResolution.Ok(expectedStartOffset.Value, len, anchorPreview);
            }
        }

        List<AnchorMatch> matches = FindMatches(map, expectedText, contextBefore: null);
        if (matches.Count == 0)
        {
            return SpanResolution.Fail("ANCHOR_NOT_FOUND", "未在当前缓冲区找到源选区原文，可能已被后续编辑改动，未执行本地替换。", anchorPreview);
        }
        if (matches.Count > 1)
        {
            return SpanResolution.Fail(
                "ANCHOR_NOT_UNIQUE",
                $"源选区原文在文档中出现 {matches.Count} 次且原偏移已不匹配，为避免误替换已中止。",
                anchorPreview,
                matches.Count,
                BuildContextExtras(map, matches));
        }

        return SpanResolution.Ok(matches[0].Start, matches[0].Length, anchorPreview);
    }

    private ApplyEditExecutionOutcome BuildOutcome(
        ApplyEditOutcomeDocument docOutcome,
        string? toolCallId,
        string summary,
        string sourceNoteRelativePath,
        long started,
        int argumentsLength)
    {
        var receipt = new ApplyEditReceiptData
        {
            ToolCallId = toolCallId ?? string.Empty,
            Summary = summary,
            NoteRelativePath = sourceNoteRelativePath.Replace('\\', '/')
        };
        foreach (ApplyReceiptItemOutcome itemOutcome in docOutcome.Items)
        {
            receipt.Items.Add(new ApplyEditReceiptItemData
            {
                Index = itemOutcome.Index,
                Success = itemOutcome.Success,
                Message = itemOutcome.Message,
                ErrorCode = itemOutcome.ErrorCode ?? string.Empty,
                ReplacedChars = itemOutcome.ReplacedChars,
                FinalStart = itemOutcome.FinalStart,
                WrittenText = itemOutcome.WrittenText,
                OriginalText = itemOutcome.OriginalText,
                ContextBefore = itemOutcome.ContextBefore,
                ContextAfter = itemOutcome.ContextAfter
            });
        }

        var resultRows = new List<JsonObject>();
        foreach (ApplyReceiptItemOutcome itemOutcome in docOutcome.Items)
        {
            resultRows.Add(BuildResultRow(itemOutcome));
        }

        string resultJson = JsonSerializer.Serialize(new
        {
            success = docOutcome.AllSucceeded,
            results = resultRows,
            hint = "已成功的 index 已写入文档，严禁重复提交；如需重试只为失败的 index 重新调用。"
        }, JsonOptions);

        long elapsed = Environment.TickCount64 - started;
        int okCount = receipt.Items.Count(i => i.Success);
        _logger?.Log(AppLogLevel.Info,
            $"apply_edit 执行完成：耗时 {elapsed}ms，参数长度 {argumentsLength}，成功项 {okCount}/{receipt.Items.Count}，全部成功={docOutcome.AllSucceeded}");

        return new ApplyEditExecutionOutcome
        {
            ResultJson = resultJson,
            Receipt = receipt,
            AllSucceeded = docOutcome.AllSucceeded,
            SuccessfulItemCount = okCount
        };
    }

    public async Task<(bool Success, string Message)> UndoReceiptAsync(
        ApplyEditReceiptData receipt,
        string? sourceNoteRelativePathOverride = null)
    {
        if (receipt.IsUndone)
        {
            return (false, "本次修改已经撤销过。");
        }

        List<ApplyEditReceiptItemData> targets = receipt.Items.Where(i => i.Success).ToList();
        if (targets.Count == 0)
        {
            return (false, "本次没有成功写入的修改可撤销。");
        }

        string? notesDir = _paths?.NotesDirectory;
        string relPath = sourceNoteRelativePathOverride ?? receipt.NoteRelativePath;
        string fullPath;
        try
        {
            fullPath = NotePathUtility.ResolveFromNotesRelativePath(notesDir ?? string.Empty, relPath);
        }
        catch (Exception)
        {
            return (false, "源笔记路径无效，未执行撤销。");
        }

        return await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            EditorTabViewModel? tab = _workspace.Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath));
            if (tab == null)
            {
                return (false, "源笔记标签页当前未打开，为避免定位漂移未执行撤销；请打开该笔记后再试。");
            }

            string docText = tab.Document.Text;
            var resolved = new List<(ApplyEditReceiptItemData Item, int Position)>();
            foreach (ApplyEditReceiptItemData item in targets.OrderByDescending(i => i.FinalStart))
            {
                if (!TryFindUndoPosition(docText, item, out int position))
                {
                    return (false, "原 AI 写入位置已被后续编辑改动，为避免覆盖你的手改内容已中止撤销。");
                }
                resolved.Add((item, position));
            }

            for (int a = 0; a < resolved.Count; a++)
            {
                for (int b = a + 1; b < resolved.Count; b++)
                {
                    int aStart = resolved[a].Position;
                    int aEnd = aStart + resolved[a].Item.WrittenText.Length;
                    int bStart = resolved[b].Position;
                    int bEnd = bStart + resolved[b].Item.WrittenText.Length;
                    if (aStart < bEnd && bStart < aEnd)
                    {
                        return (false, "多笔回执定位区间发生冲突，已中止撤销。");
                    }
                }
            }

            using (_workspace.BeginPreviewUpdateBatch())
            {
                TextDocument doc = tab.Document;
                doc.UndoStack.StartUndoGroup();
                try
                {
                    foreach (var entry in resolved.OrderByDescending(e => e.Position))
                    {
                        doc.Replace(entry.Position, entry.Item.WrittenText.Length, entry.Item.OriginalText);
                    }
                }
                finally
                {
                    doc.UndoStack.EndUndoGroup();
                }

                receipt.IsUndone = true;
            }
            return (true, "已精确撤销本次 AI 修改，未影响你随后输入的其他内容。");
        });
    }

    private static bool TryFindUndoPosition(string docText, ApplyEditReceiptItemData item, out int position)
    {
        position = -1;
        var candidates = new List<int>();

        if (item.WrittenText.Length == 0)
        {
            string signature = item.ContextBefore + item.ContextAfter;
            if (signature.Length == 0)
            {
                if (item.FinalStart >= 0 && item.FinalStart <= docText.Length) candidates.Add(item.FinalStart);
            }
            else
            {
                int idx = 0;
                while ((idx = docText.IndexOf(signature, idx, StringComparison.Ordinal)) >= 0)
                {
                    candidates.Add(idx + item.ContextBefore.Length);
                    idx++;
                }
            }
        }
        else
        {
            int idx = 0;
            while ((idx = docText.IndexOf(item.WrittenText, idx, StringComparison.Ordinal)) >= 0)
            {
                candidates.Add(idx);
                idx++;
            }
        }

        var contextMatched = candidates.Where(p => MatchesContext(docText, p, item)).Distinct().ToList();
        if (contextMatched.Count == 1)
        {
            position = contextMatched[0];
            return true;
        }

        if (item.FinalStart >= 0 && item.FinalStart + item.WrittenText.Length <= docText.Length
            && string.CompareOrdinal(docText, item.FinalStart, item.WrittenText, 0, item.WrittenText.Length) == 0)
        {
            position = item.FinalStart;
            return true;
        }

        if (candidates.Count == 1)
        {
            position = candidates[0];
            return true;
        }

        return false;
    }

    private static bool MatchesContext(string docText, int pos, ApplyEditReceiptItemData item)
    {
        int beforeLen = item.ContextBefore.Length;
        if (pos < beforeLen || string.CompareOrdinal(docText, pos - beforeLen, item.ContextBefore, 0, beforeLen) != 0)
        {
            return false;
        }

        int afterStart = pos + item.WrittenText.Length;
        int afterLen = item.ContextAfter.Length;
        if (afterStart + afterLen > docText.Length
            || string.CompareOrdinal(docText, afterStart, item.ContextAfter, 0, afterLen) != 0)
        {
            return false;
        }

        return true;
    }

    private static ApplyEditOutcomeDocument ApplyDocumentEdits(TextDocument document, List<ParsedItem> items)
    {
        string originalText = document.Text;
        var map = new NormalizedTextMap(originalText);
        var itemOutcomes = new List<ApplyReceiptItemOutcome>();
        var planned = new List<PlannedEdit>();

        foreach (ParsedItem item in items)
        {
            if (item.InvalidMessage != null)
            {
                itemOutcomes.Add(ApplyReceiptItemOutcome.Fail(item.Index, "INVALID_ARGUMENTS", item.InvalidMessage));
                continue;
            }

            SpanResolution resolution = ResolveSpan(map, item);
            if (!resolution.Success)
            {
                itemOutcomes.Add(new ApplyReceiptItemOutcome
                {
                    Index = item.Index,
                    Success = false,
                    ErrorCode = resolution.ErrorCode,
                    Message = resolution.Message,
                    AnchorPreview = resolution.AnchorPreview,
                    MatchCount = resolution.MatchCount,
                    MatchesContext = resolution.MatchesContext
                });
                continue;
            }

            if (item.Mode == "replace_span" && resolution.Length > MaxReplaceSpanChars)
            {
                itemOutcomes.Add(ApplyReceiptItemOutcome.Fail(
                    item.Index,
                    "SPAN_TOO_LARGE",
                    $"目标区间长度 {resolution.Length} 超过单次 replace_span 允许的最大跨度 {MaxReplaceSpanChars}，请拆小范围。",
                    resolution.AnchorPreview));
                continue;
            }

            planned.Add(new PlannedEdit
            {
                Index = item.Index,
                Start = resolution.Start,
                Length = resolution.Length,
                Content = item.Content!,
                AnchorPreview = resolution.AnchorPreview
            });
        }

        var overlapped = new HashSet<int>();
        for (int i = 0; i < planned.Count; i++)
        {
            for (int j = i + 1; j < planned.Count; j++)
            {
                if (EditsOverlap(planned[i], planned[j]))
                {
                    overlapped.Add(planned[i].Index);
                    overlapped.Add(planned[j].Index);
                }
            }
        }

        List<PlannedEdit> toApply = planned.Where(p => !overlapped.Contains(p.Index)).OrderBy(p => p.Start).ToList();
        if (toApply.Count > 0)
        {
            document.UndoStack.StartUndoGroup();
            try
            {
                foreach (PlannedEdit edit in toApply.OrderByDescending(e => e.Start))
                {
                    document.Replace(edit.Start, edit.Length, edit.Content);
                }
            }
            finally
            {
                document.UndoStack.EndUndoGroup();
            }
        }

        var byIndex = new Dictionary<int, ApplyReceiptItemOutcome>();
        int cumulativeDelta = 0;
        foreach (PlannedEdit edit in toApply)
        {
            int finalStart = edit.Start + cumulativeDelta;
            cumulativeDelta += edit.Content.Length - edit.Length;
            byIndex[edit.Index] = BuildSuccessOutcome(document, originalText, edit.Index, edit.Start, edit.Length, edit.Content, finalStart);
        }

        foreach (int overlapIndex in overlapped)
        {
            ParsedItem sourceItem = items.First(i => i.Index == overlapIndex);
            string? preview = !string.IsNullOrWhiteSpace(sourceItem.Anchor)
                ? Preview(sourceItem.Anchor)
                : Preview(sourceItem.StartAnchor ?? string.Empty);
            byIndex[overlapIndex] = ApplyReceiptItemOutcome.Fail(
                overlapIndex,
                "OVERLAPPING_EDITS",
                "该项与同批其他 edits 的目标区间重叠，为避免相互覆盖未写入。",
                preview);
        }

        foreach (ApplyReceiptItemOutcome itemOutcome in itemOutcomes)
        {
            byIndex[itemOutcome.Index] = itemOutcome;
        }

        var allOrdered = items.Select(i => byIndex[i.Index]).OrderBy(o => o.Index).ToList();
        return new ApplyEditOutcomeDocument
        {
            AllSucceeded = allOrdered.Count > 0 && allOrdered.All(o => o.Success),
            Items = allOrdered
        };
    }

    private static ApplyReceiptItemOutcome BuildSuccessOutcome(
        TextDocument document,
        string originalText,
        int index,
        int start,
        int length,
        string content,
        int finalStart)
    {
        int contextStart = Math.Max(0, finalStart - 24);
        int contextBeforeLen = finalStart - contextStart;
        int afterStart = finalStart + content.Length;
        int contextAfterLen = Math.Min(24, document.TextLength - afterStart);
        return new ApplyReceiptItemOutcome
        {
            Index = index,
            Success = true,
            Message = "已写入编辑器缓冲区（未保存）。",
            ReplacedChars = length,
            FinalStart = finalStart,
            WrittenText = content,
            OriginalText = originalText.Substring(start, length),
            ContextBefore = contextBeforeLen > 0 ? document.GetText(contextStart, contextBeforeLen) : string.Empty,
            ContextAfter = contextAfterLen > 0 ? document.GetText(afterStart, contextAfterLen) : string.Empty
        };
    }

    private static bool EditsOverlap(PlannedEdit a, PlannedEdit b)
    {
        if (a.Length == 0 && b.Length == 0)
        {
            return a.Start == b.Start;
        }

        if (a.Length == 0) return a.Start >= b.Start && a.Start <= b.Start + b.Length;
        if (b.Length == 0) return b.Start >= a.Start && b.Start <= a.Start + a.Length;
        return a.Start < b.Start + b.Length && b.Start < a.Start + a.Length;
    }

    private static SpanResolution ResolveSpan(NormalizedTextMap map, ParsedItem item)
    {
        string previewSource = !string.IsNullOrWhiteSpace(item.Anchor) ? item.Anchor! : item.StartAnchor!;
        string anchorPreview = Preview(previewSource);
        bool isInsertAfter = item.Mode == "insert_after";
        bool isInsertBefore = item.Mode == "insert_before";

        if (!string.IsNullOrWhiteSpace(item.Anchor))
        {
            List<AnchorMatch> matches = FindMatches(map, item.Anchor!, item.ContextBefore);
            if (matches.Count == 0)
            {
                return SpanResolution.Fail("ANCHOR_NOT_FOUND",
                    "未找到精确锚点原文，请换用更短且逐字准确的原文片段，或补充 contextBefore / 基于最新文档修正。",
                    anchorPreview);
            }

            if (matches.Count > 1)
            {
                return SpanResolution.Fail("ANCHOR_NOT_UNIQUE",
                    $"锚点在文档中出现 {matches.Count} 次，请加长锚点或提供 contextBefore 消歧。",
                    anchorPreview,
                    matches.Count,
                    BuildContextExtras(map, matches));
            }

            AnchorMatch m = matches[0];
            if (isInsertAfter) return SpanResolution.Ok(m.Start + m.Length, 0, anchorPreview);
            if (isInsertBefore) return SpanResolution.Ok(m.Start, 0, anchorPreview);
            return SpanResolution.Ok(m.Start, m.Length, anchorPreview);
        }

        List<AnchorMatch> startMatches = FindMatches(map, item.StartAnchor!, item.ContextBefore);
        if (startMatches.Count == 0)
        {
            return SpanResolution.Fail("ANCHOR_NOT_FOUND", "未找到 start_anchor 原文，请修正段首锚点。", anchorPreview);
        }

        var endCandidates = FindMatches(map, item.EndAnchor!, contextBefore: null);
        var spanMatches = new List<AnchorMatch>();
        foreach (AnchorMatch startMatch in startMatches)
        {
            AnchorMatch? nearestEnd = endCandidates
                .Where(e => e.Start >= startMatch.Start + startMatch.Length && e.End > startMatch.Start)
                .OrderBy(e => e.Start)
                .FirstOrDefault();
            if (nearestEnd != null)
            {
                var candidate = new AnchorMatch(startMatch.Start, nearestEnd.End - startMatch.Start, startMatch.NormStart, nearestEnd.NormEnd);
                if (!spanMatches.Any(s => s.Start == candidate.Start && s.Length == candidate.Length))
                {
                    spanMatches.Add(candidate);
                }
            }
        }

        if (spanMatches.Count == 0)
        {
            return SpanResolution.Fail("ANCHOR_NOT_FOUND", "在 start_anchor 之后未找到合法的 end_anchor，无法圈定替换区间。", anchorPreview);
        }

        if (spanMatches.Count > 1)
        {
            return SpanResolution.Fail("ANCHOR_NOT_UNIQUE",
                $"首尾锚点组合出 {spanMatches.Count} 个不同区间，请加长段首或段尾锚点或补充 contextBefore。",
                anchorPreview,
                spanMatches.Count,
                BuildContextExtras(map, spanMatches));
        }

        if (isInsertAfter)
        {
            int insertEnd = endCandidates.Where(e => e.Start >= spanMatches[0].Start).OrderBy(e => e.Start).First().End;
            return SpanResolution.Ok(insertEnd, 0, anchorPreview);
        }

        if (isInsertBefore)
        {
            return SpanResolution.Ok(spanMatches[0].Start, 0, anchorPreview);
        }

        return SpanResolution.Ok(spanMatches[0].Start, spanMatches[0].Length, anchorPreview);
    }

    private static List<AnchorMatch> FindMatches(NormalizedTextMap map, string needleRaw, string? contextBefore)
    {
        string needleNorm = map.NormalizeFragment(needleRaw);
        if (needleNorm.Length == 0)
        {
            needleNorm = " ";
        }

        var matches = new List<AnchorMatch>();
        int from = 0;
        while (from <= map.NormalizedText.Length - needleNorm.Length)
        {
            int idx = map.NormalizedText.IndexOf(needleNorm, from, StringComparison.Ordinal);
            if (idx < 0) break;
            int start = map.NormStartMap[idx];
            int end = map.NormEndMap[idx + needleNorm.Length - 1];
            if (!matches.Any(m => m.Start == start && m.Length == end - start))
            {
                matches.Add(new AnchorMatch(start, end - start, idx, idx + needleNorm.Length));
            }
            from = idx + 1;
        }

        if (matches.Count > 1 && !string.IsNullOrWhiteSpace(contextBefore))
        {
            string contextNorm = map.NormalizeFragment(contextBefore);
            if (contextNorm.Length > 0)
            {
                var contextMatches = new List<AnchorMatch>();
                int cFrom = 0;
                while ((cFrom <= map.NormalizedText.Length - contextNorm.Length) && (cFrom = map.NormalizedText.IndexOf(contextNorm, cFrom, StringComparison.Ordinal)) >= 0)
                {
                    contextMatches.Add(new AnchorMatch(map.NormStartMap[cFrom], 0, cFrom, cFrom + contextNorm.Length)
                    {
                        Length = map.NormEndMap[cFrom + contextNorm.Length - 1] - map.NormStartMap[cFrom]
                    });
                    cFrom++;
                }

                var filtered = matches.Where(m => contextMatches.Any(c =>
                    c.Start + c.Length <= m.Start
                    && IsAllWhitespace(map.SourceText, c.Start + c.Length, m.Start - (c.Start + c.Length)))).ToList();
                return filtered;
            }
        }

        return matches;
    }

    private static bool IsAllWhitespace(string text, int start, int length)
    {
        for (int i = start; i < start + length; i++)
        {
            if (!char.IsWhiteSpace(text[i]) && text[i] != '\u3000') return false;
        }
        return true;
    }

    private static List<string> BuildContextExtras(NormalizedTextMap map, List<AnchorMatch> matches)
    {
        return matches.Take(3).Select(m =>
        {
            int start = Math.Max(0, m.Start - 25);
            int end = Math.Min(map.SourceText.Length, m.Start + m.Length + 25);
            return map.SourceText.Substring(start, end - start);
        }).ToList();
    }

    private static JsonObject BuildResultRow(ApplyReceiptItemOutcome outcome)
    {
        if (outcome.Success)
        {
            return new JsonObject
            {
                ["index"] = outcome.Index,
                ["success"] = true,
                ["replaced_chars"] = outcome.ReplacedChars,
                ["written_chars"] = outcome.WrittenText.Length
            };
        }

        var obj = new JsonObject
        {
            ["index"] = outcome.Index,
            ["success"] = false,
            ["error_code"] = outcome.ErrorCode ?? string.Empty,
            ["message"] = outcome.Message
        };
        if (!string.IsNullOrEmpty(outcome.AnchorPreview))
        {
            obj["anchor_preview"] = outcome.AnchorPreview;
        }

        if (outcome.MatchCount > 0)
        {
            obj["match_count"] = outcome.MatchCount;
        }

        if (outcome.MatchesContext.Count > 0)
        {
            var arr = new JsonArray();
            foreach (string slice in outcome.MatchesContext) arr.Add(slice);
            obj["matches_context"] = arr;
        }

        return obj;
    }

    private static ApplyEditExecutionOutcome BuildItemFailureOutcome(int index, string code, string message)
    {
        var row = BuildResultRow(ApplyReceiptItemOutcome.Fail(index, code, message));
        string json = new JsonObject
        {
            ["success"] = false,
            ["results"] = new JsonArray(row),
            ["hint"] = "已成功的 index 已写入文档，严禁重复提交；如需重试只为失败的 index 重新调用。"
        }.ToJsonString(JsonOptions);
        return new ApplyEditExecutionOutcome
        {
            ResultJson = json,
            Receipt = null,
            AllSucceeded = false,
            SuccessfulItemCount = 0
        };
    }

    private static string Preview(string text)
    {
        string flat = text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ');
        return flat.Length <= 70 ? flat : flat[..70] + "…";
    }

    private static string? ReadString(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out string? s) ? s : null;

    private static ApplyEditExecutionOutcome BuildWholeCallError(string code, string message, List<string>? keys = null)
    {
        string json = JsonSerializer.Serialize(new
        {
            success = false,
            error_code = code,
            message,
            received_keys = keys ?? new List<string>(),
            results = Array.Empty<JsonObject>(),
            hint = "已成功的 index 已写入文档，严禁重复提交；如需重试只为失败的 index 重新调用。"
        }, JsonOptions);
        return new ApplyEditExecutionOutcome
        {
            ResultJson = json,
            Receipt = null,
            AllSucceeded = false,
            SuccessfulItemCount = 0
        };
    }

    private sealed class ParsedItem
    {
        public int Index { get; init; }
        public string Mode { get; set; } = string.Empty;
        public string? Anchor { get; set; }
        public string? StartAnchor { get; set; }
        public string? EndAnchor { get; set; }
        public string? ContextBefore { get; set; }
        public string? Content { get; set; }
        public string? InvalidMessage { get; set; }
    }

    private sealed class PlannedEdit
    {
        public int Index { get; init; }
        public int Start { get; init; }
        public int Length { get; init; }
        public string Content { get; init; } = string.Empty;
        public string AnchorPreview { get; init; } = string.Empty;
    }

    private sealed record AnchorMatch(int Start, int Length, int NormStart, int NormEnd)
    {
        public int End => Start + Length;
    }

    private sealed record SpanResolution(
        bool Success,
        int Start,
        int Length,
        string ErrorCode,
        string Message,
        string AnchorPreview,
        int MatchCount,
        List<string> MatchesContext)
    {
        public static SpanResolution Ok(int start, int length, string preview)
            => new(true, start, length, string.Empty, string.Empty, preview, 0, new List<string>());

        public static SpanResolution Fail(string code, string message, string preview, int matchCount = 0, List<string>? contexts = null)
            => new(false, -1, 0, code, message, preview, matchCount, contexts ?? new List<string>());
    }

    private sealed class ApplyReceiptItemOutcome
    {
        public int Index { get; init; }
        public bool Success { get; init; }
        public string Message { get; init; } = string.Empty;
        public string? ErrorCode { get; init; }
        public int ReplacedChars { get; init; }
        public int FinalStart { get; init; }
        public string WrittenText { get; init; } = string.Empty;
        public string OriginalText { get; init; } = string.Empty;
        public string ContextBefore { get; init; } = string.Empty;
        public string ContextAfter { get; init; } = string.Empty;
        public string AnchorPreview { get; init; } = string.Empty;
        public int MatchCount { get; init; }
        public List<string> MatchesContext { get; init; } = new();

        public static ApplyReceiptItemOutcome Fail(int index, string code, string message, string? preview = null)
            => new() { Index = index, Success = false, ErrorCode = code, Message = message, AnchorPreview = preview ?? string.Empty };
    }

    private sealed class ApplyEditOutcomeDocument
    {
        public bool AllSucceeded { get; set; }
        public List<ApplyReceiptItemOutcome> Items { get; set; } = new();
        public static ApplyEditOutcomeDocument FailWhole(string code, string message) => new()
        {
            AllSucceeded = false,
            Items = new List<ApplyReceiptItemOutcome> { ApplyReceiptItemOutcome.Fail(0, code, message) }
        };

        public static ApplyEditOutcomeDocument SingleFail(
            int index,
            string code,
            string message,
            string? preview = null,
            int matchCount = 0,
            List<string>? contexts = null) => new()
        {
            AllSucceeded = false,
            Items = new List<ApplyReceiptItemOutcome>
            {
                new()
                {
                    Index = index,
                    Success = false,
                    ErrorCode = code,
                    Message = message,
                    AnchorPreview = preview ?? string.Empty,
                    MatchCount = matchCount,
                    MatchesContext = contexts ?? new List<string>()
                }
            }
        };
    }

    private sealed class NormalizedTextMap
    {
        public string SourceText { get; }
        public string NormalizedText { get; }
        public int[] NormStartMap { get; }
        public int[] NormEndMap { get; }

        public NormalizedTextMap(string source)
        {
            SourceText = source;
            var sb = new StringBuilder();
            var starts = new List<int>();
            var ends = new List<int>();
            int i = 0;
            while (i < source.Length)
            {
                char c = source[i];
                if (IsWhitespace(c))
                {
                    int start = i;
                    while (i < source.Length && IsWhitespace(source[i])) i++;
                    sb.Append(' ');
                    starts.Add(start);
                    ends.Add(i);
                }
                else
                {
                    sb.Append(c);
                    starts.Add(i);
                    ends.Add(i + 1);
                    i++;
                }
            }

            starts.Add(source.Length);
            ends.Add(source.Length);
            NormalizedText = sb.ToString();
            NormStartMap = starts.ToArray();
            NormEndMap = ends.ToArray();
        }

        public string NormalizeFragment(string text)
        {
            var sb = new StringBuilder();
            bool inWs = false;
            foreach (char c in text)
            {
                if (IsWhitespace(c))
                {
                    if (!inWs) sb.Append(' ');
                    inWs = true;
                }
                else
                {
                    sb.Append(c);
                    inWs = false;
                }
            }

            return sb.ToString();
        }

        private static bool IsWhitespace(char c)
            => char.IsWhiteSpace(c) || c == '\u3000' || c == '\u00A0' || c == '\u200B';
    }
}
