using System.Collections.ObjectModel;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class ExpansionChatViewModel : ChatPanelViewModelBase
{
    public const string QuoteSelectionDisabledHint = "引用选区用于发起新扩写，请先点击顶部‘新对话’";
    public const string BudgetStopNotice = "已达本轮工具/输出预算上限，已停止自动继续；你可以继续发消息接手";
    public const string RerunNoRollbackNotice = "重跑不会撤销此前已写入的文档修改，如需回滚请先点对应回执的「撤销本次修改」。";
    public const string ToolArgumentOverflowNotice = "本次工具参数输出异常已中止";

    private static readonly JsonSerializerOptions ToolJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private readonly ExpansionEditExecutor _editExecutor;
    private readonly Dictionary<string, ChatMessageData> _deferredToolResultsByCallId = new(StringComparer.Ordinal);
    private readonly HashSet<string> _liveUndoableToolMessageIds = new(StringComparer.Ordinal);
    private string? _openedHistoryId;

    public ExpansionChatViewModel(
        WorkspaceViewModel workspace,
        ChatDatabaseStore? store = null,
        ISemanticSearchService? searchService = null,
        IChatClient? chatClient = null,
        ModelProfileManager? profileManager = null,
        ISettingsStore? settingsStore = null,
        IClipboardService? clipboard = null,
        IAppLogger? logger = null,
        AppPaths? paths = null,
        IChatDialogService? dialogs = null)
        : base(workspace, store, searchService, chatClient, profileManager, settingsStore, clipboard, logger, paths, dialogs)
    {
        HistoryItems = new ObservableCollection<ExpansionHistoryItemViewModel>();
        HistoryItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasHistoryRecords));
        PromptSuggestions = new ObservableCollection<PromptSuggestionItemViewModel>();
        _editExecutor = new ExpansionEditExecutor(workspace, Paths, logger);
        RefreshPromptSuggestions(ExpansionModes.Auto);
    }

    public override string SessionId => ChatSessionIds.Expansion;
    public override bool IsQaPanel => false;

    [ObservableProperty]
    private bool _isHistoryOpen;

    public ObservableCollection<ExpansionHistoryItemViewModel> HistoryItems { get; }

    public ObservableCollection<PromptSuggestionItemViewModel> PromptSuggestions { get; }

    [ObservableProperty]
    private int _selectedModeIndex;

    public IReadOnlyList<string> ModeOptions => ExpansionModes.DisplayNames;
    public string CurrentModeLabel => ExpansionModes.GetDisplayName(Session.ExpansionMode);
    public string CurrentModeKey => ExpansionModes.Normalize(Session.ExpansionMode);

    public bool HasHistoryRecords => HistoryItems.Count > 0;

    private string _workflowSummaryText = string.Empty;
    private string _workflowDetailText = string.Empty;

    public string WorkflowSummaryText
    {
        get => _workflowSummaryText;
        private set
        {
            if (SetProperty(ref _workflowSummaryText, value)) OnPropertyChanged(nameof(HasWorkflowSummary));
        }
    }

    public string WorkflowDetailText
    {
        get => _workflowDetailText;
        private set => SetProperty(ref _workflowDetailText, value);
    }

    public bool HasWorkflowSummary => !string.IsNullOrEmpty(WorkflowSummaryText);

    [ObservableProperty]
    private string _rerunNoticeText = string.Empty;

    public bool HasRerunNotice => !string.IsNullOrEmpty(RerunNoticeText);

    partial void OnRerunNoticeTextChanged(string value) => OnPropertyChanged(nameof(HasRerunNotice));

    public AskUserCardViewModel? PendingAskUserCard
        => Messages.Select(m => m.AskUserCard).FirstOrDefault(c => c is { IsInteractive: true });

    [ObservableProperty]
    private bool _referenceNotesEnabled = true;

    [ObservableProperty]
    private bool _hasDraftQuoteCard;

    [ObservableProperty]
    private string? _draftQuotedText;

    [ObservableProperty]
    private string? _draftSourceNoteRelativePath;

    [ObservableProperty]
    private int _draftSourceStartOffset;

    [ObservableProperty]
    private int _draftSourceEndOffset;

    [ObservableProperty]
    private string? _draftSourceTextSnapshot;

    [ObservableProperty]
    private string? _draftSourceNoteDisplay;

    public bool HasHistory => Session.Messages.Count > 0;
    public bool CanQuoteSelection => Session.Messages.Count == 0 && !IsGenerating;
    public bool ShowQuoteDisabledHint => !IsReviewMode && Session.Messages.Count > 0;
    public bool SessionHasSourceSelection => Session.HasSourceSelection;

    public string SourceSummaryLabel => Session.HasSourceSelection
        ? $"选区来源：{System.IO.Path.GetFileName(Session.SourceNoteRelativePath)}（{Session.SourceStartOffset}..{Session.SourceEndOffset}）"
        : "来源：纯文本输入（无选区快照）";

    public string QuoteDisabledHint => QuoteSelectionDisabledHint;

    public string DraftSourceHeaderText => string.IsNullOrEmpty(DraftSourceNoteDisplay)
        ? "引用选区"
        : $"引用来源：{DraftSourceNoteDisplay}";

    partial void OnDraftSourceNoteDisplayChanged(string? value) => OnPropertyChanged(nameof(DraftSourceHeaderText));

    partial void OnReferenceNotesEnabledChanged(bool value)
    {
        if (LoadingState)
        {
            return;
        }

        if (Session.ReferenceNotesEnabled != value)
        {
            Session.ReferenceNotesEnabled = value;
            _ = PersistSessionAsync();
        }
    }

    partial void OnHasDraftQuoteCardChanged(bool value) => OnPropertyChanged(nameof(CanQuoteSelection));

    public bool CanSwitchMode => !IsGenerating && !HasHistory;
    public bool ShowSendExpansionButton => ShowExpansionMessagesList && IsNotGenerating;

    protected override bool CanEditUserMessages => !IsReviewMode;

    partial void OnSelectedModeIndexChanged(int value)
    {
        if (value < 0 || value >= ExpansionModes.Keys.Count)
        {
            return;
        }

        string mode = ExpansionModes.FromIndex(value);
        string currentMode = ExpansionModes.Normalize(Session.ExpansionMode);
        if (mode != currentMode && !LoadingState)
        {
            if (IsGenerating || PendingAskUserCard is { IsInteractive: true })
            {
                SelectedModeIndex = ExpansionModes.GetIndex(currentMode);
                NoticeText = IsGenerating
                    ? "正在生成回复，不能切换模式；请先停止生成。"
                    : "当前有未提交的提问卡，请先作答或点击“新对话”后再切换模式。";
                return;
            }
            if (HasHistory || Session.Messages.Count > 0)
            {
                SelectedModeIndex = ExpansionModes.GetIndex(currentMode);
                NoticeText = "当前会话已有历史，切换 AI 扩写 / AI 审计请先点击“新对话”（或由编辑器右键发起新会话）。";
                return;
            }
        }

        RefreshPromptSuggestions(mode);
        Session.ExpansionMode = mode;
        OnPropertyChanged(nameof(CurrentModeLabel));
        OnPropertyChanged(nameof(CurrentModeKey));
        RefreshWorkflowSummary();
        ReviewState.IsActive = mode == ExpansionModes.Review;
        ReviewState.Normalize();
        RefreshReviewUiOnUi();
        OnPropertyChanged(nameof(ShowQuoteDisabledHint));
        OnPropertyChanged(nameof(CanSwitchMode));
        if (!LoadingState)
        {
            _ = PersistSessionAsync();
            if (HasHistory)
            {
                NoticeText = mode == ExpansionModes.Review
                    ? "已切换为「AI 审计」，后续消息按审计规则处理。"
                    : "已切换为「AI 扩写」，后续追问生效；点击“重做首轮”可重新生成首轮。";
            }
        }
    }

    private void RefreshPromptSuggestions(string mode)
    {
        PromptSuggestions.Clear();
        foreach ((string label, string prompt) in ExpansionModes.GetPromptSuggestionItems(mode))
        {
            PromptSuggestions.Add(new PromptSuggestionItemViewModel(label, prompt, text => ApplyPromptSuggestion(text)));
        }
    }

    private void SyncModeFromSessionOnUi()
    {
        string mode = ExpansionModes.Normalize(Session.ExpansionMode);
        Session.ExpansionMode = mode;
        RefreshWorkflowSummary();
        SelectedModeIndex = ExpansionModes.GetIndex(mode);
        RefreshPromptSuggestions(mode);
        OnPropertyChanged(nameof(CurrentModeLabel));
        OnPropertyChanged(nameof(CurrentModeKey));
    }

    protected override void NotifyPanelSpecificState()
    {
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(CanSwitchMode));
        OnPropertyChanged(nameof(ShowSendExpansionButton));

        OnPropertyChanged(nameof(CanQuoteSelection));
        OnPropertyChanged(nameof(ShowQuoteDisabledHint));
        OnPropertyChanged(nameof(SessionHasSourceSelection));
        OnPropertyChanged(nameof(SourceSummaryLabel));
        OnPropertyChanged(nameof(PendingAskUserCard));
        RefreshReviewUiOnUi();
        RefreshWorkflowSummary();
        if (!LoadingState)
        {
            QuoteCurrentSelectionCommand.NotifyCanExecuteChanged();
            RequoteSelectionCommand.NotifyCanExecuteChanged();
            ClearDraftQuoteCommand.NotifyCanExecuteChanged();
        }
    }

    protected override void NotifyPanelCommandsCanExecute()
    {
        SendExpansionCommand.NotifyCanExecuteChanged();
        NewConversationCommand.NotifyCanExecuteChanged();
        ApplyPromptSuggestionCommand.NotifyCanExecuteChanged();
        ReapplyModeToFirstTurnCommand.NotifyCanExecuteChanged();
        QuoteCurrentSelectionCommand.NotifyCanExecuteChanged();
        RequoteSelectionCommand.NotifyCanExecuteChanged();
        ClearDraftQuoteCommand.NotifyCanExecuteChanged();
    }

    protected override async Task InitializeCoreAsync()
    {
        await base.InitializeCoreAsync();
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            LoadingState = true;
            try
            {
                ReferenceNotesEnabled = Session.ReferenceNotesEnabled;
                SyncModeFromSessionOnUi();
                InitializeReviewModeOnUi();
            }
            finally
            {
                LoadingState = false;
            }
        });
        await EnsureRestoredToolHistoryCleanAsync();
        await RecoverInterruptedPlanStateAsync();
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    public void ApplyPromptSuggestion(string? suggestion)
    {
        if (string.IsNullOrWhiteSpace(suggestion))
        {
            return;
        }

        string text = suggestion.Trim();
        if (string.IsNullOrWhiteSpace(InputPrompt))
        {
            InputPrompt = text;
        }
        else if (!InputPrompt.Contains(text, StringComparison.Ordinal))
        {
            InputPrompt = InputPrompt.TrimEnd() + "\n" + text;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    public async Task ReapplyModeToFirstTurnAsync()
    {
        if (IsGenerating)
        {
            return;
        }

        ChatMessageItemViewModel? firstUser = Messages.FirstOrDefault(m => m.IsUser);
        if (firstUser == null)
        {
            return;
        }

        await ConfirmEditAsync(firstUser, firstUser.Model.Content);
    }

    public override async Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText)
    {
        if (IsGenerating || !item.IsUser)
        {
            return;
        }
        if (IsReviewMode)
        {
            NoticeText = "审计会话请使用问题卡片的决策/反馈操作或底部输入框继续。";
            return;
        }

        ChatMessageData? target = Session.Messages.FirstOrDefault(m => m.Id == item.Model.Id);
        if (target == null || !target.IsUser)
        {
            return;
        }

        var firstUser = Session.Messages.Where(m => m.IsUser).OrderBy(m => m.Sequence).FirstOrDefault();
        bool isFirst = firstUser != null && firstUser.Id == target.Id;
        string text = newText ?? string.Empty;

        if (!isFirst || string.IsNullOrEmpty(target.QuotedText))
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                ErrorText = "首轮或追问内容不能为空，请修改后再确认。";
                return;
            }
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null)
        {
            return;
        }

        ErrorText = string.Empty;
        NoticeText = string.Empty;
        RerunNoticeText = RerunNoRollbackNotice;

        // Pre-compute rollback base from current surviving turns before mutating accumulated references.
        List<ReferenceSnapshot>? rolledBackBase = null;
        if (!isFirst)
        {
            var lookup = Session.AccumulatedReferences.ToDictionary(r => r.Id, r => r, StringComparer.Ordinal);
            rolledBackBase = Session.OriginalReferences.Select(r => r.Clone()).ToList();
            foreach (ChatMessageData earlier in Session.Messages
                         .Where(m => m.IsUser && m.Sequence < target.Sequence)
                         .OrderBy(m => m.Sequence))
            {
                foreach (string addedId in earlier.AddedReferenceIds)
                {
                    if (rolledBackBase.Count >= ChatPromptBuilder.MaxAccumulatedReferences)
                    {
                        break;
                    }

                    if (lookup.TryGetValue(addedId, out ReferenceSnapshot? snapshot)
                        && !rolledBackBase.Any(r => string.Equals(r.Id, snapshot.Id, StringComparison.Ordinal)))
                    {
                        rolledBackBase.Add(snapshot.Clone());
                    }
                }
            }
        }

        await StartExclusiveTurnAsync(async token =>
        {
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                if (isFirst && !string.IsNullOrEmpty(target.QuotedText))
                {
                    string newPrompt = string.IsNullOrWhiteSpace(text) ? string.Empty : text;
                    target.Content = newPrompt;
                    Session.InitialPrompt = newPrompt;
                    Session.InitialKnowledgeText = target.QuotedText;
                    Session.OriginalReferences = new List<ReferenceSnapshot>();
                    Session.AccumulatedReferences = new List<ReferenceSnapshot>();
                    target.AddedReferenceIds = new List<string>();
                }
                else if (isFirst)
                {
                    target.Content = text;
                    Session.InitialKnowledgeText = text;
                    Session.InitialPrompt = string.Empty;
                    Session.OriginalReferences = new List<ReferenceSnapshot>();
                    Session.AccumulatedReferences = new List<ReferenceSnapshot>();
                    target.AddedReferenceIds = new List<string>();
                }
                else
                {
                    target.Content = text;
                    Session.AccumulatedReferences = rolledBackBase ?? new List<ReferenceSnapshot>();
                    target.AddedReferenceIds = new List<string>();
                }

                item.Content = target.Content;
                item.IsEditing = false;
            });

            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                List<ChatMessageData> kept = ToolCallHistorySanitizer.TruncateSessionAfterSequencePreservingPairs(Session.Messages, target.Sequence);
                Session.Messages.Clear();
                Session.Messages.AddRange(kept);
                Session.ExpansionWorkflow = new ExpansionWorkflowSnapshot();
                RebuildMessageItemsOnUi();
            });
            _deferredToolResultsByCallId.Clear();
            await PersistSessionAsync();

            if (isFirst)
            {
                if (ReferenceNotesEnabled && Session.HasSourceSelection)
                {
                    string query = ChatPromptBuilder.GetRetrievalUserText(target);
                    List<ReferenceSnapshot> initial = await RetrieveReferencesAsync(
                        query, BuildSourceExclusions(), token, Session.SourceNoteRelativePath);
                    await WorkspaceViewModel.RunOnUiAsync(() =>
                    {
                        Session.OriginalReferences = initial.Take(ChatPromptBuilder.MaxAccumulatedReferences).ToList();
                        Session.AccumulatedReferences = Session.OriginalReferences.Select(r => r.Clone()).ToList();
                    });
                    await PersistSessionAsync();
                }
            }
            else
            {
                await AppendFollowUpReferencesAsync(target, token);
            }

            await RunRoutedExpansionTurnAsync(profile, target, !isFirst, token);
        });
    }

    public override async Task SendAsync()
    {
        if (IsGenerating)
        {
            return;
        }

        if (IsReviewMode)
        {
            await SendReviewAsync();
            return;
        }

        bool initialHasHistory = Session.Messages.Count > 0;
        bool hasCard = HasDraftQuoteCard && !string.IsNullOrEmpty(DraftQuotedText);
        string promptText = InputPrompt ?? string.Empty;
        bool hasPrompt = !string.IsNullOrWhiteSpace(promptText);

        if (!initialHasHistory && !hasCard && !hasPrompt)
        {
            NoticeText = "请先选中知识点或输入内容";
            return;
        }
        if (initialHasHistory && !hasPrompt)
        {
            NoticeText = "请输入追问内容后再发送。";
            return;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null)
        {
            return;
        }

        string? draftQuotedText = DraftQuotedText;
        string? draftSnapshot = DraftSourceTextSnapshot;
        string? draftPath = DraftSourceNoteRelativePath;
        int draftStart = DraftSourceStartOffset;
        int draftEnd = DraftSourceEndOffset;

        bool started = await StartExclusiveTurnAsync(async token =>
        {
            ErrorText = string.Empty;
            NoticeText = string.Empty;
            RerunNoticeText = string.Empty;

            if (Session.Messages.Count == 0)
            {
                var first = new ChatMessageData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SessionId = SessionId,
                    Role = ChatRoles.User,
                    Sequence = NextSequence(),
                    CreatedAt = DateTimeOffset.UtcNow
                };

                if (hasCard)
                {
                    first.QuotedText = draftQuotedText;
                    first.Content = hasPrompt ? promptText : string.Empty;
                    first.HasSourceSelection = true;
                    first.SourceNoteRelativePath = draftPath;
                    first.SourceStartOffset = draftStart;
                    first.SourceEndOffset = draftEnd;
                    first.SourceTextSnapshot = draftSnapshot ?? draftQuotedText;
                    Session.InitialKnowledgeText = draftQuotedText!;
                    Session.InitialPrompt = first.Content;
                    Session.SourceNoteRelativePath = first.SourceNoteRelativePath;
                    Session.SourceStartOffset = first.SourceStartOffset;
                    Session.SourceEndOffset = first.SourceEndOffset;
                    Session.SourceTextSnapshot = first.SourceTextSnapshot;
                }
                else
                {
                    first.Content = promptText;
                    first.QuotedText = null;
                    first.HasSourceSelection = false;
                    Session.InitialKnowledgeText = promptText;
                    Session.InitialPrompt = string.Empty;
                    Session.SourceNoteRelativePath = null;
                    Session.SourceStartOffset = null;
                    Session.SourceEndOffset = null;
                    Session.SourceTextSnapshot = null;
                }

                InputPrompt = string.Empty;
                ClearDraftQuoteState();
                await AddUserMessageOnUiAsync(first);
                await RunExpansionFirstTurnAsync(profile, first, token);
                return;
            }

            var followUp = new ChatMessageData
            {
                Id = Guid.NewGuid().ToString("N"),
                SessionId = SessionId,
                Role = ChatRoles.User,
                Content = promptText,
                QuotedText = null,
                HasSourceSelection = false,
                Sequence = NextSequence(),
                CreatedAt = DateTimeOffset.UtcNow,
                AddedReferenceIds = new List<string>()
            };
            InputPrompt = string.Empty;
            if (PendingAskUserCard != null)
            {
                await SkipPendingAskUserCardOnUiAsync();
                Session.ExpansionWorkflow.ActiveStage = string.Empty;
                followUp.Sequence = NextSequence();
            }

            await AddUserMessageOnUiAsync(followUp);
            await RunExpansionFollowUpAsync(profile, followUp, token);
        });

        if (!started)
        {
            NoticeText = "正在处理上一条消息，本次重复发送已忽略（输入草稿已保留）。";
        }
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private Task SendExpansionAsync() => SendAsync();

    public IAsyncRelayCommand SendCommand => SendExpansionCommand;

    private async Task RunExpansionFirstTurnAsync(ModelProfile profile, ChatMessageData first, CancellationToken token)
    {
        await PersistSessionAsync();

        if (ReferenceNotesEnabled && Session.HasSourceSelection)
        {
            string query = ChatPromptBuilder.GetRetrievalUserText(first);
            List<ReferenceSnapshot> initial = await RetrieveReferencesAsync(
                query, BuildSourceExclusions(), token, Session.SourceNoteRelativePath);
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                Session.OriginalReferences = initial.Take(ChatPromptBuilder.MaxAccumulatedReferences).ToList();
                Session.AccumulatedReferences = Session.OriginalReferences.Select(r => r.Clone()).ToList();
            });
        }
        else
        {
            Session.OriginalReferences = new List<ReferenceSnapshot>();
            Session.AccumulatedReferences = new List<ReferenceSnapshot>();
        }

        await PersistSessionAsync();
        await RunRoutedExpansionTurnAsync(profile, first, false, token);
    }

    private async Task RunExpansionFollowUpAsync(ModelProfile profile, ChatMessageData followUp, CancellationToken token)
    {
        await AppendFollowUpReferencesAsync(followUp, token);
        await PersistSessionAsync();
        await RunRoutedExpansionTurnAsync(profile, followUp, true, token);
    }

    private async Task AppendFollowUpReferencesAsync(ChatMessageData followUp, CancellationToken token)
    {
        await WorkspaceViewModel.RunOnUiAsync(() => followUp.AddedReferenceIds = new List<string>());
        if (!ReferenceNotesEnabled || !Session.HasSourceSelection)
        {
            await PersistSessionAsync();
            return;
        }

        int topK = CurrentTopK();
        int maxPerTurn = (int)Math.Ceiling(topK / 2.0);
        string query = ChatPromptBuilder.BuildRetrievalQuery(Session.Messages, followUp);
        List<ReferenceSnapshot> hits = await RetrieveReferencesAsync(
            query, BuildSourceExclusions(), token, Session.SourceNoteRelativePath);

        var addedIds = new List<string>();
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            var accumulated = Session.AccumulatedReferences;
            string currentPath = SemanticSearchOptions.NormalizeRelativePath(Session.SourceNoteRelativePath!);
            int scopedCount = accumulated.Count(r => string.Equals(
                SemanticSearchOptions.NormalizeRelativePath(r.NoteRelativePath), currentPath, StringComparison.OrdinalIgnoreCase));
            foreach (ReferenceSnapshot candidate in hits)
            {
                if (addedIds.Count >= maxPerTurn || scopedCount >= ChatPromptBuilder.MaxAccumulatedReferences)
                {
                    break;
                }

                if (accumulated.Any(existing => ChatPromptBuilder.IsDuplicateReference(existing, candidate)))
                {
                    continue;
                }

                accumulated.Add(candidate);
                addedIds.Add(candidate.Id);
                scopedCount++;
            }

            followUp.AddedReferenceIds = addedIds;
            NotifyPanelSpecificState();
        });
    }

    private List<ChunkExclusion>? BuildSourceExclusions()
    {
        if (!Session.HasSourceSelection)
        {
            return null;
        }

        return new List<ChunkExclusion>
        {
            new(Session.SourceNoteRelativePath!, Session.SourceStartOffset, Session.SourceEndOffset, null)
        };
    }

    private List<ReferenceSnapshot> GetEffectiveExpansionReferences()
    {
        if (!Session.HasSourceSelection || string.IsNullOrWhiteSpace(Session.SourceNoteRelativePath))
        {
            return new List<ReferenceSnapshot>();
        }

        string currentPath = SemanticSearchOptions.NormalizeRelativePath(Session.SourceNoteRelativePath);
        IReadOnlyList<ChunkExclusion> exclusions = Session.SourceStartOffset.HasValue && Session.SourceEndOffset.HasValue
            ? BuildSourceExclusions() ?? (IReadOnlyList<ChunkExclusion>)Array.Empty<ChunkExclusion>()
            : Array.Empty<ChunkExclusion>();
        return Session.AccumulatedReferences
            .Where(r => string.Equals(
                SemanticSearchOptions.NormalizeRelativePath(r.NoteRelativePath), currentPath, StringComparison.OrdinalIgnoreCase))
            .Where(r => exclusions.All(ex => !ex.Matches(r.NoteRelativePath, r.StartOffset, r.EndOffset, r.ContentHash)))
            .Select(r => r.Clone())
            .ToList();
    }

    [RelayCommand(CanExecute = nameof(CanQuoteSelection))]
    public void QuoteCurrentSelection()
    {
        if (Session.Messages.Count > 0)
        {
            NoticeText = QuoteSelectionDisabledHint;
            return;
        }

        if (IsGenerating)
        {
            return;
        }

        EditorTabViewModel? tab = Workspace.GetFormattingTargetTab();
        if (tab == null || !Workspace.Tabs.Contains(tab))
        {
            NoticeText = "当前没有激活的笔记编辑器，无法引用选区。";
            return;
        }

        tab.SyncSelectionFromView();
        int start = tab.SelectionStart;
        int length = tab.SelectionLength;
        if (length <= 0)
        {
            NoticeText = "当前没有选中的文字";
            return;
        }

        if (string.IsNullOrWhiteSpace(tab.FilePath) || Paths == null)
        {
            NoticeText = "当前编辑器未关联笔记文件路径，无法固定引用选区。";
            return;
        }

        try
        {
            string relativePath = NotePathUtility.ToNotesRelativePath(Paths.NotesDirectory, tab.FilePath);
            string quoted = tab.Document.GetText(start, length);
            DraftQuotedText = quoted;
            DraftSourceTextSnapshot = quoted;
            DraftSourceNoteRelativePath = relativePath;
            DraftSourceStartOffset = start;
            DraftSourceEndOffset = start + length;
            DraftSourceNoteDisplay = Path.GetFileName(tab.FilePath);
            HasDraftQuoteCard = true;
            NoticeText = "已固定引用当前选区，卡片不随光标变化。";
        }
        catch (Exception ex) when (ex is NoteOperationException or ArgumentException)
        {
            ErrorText = "引用选区失败：" + ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(CanQuoteSelection))]
    private void RequoteSelection() => QuoteCurrentSelection();

    public IRelayCommand RequoteCommand => RequoteSelectionCommand;

    [RelayCommand(CanExecute = nameof(CanQuoteSelection))]
    public void ClearDraftQuote()
    {
        ClearDraftQuoteState();
        NoticeText = string.Empty;
    }

    private void ClearDraftQuoteState()
    {
        HasDraftQuoteCard = false;
        DraftQuotedText = null;
        DraftSourceNoteRelativePath = null;
        DraftSourceStartOffset = 0;
        DraftSourceEndOffset = 0;
        DraftSourceTextSnapshot = null;
        DraftSourceNoteDisplay = null;
    }

    [RelayCommand]
    public async Task ToggleHistoryAsync()
    {
        IsHistoryOpen = !IsHistoryOpen;
        if (IsHistoryOpen)
        {
            await RefreshHistoryAsync();
        }
    }

    [RelayCommand]
    public void CloseHistory() => IsHistoryOpen = false;

    public async Task RefreshHistoryAsync()
    {
        if (Store == null)
        {
            await WorkspaceViewModel.RunOnUiAsync(HistoryItems.Clear);
            return;
        }

        IReadOnlyList<ChatSessionSummary> summaries = await Store
            .ListSessionsByPrefixAsync(ChatSessionIds.ExpansionHistoryPrefix)
            .ConfigureAwait(false);

        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            HistoryItems.Clear();
            foreach (ChatSessionSummary summary in summaries)
            {
                HistoryItems.Add(new ExpansionHistoryItemViewModel(summary, this));
            }
        });
    }

    public async Task OpenHistoryItemAsync(ExpansionHistoryItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsGenerating || Store == null
            || !item.SessionId.StartsWith(ChatSessionIds.ExpansionHistoryPrefix, StringComparison.Ordinal))
        {
            return;
        }

        ChatDatabaseStore store = Store;
        bool started = await StartExclusiveTurnAsync(async token =>
        {
            try
            {
                if (!await ArchiveCurrentSessionAsync())
                {
                    return;
                }
                token.ThrowIfCancellationRequested();

                ChatSessionData loaded = await store.LoadSessionAsync(item.SessionId, token);
                token.ThrowIfCancellationRequested();
                if (loaded.Messages.Count == 0)
                {
                    await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = "该历史记录已为空或不存在。");
                    await RefreshHistoryAsync();
                    return;
                }

                loaded.SessionId = ChatSessionIds.Expansion;
                foreach (ChatMessageData msg in loaded.Messages)
                {
                    msg.SessionId = ChatSessionIds.Expansion;
                    msg.Id = Guid.NewGuid().ToString("N");
                }

                await WorkspaceViewModel.RunOnUiAsync(() =>
                {
                    LoadingState = true;
                    try
                    {
                        Session = loaded;
                        _openedHistoryId = item.SessionId;
                        ResetReviewDraftBindingSilently();
                        ReferenceNotesEnabled = Session.ReferenceNotesEnabled;
                        SyncModeFromSessionOnUi();
                        InitializeReviewModeOnUi();
                    }
                    finally
                    {
                        LoadingState = false;
                    }

                    InputPrompt = IsReviewMode ? ReviewState.InputDraft : string.Empty;
                    ClearDraftQuoteState();
                    ErrorText = string.Empty;
                    RerunNoticeText = string.Empty;
                    _deferredToolResultsByCallId.Clear();
                    NoticeText = IsReviewMode
                        ? "已打开历史 AI 审计会话，可继续协商或查看汇总。"
                        : "已打开历史 AI 扩写记录，可继续追问；修改笔记由模型通过工具完成。";
                    IsHistoryOpen = false;
                    RebuildMessageItemsOnUi();
                });
                await PersistSessionAsync();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Logger?.Log(AppLogLevel.Error, "打开 AI 辅助历史记录失败", ex);
                await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = "打开历史记录失败：" + ex.Message);
            }
        });

        if (!started)
        {
            NoticeText = "当前正在处理会话或生成任务，未切换历史。";
        }
    }

    public async Task DeleteHistoryItemAsync(ExpansionHistoryItemViewModel item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (IsGenerating || Store == null
            || !item.SessionId.StartsWith(ChatSessionIds.ExpansionHistoryPrefix, StringComparison.Ordinal))
        {
            return;
        }

        bool confirmed = await Dialogs.ConfirmAsync(
            "删除 AI 辅助历史",
            "确定删除这条历史记录吗？当前正在进行的会话不受影响。");
        if (!confirmed)
        {
            return;
        }

        try
        {
            await Store.DeleteSessionAsync(item.SessionId);
            if (string.Equals(_openedHistoryId, item.SessionId, StringComparison.Ordinal))
            {
                _openedHistoryId = null;
            }

            await RefreshHistoryAsync();
        }
        catch (Exception ex)
        {
            Logger?.Log(AppLogLevel.Error, "删除 AI 辅助历史记录失败", ex);
            ErrorText = "删除历史记录失败：" + ex.Message;
        }
    }

    protected virtual async Task<bool> ArchiveCurrentSessionAsync()
    {
        if (Store == null)
        {
            return true;
        }

        ChatSessionData? snapshot = await WorkspaceViewModel.RunOnUiAsync<ChatSessionData?>(() =>
        {
            if (Session.Messages.Count == 0)
            {
                return null;
            }

            ChatSessionData clone = Session.Clone();
            clone.SessionId = _openedHistoryId ?? ChatSessionIds.ExpansionHistoryPrefix + Guid.NewGuid().ToString("N");
            foreach (ChatMessageData msg in clone.Messages)
            {
                msg.Id = Guid.NewGuid().ToString("N");
            }
            return clone;
        });

        if (snapshot == null)
        {
            return true;
        }

        try
        {
            await Store.SaveSessionAsync(snapshot);
            return true;
        }
        catch (Exception ex)
        {
            Logger?.Log(AppLogLevel.Error, "归档扩写历史记录失败", ex);
            ErrorText = "历史会话保存失败，已取消本次切换以免丢失内容：" + ex.Message;
            return false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    public async Task NewConversationAsync()
    {
        if (IsGenerating)
        {
            return;
        }

        bool started = await StartExclusiveTurnAsync(async token =>
        {
            if (!await ArchiveCurrentSessionAsync())
            {
                return;
            }
            token.ThrowIfCancellationRequested();

            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                LoadingState = true;
                try
                {
                    Session.ClearExpansionHistoryAndSource(resetReferenceSwitch: true);
                    _openedHistoryId = null;
                    IsHistoryOpen = false;
                    ResetReviewDraftBindingSilently();
                    ReferenceNotesEnabled = true;
                    SyncModeFromSessionOnUi();
                }
                finally
                {
                    LoadingState = false;
                }

                InputPrompt = string.Empty;
                ClearDraftQuoteState();
                ErrorText = string.Empty;
                RerunNoticeText = string.Empty;
                _deferredToolResultsByCallId.Clear();
                NoticeText = "已开始新的 AI 扩写会话。";
                RebuildMessageItemsOnUi();
            });
            await PersistSessionAsync();
        });
        _ = started;
    }

}
