using System.Collections.ObjectModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class AskUserOptionViewModel : ViewModelBase
{
    private readonly Action<AskUserOptionViewModel>? _onSelectionChanged;

    public AskUserOptionViewModel(string id, string label, string description, bool recommended, Action<AskUserOptionViewModel> onChanged)
    {
        Id = string.IsNullOrWhiteSpace(id) ? "opt" : id.Trim();
        Label = string.IsNullOrWhiteSpace(label) ? Id : label.Trim();
        Description = description ?? string.Empty;
        Recommended = recommended;
        _onSelectionChanged = onChanged;
    }

    public string Id { get; }
    public string GroupName { get; set; } = string.Empty;
    public string Label { get; }
    public string Description { get; }
    public bool Recommended { get; }
    public bool HasDescription => !string.IsNullOrEmpty(Description);
    public string DisplayLabel => Recommended ? Label + "（推荐）" : Label;
    public string AutomationName => DisplayLabel;
    public string AutomationId => "AskUserOption_" + SanitizeId(Id);

    [ObservableProperty]
    private bool _isSelected;

    private bool _suppressCallback;

    partial void OnIsSelectedChanged(bool value)
    {
        if (!_suppressCallback) _onSelectionChanged?.Invoke(this);
    }

    internal void SetSelectedSilently(bool value)
    {
        _suppressCallback = true;
        IsSelected = value;
        _suppressCallback = false;
    }

    internal static string SanitizeId(string raw)
    {
        var sb = new StringBuilder();
        foreach (char c in raw)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        return sb.ToString();
    }
}

public partial class AskUserQuestionViewModel : ViewModelBase
{
    private readonly Action _onStateChanged;
    private bool _syncing;

    public AskUserQuestionViewModel(
        string sourceToolCallId,
        int questionIndex,
        string id,
        string question,
        string selectionMode,
        bool allowCustomInput,
        string? customInputPlaceholder,
        int? minSelections,
        int? maxSelections,
        Action onStateChanged)
    {
        SourceToolCallId = sourceToolCallId;
        Id = string.IsNullOrWhiteSpace(id) ? $"q{questionIndex + 1}" : id.Trim();
        QuestionText = string.IsNullOrWhiteSpace(question) ? "请补充你的选择或说明" : question.Trim();
        IsMulti = selectionMode == "multi";
        AllowCustomInput = allowCustomInput;
        CustomInputPlaceholder = string.IsNullOrWhiteSpace(customInputPlaceholder) ? "输入其他想法或补充说明…" : customInputPlaceholder!;
        MinSelections = minSelections ?? (IsMulti ? 1 : 0);
        MaxSelections = maxSelections ?? 0;
        GroupName = "AskUserGroup_" + AskUserOptionViewModel.SanitizeId(sourceToolCallId) + "_" + questionIndex;
        _onStateChanged = onStateChanged;
    }

    public string SourceToolCallId { get; }
    public string Id { get; }
    public string QuestionText { get; }
    public bool IsMulti { get; }
    public bool IsSingle => !IsMulti;
    public bool AllowCustomInput { get; set; }
    public string CustomInputPlaceholder { get; }
    public int MinSelections { get; }
    public int MaxSelections { get; }
    public string GroupName { get; }

    public ObservableCollection<AskUserOptionViewModel> Options { get; } = new();

    public bool HasOptions => Options.Count > 0;
    public bool ShowCustomInput => AllowCustomInput || !HasOptions;

    public string ConstraintHint => !IsMulti || MaxSelections <= 0
        ? string.Empty
        : $"请选择 {MinSelections}～{MaxSelections} 项";

    public bool IsSelectionValid
    {
        get
        {
            int count = Options.Count(o => o.IsSelected);
            if (IsMulti)
            {
                if (count < MinSelections) return false;
                if (MaxSelections > 0 && count > MaxSelections) return false;
                return true;
            }

            if (count == 1) return true;
            if (count == 0 && ShowCustomInput && !string.IsNullOrWhiteSpace(CustomText)) return true;
            return false;
        }
    }

    [ObservableProperty]
    private string _customText = string.Empty;

    public void InitializeSelectionForCustomText()
    {
        if (!string.IsNullOrWhiteSpace(CustomText) && IsSingle && !_syncing)
        {
            _syncing = true;
            foreach (AskUserOptionViewModel option in Options) option.SetSelectedSilently(false);
            _syncing = false;
        }
    }

    private bool _suppressCustomChange;

    partial void OnCustomTextChanged(string value)
    {
        if (_suppressCustomChange) return;
        InitializeSelectionForCustomText();
        NotifySelectionState();
    }

