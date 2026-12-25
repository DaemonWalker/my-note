using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class ExpansionChatViewModel : ChatPanelViewModelBase
{
    public const string NewChatConfirmMessage = "开始新对话将清空当前扩写会话，是否继续？";
    public const string QuoteSelectionDisabledHint = "引用选区用于发起新扩写，请先点击顶部‘新对话’";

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
    }

    public override string SessionId => ChatSessionIds.Expansion;
    public override bool IsQaPanel => false;

    [ObservableProperty]
    private bool _isHistoryOpen;

    public ObservableCollection<ExpansionHistoryItemViewModel> HistoryItems { get; }

    public bool HasHistoryRecords => HistoryItems.Count > 0;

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
    public bool ShowQuoteDisabledHint => Session.Messages.Count > 0;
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

    protected override void NotifyPanelSpecificState()
    {
        OnPropertyChanged(nameof(HasHistory));
        OnPropertyChanged(nameof(CanQuoteSelection));
        OnPropertyChanged(nameof(ShowQuoteDisabledHint));
        OnPropertyChanged(nameof(SessionHasSourceSelection));
        OnPropertyChanged(nameof(SourceSummaryLabel));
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
            }
            finally
            {
                LoadingState = false;
            }
        });
    }

    public override async Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText)
    {
        if (IsGenerating || !item.IsUser)
        {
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

            await RemoveMessagesOnUiAsync(m => m.Sequence > target.Sequence);
            await PersistSessionAsync();

            if (isFirst)
            {
                if (ReferenceNotesEnabled)
                {
                    string query = ChatPromptBuilder.GetRetrievalUserText(target);
                    List<ReferenceSnapshot> initial = await RetrieveReferencesAsync(query, BuildSourceExclusions(), token);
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

            List<ReferenceSnapshot> effective = Session.AccumulatedReferences.Select(r => r.Clone()).ToList();
            string systemPrompt = ChatPromptBuilder.BuildSystemPrompt(isExpansion: true, effective);
            List<ChatMessage> messages = ChatPromptBuilder.BuildChatMessages(Session, effective, systemPrompt);
            await RunAssistantGenerationAsync(profile, messages, effective, token);
        });
    }

    public override async Task SendAsync()
    {
        if (IsGenerating)
        {
            return;
        }

        ErrorText = string.Empty;
        NoticeText = string.Empty;

        bool hasHistory = Session.Messages.Count > 0;
        bool hasCard = HasDraftQuoteCard && !string.IsNullOrEmpty(DraftQuotedText);
        string promptText = InputPrompt ?? string.Empty;
        bool hasPrompt = !string.IsNullOrWhiteSpace(promptText);

        if (!hasHistory && !hasCard && !hasPrompt)
        {
            NoticeText = "请先选中知识点或输入内容";
            return;
        }

        if (hasHistory && !hasPrompt)
        {
            NoticeText = "请输入追问内容后再发送。";
            return;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null)
        {
            return;
        }

        if (!hasHistory)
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
                first.QuotedText = DraftQuotedText;
                first.Content = hasPrompt ? promptText : string.Empty;
                first.HasSourceSelection = true;
                first.SourceNoteRelativePath = DraftSourceNoteRelativePath;
                first.SourceStartOffset = DraftSourceStartOffset;
                first.SourceEndOffset = DraftSourceEndOffset;
                first.SourceTextSnapshot = DraftSourceTextSnapshot ?? DraftQuotedText;
                Session.InitialKnowledgeText = DraftQuotedText!;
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
            await StartExclusiveTurnAsync(ct => RunExpansionFirstTurnAsync(profile, first, ct));
            return;
        }

        if (!hasPrompt)
        {
            NoticeText = "请输入追问内容后再发送。";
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
        await AddUserMessageOnUiAsync(followUp);
        await StartExclusiveTurnAsync(ct => RunExpansionFollowUpAsync(profile, followUp, ct));
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private Task SendExpansionAsync() => SendAsync();

    public IAsyncRelayCommand SendCommand => SendExpansionCommand;

    private async Task RunExpansionFirstTurnAsync(ModelProfile profile, ChatMessageData first, CancellationToken token)
    {
        await PersistSessionAsync();

        if (ReferenceNotesEnabled)
        {
            string query = ChatPromptBuilder.GetRetrievalUserText(first);
            List<ReferenceSnapshot> initial = await RetrieveReferencesAsync(query, BuildSourceExclusions(), token);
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
        List<ReferenceSnapshot> effective = Session.AccumulatedReferences.Select(r => r.Clone()).ToList();
        string systemPrompt = ChatPromptBuilder.BuildSystemPrompt(isExpansion: true, effective);
        List<ChatMessage> messages = ChatPromptBuilder.BuildChatMessages(Session, effective, systemPrompt);
        await RunAssistantGenerationAsync(profile, messages, effective, token);
    }

    private async Task RunExpansionFollowUpAsync(ModelProfile profile, ChatMessageData followUp, CancellationToken token)
    {
        await AppendFollowUpReferencesAsync(followUp, token);
        await PersistSessionAsync();

        List<ReferenceSnapshot> effective = Session.AccumulatedReferences.Select(r => r.Clone()).ToList();
        string systemPrompt = ChatPromptBuilder.BuildSystemPrompt(isExpansion: true, effective);
        List<ChatMessage> messages = ChatPromptBuilder.BuildChatMessages(Session, effective, systemPrompt);
        await RunAssistantGenerationAsync(profile, messages, effective, token);
    }

    private async Task AppendFollowUpReferencesAsync(ChatMessageData followUp, CancellationToken token)
    {
        await WorkspaceViewModel.RunOnUiAsync(() => followUp.AddedReferenceIds = new List<string>());
        if (!ReferenceNotesEnabled)
        {
            await PersistSessionAsync();
            return;
        }

        int topK = CurrentTopK();
        int maxPerTurn = (int)Math.Ceiling(topK / 2.0);
        string query = ChatPromptBuilder.BuildRetrievalQuery(Session.Messages, followUp);
        List<ReferenceSnapshot> hits = await RetrieveReferencesAsync(query, BuildSourceExclusions(), token);

        var addedIds = new List<string>();
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            var accumulated = Session.AccumulatedReferences;
            foreach (ReferenceSnapshot candidate in hits)
            {
                if (addedIds.Count >= maxPerTurn || accumulated.Count >= ChatPromptBuilder.MaxAccumulatedReferences)
                {
                    break;
                }

                if (accumulated.Any(existing => ChatPromptBuilder.IsDuplicateReference(existing, candidate)))
                {
                    continue;
                }

                accumulated.Add(candidate);
                addedIds.Add(candidate.Id);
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

        try
        {
            if (!await ArchiveCurrentSessionAsync())
            {
                return;
            }

            ChatSessionData loaded = await Store.LoadSessionAsync(item.SessionId).ConfigureAwait(false);
            if (loaded.Messages.Count == 0)
            {
                NoticeText = "该历史记录已为空或不存在。";
                await RefreshHistoryAsync();
                return;
            }

            loaded.SessionId = ChatSessionIds.Expansion;
            foreach (ChatMessageData msg in loaded.Messages)
            {
                msg.SessionId = ChatSessionIds.Expansion;
                msg.Id = Guid.NewGuid().ToString("N");
            }

            _openedHistoryId = item.SessionId;
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                Session = loaded;
                LoadingState = true;
                try
                {
                    ReferenceNotesEnabled = Session.ReferenceNotesEnabled;
                }
                finally
                {
                    LoadingState = false;
                }

                InputPrompt = string.Empty;
                ClearDraftQuoteState();
                ErrorText = string.Empty;
                NoticeText = "已打开历史扩写记录，可继续追问或插入编辑器。";
                IsHistoryOpen = false;
                RebuildMessageItemsOnUi();
            });
            await PersistSessionAsync();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger?.Log(AppLogLevel.Error, "打开扩写历史记录失败", ex);
            ErrorText = "打开历史记录失败：" + ex.Message;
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
            "删除扩写历史",
            "确定删除这条历史扩写记录吗？当前正在进行的会话不受影响。");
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
            Logger?.Log(AppLogLevel.Error, "删除扩写历史记录失败", ex);
            ErrorText = "删除历史记录失败：" + ex.Message;
        }
    }

    private async Task<bool> ArchiveCurrentSessionAsync()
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
            await Store.SaveSessionAsync(snapshot).ConfigureAwait(false);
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

        if (Session.Messages.Count > 0)
        {
            bool confirmed = await Dialogs.ConfirmAsync("新对话确认", NewChatConfirmMessage);
            if (!confirmed)
            {
                return;
            }
        }

        if (!await ArchiveCurrentSessionAsync())
        {
            return;
        }

        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            _openedHistoryId = null;
            IsHistoryOpen = false;
            Session.ClearExpansionHistoryAndSource(resetReferenceSwitch: true);
            LoadingState = true;
            try
            {
                ReferenceNotesEnabled = true;
            }
            finally
            {
                LoadingState = false;
            }

            InputPrompt = string.Empty;
            ClearDraftQuoteState();
            ErrorText = string.Empty;
            NoticeText = "已开始新的扩写会话。";
            RebuildMessageItemsOnUi();
        });
        await PersistSessionAsync();
        NotifyPanelSpecificState();
    }

    public override bool CanReplace(ChatMessageItemViewModel item)
        => item.IsAssistant && Session.HasSourceSelection;

    public override async Task InsertToCursorAsync(ChatMessageItemViewModel item)
    {
        if (item == null || !item.IsAssistant)
        {
            return;
        }

        string content = item.Model.Content ?? string.Empty;

        if (Session.HasSourceSelection)
        {
            string? sourceAbs = Session.ResolveSourceNotePath(Paths?.NotesDirectory ?? string.Empty);
            bool sourceOpen = sourceAbs != null && Workspace.Tabs.Any(t => NotePathUtility.IsPathEqual(t.FilePath, sourceAbs));
            if (!sourceOpen)
            {
                NoticeText = "原引用笔记的标签页已关闭，已中止插入，未修改任何笔记。";
                return;
            }
        }

        EditorTabViewModel? target = Workspace.GetFormattingTargetTab();
        if (target == null || !Workspace.Tabs.Contains(target))
        {
            NoticeText = "当前没有打开的笔记编辑器，已中止插入。";
            return;
        }

        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            target.SyncSelectionFromView();
            int caret = target.SelectionStart;
            var doc = target.Document;
            doc.UndoStack.StartUndoGroup();
            try
            {
                doc.Replace(caret, 0, content);
            }
            finally
            {
                doc.UndoStack.EndUndoGroup();
            }

            target.SyncSelection(caret + content.Length, 0);
            target.SelectRangeAndFocus(caret + content.Length, 0);
        });

        NoticeText = "已插入到最近激活编辑器光标位置（未保存，可按 Ctrl+Z 撤销）。";
    }

    public override async Task ReplaceSelectedSourceAsync(ChatMessageItemViewModel item)
    {
        if (item == null || !item.IsAssistant)
        {
            return;
        }

        if (!Session.HasSourceSelection)
        {
            NoticeText = "纯输入来源不支持替换选中内容：需引用选区才能替换原始选区。";
            return;
        }

        if (Paths == null)
        {
            ErrorText = "笔记根目录未配置，无法定位原选区。";
            return;
        }

        string? sourceAbs = Session.ResolveSourceNotePath(Paths.NotesDirectory);
        EditorTabViewModel? sourceTab = sourceAbs == null
            ? null
            : Workspace.Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, sourceAbs));
        if (sourceTab == null)
        {
            NoticeText = "原引用笔记的标签页已关闭，已中止替换，未修改任何笔记。";
            return;
        }

        string content = item.Model.Content ?? string.Empty;
        bool replaced = false;
        string? failureReason = null;

        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            string docText = sourceTab.Document.Text;
            int start = Session.SourceStartOffset ?? -1;
            int end = Session.SourceEndOffset ?? -1;
            string snapshot = Session.SourceTextSnapshot ?? string.Empty;

            if (start < 0 || end < start || end > docText.Length)
            {
                failureReason = "原选区偏移范围越界（文档已变化），已中止替换。";
                return;
            }

            string currentSlice = docText.Substring(start, end - start);
            if (!string.Equals(currentSlice, snapshot, StringComparison.Ordinal))
            {
                failureReason = "原选区当前文本与原始快照不一致，已中止替换，未强行覆盖。";
                return;
            }

            var doc = sourceTab.Document;
            doc.UndoStack.StartUndoGroup();
            try
            {
                doc.Replace(start, end - start, content);
            }
            finally
            {
                doc.UndoStack.EndUndoGroup();
            }

            sourceTab.SyncSelection(start + content.Length, 0);
            sourceTab.SelectRangeAndFocus(start + content.Length, 0);
            replaced = true;
        });

        NoticeText = replaced
            ? "已替换原引用选区（未保存，可按 Ctrl+Z 一步撤销）。"
            : failureReason ?? "替换已中止。";
    }
}