    public void NotifyOptionToggled(AskUserOptionViewModel changed)
    {
        if (_syncing) return;
        if (IsSingle && changed.IsSelected)
        {
            _syncing = true;
            foreach (AskUserOptionViewModel option in Options)
            {
                if (!ReferenceEquals(option, changed)) option.SetSelectedSilently(false);
            }
            if (!string.IsNullOrWhiteSpace(CustomText))
            {
                SetCustomTextSilently(string.Empty);
            }
            _syncing = false;
        }
        NotifySelectionState();
    }

    public void NotifySelectionState()
    {
        OnPropertyChanged(nameof(IsSelectionValid));
        _onStateChanged();
    }

    public void SetCustomTextSilently(string value)
    {
        _suppressCustomChange = true;
        CustomText = value;
        _suppressCustomChange = false;
    }

    public string BuildSummaryLine()
    {
        var selected = Options.Where(o => o.IsSelected).Select(o => o.Label).ToList();
        string text = string.Join("、", selected);
        if (!string.IsNullOrWhiteSpace(CustomText))
        {
            text = text.Length > 0 ? text + "；补充：" + CustomText.Trim() : CustomText.Trim();
        }
        if (text.Length == 0) text = "未选择";
        return $"{QuestionText} → {text}";
    }
}

public partial class AskUserCardViewModel : ViewModelBase
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly Func<bool> _canInteract;
    private readonly Func<AskUserCardViewModel, Task> _onSubmit;
    private readonly List<QuestionSourceMapping> _mappings = new();

    private sealed record QuestionSourceMapping(AskUserQuestionViewModel Question, ToolCallInfo SourceCall);

    private AskUserCardViewModel(
        IReadOnlyList<ToolCallInfo> askToolCalls,
        Func<bool> canInteract,
        Func<AskUserCardViewModel, Task> onSubmit)
    {
        AskToolCalls = askToolCalls.ToList();
        _canInteract = canInteract;
        _onSubmit = onSubmit;
    }

    public List<ToolCallInfo> AskToolCalls { get; }
    public ObservableCollection<AskUserQuestionViewModel> Questions { get; } = new();

    public string AutomationId => "AskUserCard";

    [ObservableProperty]
    private bool _isAnswered;

    [ObservableProperty]
    private bool _isSkipped;

    [ObservableProperty]
    private string _summaryText = string.Empty;

    public bool IsCollapsed => IsAnswered || IsSkipped;
    public bool IsInteractive => !IsCollapsed;
    public string StatusText => IsSkipped ? "已跳过" : IsAnswered ? "已提交" : "等待你的选择";

    public static AskUserCardViewModel CreatePending(
        IReadOnlyList<ToolCallInfo> askToolCalls,
        Func<bool> canInteract,
        Func<AskUserCardViewModel, Task> onSubmit)
    {
        var card = new AskUserCardViewModel(askToolCalls, canInteract, onSubmit);
        card.PopulateQuestions();
        return card;
    }

    public static AskUserCardViewModel CreateCompleted(
        IReadOnlyList<ToolCallInfo> askToolCalls,
        IReadOnlyDictionary<string, ChatMessageData> toolMessagesByCallId,
        Func<bool> canInteract,
        Func<AskUserCardViewModel, Task> onSubmit)
    {
        var card = new AskUserCardViewModel(askToolCalls, canInteract, onSubmit);
        card.PopulateQuestions();
        bool allSkipped = true;
        foreach (QuestionSourceMapping mapping in card._mappings)
        {
            if (!toolMessagesByCallId.TryGetValue(mapping.SourceCall.Id, out ChatMessageData? toolMessage)) continue;
            ApplyAnswerToQuestion(mapping.Question, toolMessage.Content);
        }

        foreach (ToolCallInfo call in card.AskToolCalls)
        {
            if (!toolMessagesByCallId.TryGetValue(call.Id, out ChatMessageData? msg) || !msg.Content.Contains("user_replied_directly", StringComparison.Ordinal))
            {
                allSkipped = false;
                break;
            }
        }

        card.IsSkipped = allSkipped;
        card.IsAnswered = true;
        card.SummaryText = card.BuildSummaryText();
        card.RefreshCommands();
        return card;
    }

    private void PopulateQuestions()
    {
        int globalIndex = 0;
        foreach (ToolCallInfo call in AskToolCalls)
        {
            List<ParsedQuestion> parsed = ParseQuestions(call.Function.Arguments);
            foreach (ParsedQuestion pq in parsed.Take(4))
            {
                var q = new AskUserQuestionViewModel(
                    call.Id,
                    globalIndex,
                    pq.Id,
                    pq.Question,
                    pq.SelectionMode,
                    pq.AllowCustomInput,
                    pq.CustomInputPlaceholder,
                    pq.MinSelections,
                    pq.MaxSelections,
                    OnQuestionStateChanged);
                if (pq.Options.Count == 0)
                {
                    q.AllowCustomInput = true;
                }

                foreach (ParsedOption po in pq.Options.Take(4))
                {
                    var optionVm = new AskUserOptionViewModel(po.Id, po.Label, po.Description, po.Recommended, opt => q.NotifyOptionToggled(opt))
                    {
                        GroupName = q.GroupName
                    };
                    q.Options.Add(optionVm);
                }

                if (q.IsSingle)
                {
                    AskUserOptionViewModel? recommended = q.Options.FirstOrDefault(o => o.Recommended) ?? q.Options.FirstOrDefault();
                    if (recommended != null) recommended.SetSelectedSilently(true);
                }

                Questions.Add(q);
                _mappings.Add(new QuestionSourceMapping(q, call));
                globalIndex++;
            }
        }
    }

    private void OnQuestionStateChanged()
    {
        RefreshCommands();
    }

    partial void OnIsAnsweredChanged(bool value) => RefreshVisibilityAndCommands();
    partial void OnIsSkippedChanged(bool value) => RefreshVisibilityAndCommands();
    partial void OnSummaryTextChanged(string value) => OnPropertyChanged(nameof(HasSummary));

    public bool HasSummary => !string.IsNullOrEmpty(SummaryText);

    private void RefreshVisibilityAndCommands()
    {
        OnPropertyChanged(nameof(IsCollapsed));
        OnPropertyChanged(nameof(IsInteractive));
        OnPropertyChanged(nameof(StatusText));
        RefreshCommands();
    }

    public bool CanSubmit => IsInteractive && _canInteract() && Questions.Count > 0 && Questions.All(q => q.IsSelectionValid);

    [RelayCommand(CanExecute = nameof(CanSubmit))]
    private Task SubmitAsync() => _onSubmit(this);

    public void NotifyCanInteractChanged()
    {
        foreach (AskUserQuestionViewModel q in Questions) q.NotifySelectionState();
        SubmitCommand.NotifyCanExecuteChanged();
    }

    private void RefreshCommands()
    {
        SubmitCommand.NotifyCanExecuteChanged();
    }

    public Dictionary<string, string> BuildAnswerJsonByToolCallId()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ToolCallInfo call in AskToolCalls)
        {
            var answers = _mappings
                .Where(m => string.Equals(m.SourceCall.Id, call.Id, StringComparison.Ordinal))
                .Select(m => new
                {
                    id = m.Question.Id,
                    selectedIds = m.Question.Options.Where(o => o.IsSelected).Select(o => o.Id).ToList(),
                    customText = m.Question.CustomText?.Trim() ?? string.Empty
                })
                .ToList();

            result[call.Id] = JsonSerializer.Serialize(new { answers }, JsonOptions);
        }

        return result;
    }

    public string BuildSummaryText()
    {
        var lines = Questions.Select(q => q.BuildSummaryLine()).ToList();
        return string.Join("\n", lines);
    }

    public void MarkSubmitted()
    {
        IsAnswered = true;
        SummaryText = BuildSummaryText();
    }

    public void MarkSkipped()
    {
        IsSkipped = true;
        IsAnswered = true;
        SummaryText = "卡片已跳过，按你在输入框中直接发送的内容继续。";
    }

    private static void ApplyAnswerToQuestion(AskUserQuestionViewModel question, string toolContent)
    {
        try
        {
            if (JsonNode.Parse(toolContent) is not JsonObject root || root["answers"] is not JsonArray answers) return;
            foreach (JsonNode? item in answers)
            {
                if (item is not JsonObject obj) continue;
                string? id = obj["id"] is JsonValue iv && iv.TryGetValue<string>(out string? s) ? s : null;
                if (!string.Equals(id, question.Id, StringComparison.Ordinal)) continue;
                var selected = new HashSet<string>(StringComparer.Ordinal);
                if (obj["selectedIds"] is JsonArray arr)
                {
                    foreach (JsonNode? node in arr)
                    {
                        if (node is JsonValue v && v.TryGetValue<string>(out string? sid)) selected.Add(sid);
                    }
                }

                foreach (AskUserOptionViewModel option in question.Options)
                {
                    option.SetSelectedSilently(selected.Contains(option.Id));
                }

                if (obj["customText"] is JsonValue cv && cv.TryGetValue<string>(out string? custom) && custom != null)
                {
                    question.SetCustomTextSilently(custom);
                }
            }
        }
        catch (JsonException)
        {
        }
    }

    private sealed record ParsedQuestion(
        string Id,
        string Question,
        string SelectionMode,
        bool AllowCustomInput,
        string? CustomInputPlaceholder,
        int? MinSelections,
        int? MaxSelections,
        List<ParsedOption> Options);

    private sealed record ParsedOption(string Id, string Label, string Description, bool Recommended);

    private static List<ParsedQuestion> ParseQuestions(string arguments)
    {
        try
        {
            if (JsonNode.Parse(arguments) is JsonObject root && root["questions"] is JsonArray array && array.Count > 0)
            {
                var list = new List<ParsedQuestion>();
                foreach (JsonNode? node in array)
                {
                    if (node is not JsonObject obj) continue;
                    string mode = ReadStr(obj["selectionMode"]) == "multi" ? "multi" : "single";
                    bool allowCustom = !(obj["allowCustomInput"] is JsonValue lv && lv.TryGetValue<bool>(out bool b) && !b);
                    var opts = new List<ParsedOption>();
                    if (obj["options"] is JsonArray optArr)
                    {
                        foreach (JsonNode? on in optArr)
                        {
                            if (on is not JsonObject oo) continue;
                            string oid = ReadStr(oo["id"]) ?? $"opt{opts.Count + 1}";
                            string label = ReadStr(oo["label"]) ?? oid;
                            bool rec = mode == "single" && oo["recommended"] is JsonValue rv && rv.TryGetValue<bool>(out bool rb) && rb;
                            opts.Add(new ParsedOption(oid, label, ReadStr(oo["description"]) ?? string.Empty, rec));
                        }
                    }

                    list.Add(new ParsedQuestion(
                        ReadStr(obj["id"]) ?? $"q{list.Count + 1}",
                        ReadStr(obj["question"]) ?? string.Empty,
                        mode,
                        allowCustom,
                        ReadStr(obj["customInputPlaceholder"]),
                        ReadInt(obj["minSelections"]),
                        ReadInt(obj["maxSelections"]),
                        opts));
                }

                if (list.Count > 0) return list;
            }
        }
        catch (JsonException)
        {
        }

        return new List<ParsedQuestion>
        {
            new("q1", "请补充说明你的需求或选择方向", "single", true, "请在此输入你的补充说明…", null, null, new List<ParsedOption>())
        };
    }

    private static string? ReadStr(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out string? s) ? s : null;

    private static int? ReadInt(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<int>(out int i)) return Math.Max(0, i);
            if (v.TryGetValue<long>(out long l)) return (int)Math.Clamp(l, 0, int.MaxValue);
        }
        return null;
    }
}

public partial class ApplyReceiptViewModel : ViewModelBase
{
    private readonly Func<ApplyReceiptViewModel, Task> _onUndo;
    private readonly bool _canUndoInSession;

    public ApplyReceiptViewModel(ApplyEditReceiptData data, bool canUndoInSession, Func<ApplyReceiptViewModel, Task> onUndo)
    {
        Data = data;
        _canUndoInSession = canUndoInSession;
        _onUndo = onUndo;
        StatusLines = data.Items
            .OrderBy(i => i.Index)
            .Select(i => i.Success
                ? $"#{i.Index} 已写入：{Shorten(i.WrittenText, 36)}（替换原文 {i.ReplacedChars} 字）"
                : $"#{i.Index} 失败（{i.ErrorCode}）：{i.Message}")
            .ToList();
        DetailsText = string.Join("\n\n", data.Items.Where(i => i.Success).Select(i =>
            $"#{i.Index} 修改前：\n{(i.OriginalText.Length > 0 ? i.OriginalText : "（纯插入，无删除原文）")}\n修改后：\n{i.WrittenText}"));
    }

    public ApplyEditReceiptData Data { get; }
    public string SourceToolMessageId { get; set; } = string.Empty;
    public string Summary => Data.Summary;
    public List<string> StatusLines { get; }
    public string DetailsText { get; }
    public bool HasDetails => Data.Items.Any(i => i.Success);

    [ObservableProperty]
    private bool _isDetailsExpanded;

    public bool ShowUndoLink => !Data.IsUndone && Data.Items.Any(i => i.Success);
    public bool CanUndo => ShowUndoLink && _canUndoInSession;
    public string UndoToolTip => CanUndo ? "精确回滚本次 AI 写入（不影响后续其他输入）" : "历史回执跨进程不可撤销，或本次修改已撤销";

    partial void OnIsDetailsExpandedChanged(bool value) => OnPropertyChanged(nameof(DetailsToggleText));

    public string DetailsToggleText => IsDetailsExpanded ? "收起改动" : "查看改动";

    [RelayCommand]
    private void ToggleDetails() => IsDetailsExpanded = !IsDetailsExpanded;

    [RelayCommand(CanExecute = nameof(CanUndo))]
    private Task UndoAsync() => _onUndo(this);

    public void RefreshUndoState()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(ShowUndoLink));
        OnPropertyChanged(nameof(UndoToolTip));
        UndoCommand.NotifyCanExecuteChanged();
    }

    private static string Shorten(string value, int max)
    {
        string flat = value.Replace("\r\n", " ").Replace('\n', ' ');
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
