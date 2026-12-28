using System.Collections.ObjectModel;
using System.Text;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public sealed class ChatIndexFailedException : Exception
{
    public ChatIndexFailedException(string message, IReadOnlyList<string>? failedPaths = null) : base(message)
    {
        FailedPaths = failedPaths ?? Array.Empty<string>();
    }

    public IReadOnlyList<string> FailedPaths { get; }
}

public abstract partial class ChatPanelViewModelBase : ViewModelBase, IChatPanelActions, IDisposable
{
    protected readonly ChatDatabaseStore? Store;
    protected readonly ISemanticSearchService? SearchService;
    protected readonly IChatClient? ChatClient;
    protected readonly ModelProfileManager? ProfileManager;
    protected readonly ISettingsStore? SettingsStore;
    protected readonly WorkspaceViewModel Workspace;
    protected readonly IClipboardService? Clipboard;
    protected readonly IAppLogger? Logger;
    protected readonly AppPaths? Paths;
    protected readonly IChatDialogService Dialogs;

    protected readonly object StreamBufferSync = new();
    protected readonly StringBuilder StreamBuffer = new();
    private readonly object _persistSync = new();
    private Task _persistChain = Task.CompletedTask;
    private CancellationTokenSource? _activeCts;
    private Task? _activeTask;
    private readonly object _turnGateSync = new();
    private bool _turnGateActive;
    private Task? _initializeTask;
    protected bool LoadingState;

    protected ChatSessionData Session { get; set; } = new();

    protected ChatPanelViewModelBase(
        WorkspaceViewModel workspace,
        ChatDatabaseStore? store,
        ISemanticSearchService? searchService,
        IChatClient? chatClient,
        ModelProfileManager? profileManager,
        ISettingsStore? settingsStore,
        IClipboardService? clipboard = null,
        IAppLogger? logger = null,
        AppPaths? paths = null,
        IChatDialogService? dialogs = null)
    {
        Workspace = workspace;
        Store = store;
        SearchService = searchService;
        ChatClient = chatClient;
        ProfileManager = profileManager;
        SettingsStore = settingsStore;
        Clipboard = clipboard;
        Logger = logger;
        Paths = paths ?? workspace.Paths;
        Dialogs = dialogs ?? NullChatDialogService.Instance;
        Messages = new ObservableCollection<ChatMessageItemViewModel>();
    }

    public ObservableCollection<ChatMessageItemViewModel> Messages { get; }

    public abstract string SessionId { get; }
    public abstract bool IsQaPanel { get; }
    public bool IsExpansionPanel => !IsQaPanel;

    public IReadOnlyList<ReferenceSnapshot> AccumulatedReferenceSnapshot => Session.AccumulatedReferences.ToList();
    public IReadOnlyList<ReferenceSnapshot> OriginalReferenceSnapshot => Session.OriginalReferences.ToList();
    public ChatSessionData CurrentSessionData => Session;

    [ObservableProperty]
    private bool _isGenerating;

    [ObservableProperty]
    private string _inputPrompt = string.Empty;

    partial void OnInputPromptChanged(string value) => OnInputPromptChangedCore(value);

    protected virtual void OnInputPromptChangedCore(string value)
    {
    }

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    private string _noticeText = string.Empty;

    public bool HasErrorText => !string.IsNullOrEmpty(ErrorText);
    public bool HasNoticeText => !string.IsNullOrEmpty(NoticeText);
    public bool CanInteract => !IsGenerating;
    public bool IsNotGenerating => !IsGenerating;

    partial void OnIsGeneratingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanInteract));
        OnPropertyChanged(nameof(IsNotGenerating));
        ClearErrorCommand.NotifyCanExecuteChanged();
        ClearNoticeCommand.NotifyCanExecuteChanged();
        NotifyPanelCommandsCanExecute();
        foreach (ChatMessageItemViewModel item in Messages)
        {
            item.NotifyActionState();
        }

        NotifyPanelSpecificState();
    }

    protected virtual void NotifyPanelCommandsCanExecute()
    {
    }

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasErrorText));
    partial void OnNoticeTextChanged(string value) => OnPropertyChanged(nameof(HasNoticeText));

    protected virtual void NotifyPanelSpecificState()
    {
    }

    public Task InitializeAsync()
    {
        _initializeTask ??= InitializeCoreAsync();
        return _initializeTask;
    }

    protected virtual async Task InitializeCoreAsync()
    {
        if (Store != null)
        {
            Session = await Store.LoadSessionAsync(SessionId).ConfigureAwait(false);
        }
        else
        {
            Session.SessionId = SessionId;
        }

        if (string.IsNullOrWhiteSpace(Session.SessionId))
        {
            Session.SessionId = SessionId;
        }

        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            LoadingState = true;
            try
            {
                RebuildMessageItemsOnUi();
            }
            finally
            {
                LoadingState = false;
            }
        });
    }

    protected void RebuildMessageItemsOnUi()
    {
        Messages.Clear();
        foreach (ChatMessageData msg in Session.Messages.OrderBy(m => m.Sequence).Where(m => !m.IsTool).ToList())
        {
            Messages.Add(CreateMessageItem(msg));
        }

        NotifyPanelSpecificState();
    }

    protected virtual ChatMessageItemViewModel CreateMessageItem(ChatMessageData msg)
        => new(msg, this);

    protected long NextSequence() => Session.Messages.Count == 0 ? 1 : Session.Messages.Max(m => m.Sequence) + 1;

    protected Task PersistSessionAsync()
    {
        if (Store == null)
        {
            return Task.CompletedTask;
        }

        ChatSessionData clone = Session.Clone();
        lock (_persistSync)
        {
            _persistChain = _persistChain
                .ContinueWith(
                    _ => SavePersistSnapshotSafeAsync(clone),
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.Default)
                .Unwrap();
            return _persistChain;
        }
    }

    private async Task SavePersistSnapshotSafeAsync(ChatSessionData snapshot)
    {
        try
        {
            await Store!.SaveSessionAsync(snapshot, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger?.Log(AppLogLevel.Error, $"会话 {snapshot.SessionId} 持久化失败", ex);
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                ErrorText = "会话保存失败：" + ex.Message;
            });
        }
    }

    protected ModelProfile? GetValidatedActiveProfile()
    {
        ModelProfile? profile = ProfileManager?.GetActiveProfile();
        if (profile == null || string.IsNullOrWhiteSpace(profile.BaseUrl) || string.IsNullOrWhiteSpace(profile.ModelName))
        {
            ErrorText = "当前未激活有效的模型档案或 BaseUrl/模型名称缺失，请前往右上角“设置”页配置并激活模型档案。";
            return null;
        }

        return profile;
    }

    protected Task AddUserMessageOnUiAsync(ChatMessageData message)
    {
        return WorkspaceViewModel.RunOnUiAsync(() =>
        {
            Session.Messages.Add(message);
            Messages.Add(new ChatMessageItemViewModel(message, this));
            NotifyPanelSpecificState();
        });
    }

    protected Task RemoveMessagesOnUiAsync(Func<ChatMessageData, bool> predicate)
    {
        return WorkspaceViewModel.RunOnUiAsync(() =>
        {
            foreach (ChatMessageData msg in Session.Messages.Where(predicate).ToList())
            {
                Session.Messages.Remove(msg);
            }

            foreach (ChatMessageItemViewModel item in Messages.Where(i => predicate(i.Model)).ToList())
            {
                Messages.Remove(item);
            }

            NotifyPanelSpecificState();
        });
    }

    protected int CurrentTopK()
    {
        AppSettings? settings = SettingsStore?.Current;
        return Math.Max(1, settings?.TopK ?? SearchConstants.DefaultTopK);
    }

    protected async Task<List<ReferenceSnapshot>> RetrieveReferencesAsync(
        string query,
        IReadOnlyList<ChunkExclusion>? exclusions,
        CancellationToken token,
        string? includedNoteRelativePath = null)
    {
        if (SearchService == null || string.IsNullOrWhiteSpace(query))
        {
            return new List<ReferenceSnapshot>();
        }

        AppSettings? settings = SettingsStore?.Current;
        int topK = Math.Max(1, settings?.TopK ?? SearchConstants.DefaultTopK);
        double? threshold = settings is { SimilarityThresholdEnabled: true } ? settings.SimilarityThreshold : null;
        List<string>? includedPaths = includedNoteRelativePath != null
            ? new List<string> { includedNoteRelativePath }
            : null;
        SemanticSearchOptions options = exclusions is { Count: > 0 } || includedPaths != null
            ? new SemanticSearchOptions(exclusions, includedPaths)
            : SemanticSearchOptions.Default;

        SemanticSearchResult result = await SearchService
            .SearchAsync(query, topK, threshold, options, token)
            .ConfigureAwait(false);

        if (result.Status == SemanticSearchStatus.IndexFailed)
        {
            throw new ChatIndexFailedException(
                string.IsNullOrWhiteSpace(result.ErrorMessage) ? SearchConstants.PartialIndexFailureMessage : result.ErrorMessage,
                result.FailedNotePaths);
        }

        if (result.Status == SemanticSearchStatus.Canceled)
        {
            token.ThrowIfCancellationRequested();
            throw new OperationCanceledException("检索已取消。");
        }

        IEnumerable<SearchResultItem> selected = result.MainResults;
        if (includedPaths is { Count: > 0 })
        {
            var allowed = includedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            selected = selected.Where(item => allowed.Contains(SemanticSearchOptions.NormalizeRelativePath(item.RelativePath)));
        }

        return selected.Select(ReferenceSnapshot.FromSearchItem).ToList();
    }

    protected Task<bool> StartExclusiveTurnAsync(Func<CancellationToken, Task> bodyAsync)
    {
        ArgumentNullException.ThrowIfNull(bodyAsync);
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            return Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => StartExclusiveTurnAsync(bodyAsync));
        }

        lock (_turnGateSync)
        {
            if (_turnGateActive || IsGenerating)
            {
                return Task.FromResult(false);
            }

            _turnGateActive = true;
            _activeCts = new CancellationTokenSource();
            IsGenerating = true;
            CancellationToken token = _activeCts.Token;
            Task<bool> task = RunExclusiveScopeWithResultAsync(token, bodyAsync);
            _activeTask = task;
            return task;
        }
    }

    private async Task<bool> RunExclusiveScopeWithResultAsync(CancellationToken token, Func<CancellationToken, Task> bodyAsync)
    {
        await RunExclusiveScopeAsync(token, bodyAsync);
        return true;
    }

    private async Task RunExclusiveScopeAsync(CancellationToken token, Func<CancellationToken, Task> bodyAsync)
    {
        try
        {
            await bodyAsync(token);
        }
        catch (ChatIndexFailedException ex)
        {
            Logger?.Log(AppLogLevel.Error, "聊天 RAG 检索失败：" + ex.Message);
            await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = ex.Message);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = "已停止生成");
        }
        catch (Exception ex)
        {
            Logger?.Log(AppLogLevel.Error, "聊天轮次执行异常", ex);
            await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = "操作失败：" + ex.Message);
        }
        finally
        {
            await WorkspaceViewModel.RunOnUiAsync(() => IsGenerating = false);
            lock (StreamBufferSync)
            {
                StreamBuffer.Clear();
            }

            lock (_turnGateSync)
            {
                _activeCts?.Dispose();
                _activeCts = null;
                _turnGateActive = false;
            }
        }
    }

    protected async Task<ChatResult> SendRecordedChatAsync(
        ModelProfile profile,
        string systemPrompt,
        IReadOnlyList<ChatToolDefinition>? tools,
        Action<string>? onDelta,
        CancellationToken token,
        string? trailingUserMessage = null,
        long? throughSequence = null)
    {
        if (ChatClient == null)
        {
            throw new ChatClientException(ChatErrorKind.ConfigError, "聊天客户端未配置，无法发送请求。");
        }

        long effectiveThroughSequence = throughSequence
            ?? (Session.Messages.Count == 0 ? 0 : Session.Messages.Max(m => m.Sequence));
        List<ChatMessage> messages = ChatPromptBuilder.BuildRequestMessages(
            Session, systemPrompt, trailingUserMessage, effectiveThroughSequence);

        string toolsJson = global::MyNote.Services.ChatClient.SerializeToolsJson(tools);
        string modelName = profile.ModelName ?? string.Empty;
        Session.RequestHeaders ??= new List<ChatRequestHeaderRecord>();
        string reason = Session.RequestHeaders.Count == 0
            ? "initial"
            : HeaderMatches(Session.RequestHeaders[^1], modelName, systemPrompt, toolsJson) ? "append" : "change";

        Session.RequestHeaders.Add(new ChatRequestHeaderRecord
        {
            Index = Session.RequestHeaders.Count + 1,
            CreatedAt = DateTimeOffset.UtcNow,
            Reason = reason,
            ModelName = modelName,
            SystemPrompt = systemPrompt,
            ToolsJson = toolsJson,
            ThroughSequence = effectiveThroughSequence,
            TrailingUserMessage = string.IsNullOrEmpty(trailingUserMessage) ? null : trailingUserMessage,
            MessagesSha256 = ChatPromptBuilder.ComputeMessagesSha256(messages)
        });

        await PersistSessionAsync();
        return await ChatClient.SendAsync(profile, messages, onDelta, token, tools).ConfigureAwait(false);
    }

    private static bool HeaderMatches(ChatRequestHeaderRecord record, string modelName, string systemPrompt, string toolsJson)
        => string.Equals(record.ModelName, modelName, StringComparison.Ordinal)
           && string.Equals(record.SystemPrompt, systemPrompt, StringComparison.Ordinal)
           && string.Equals(record.ToolsJson, toolsJson, StringComparison.Ordinal);

    protected async Task RunAssistantGenerationAsync(
        ModelProfile profile,
        string systemPrompt,
        IReadOnlyList<ReferenceSnapshot> refsForBubble,
        CancellationToken token)
    {
        if (ChatClient == null)
        {
            ErrorText = "聊天客户端未配置，无法发送请求。";
            return;
        }

        long throughSequence = Session.Messages.Count == 0 ? 0 : Session.Messages.Max(m => m.Sequence);
        var assistant = new ChatMessageData
        {
            Id = Guid.NewGuid().ToString("N"),
            SessionId = SessionId,
            Role = ChatRoles.Assistant,
            Content = string.Empty,
            Sequence = NextSequence(),
            CreatedAt = DateTimeOffset.UtcNow,
            IsStopped = false,
            References = refsForBubble.Select(r => r.Clone()).ToList()
        };

        ChatMessageItemViewModel? bubble = null;
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            bubble = new ChatMessageItemViewModel(assistant, this);
            Messages.Add(bubble);
            NotifyPanelSpecificState();
        });

        lock (StreamBufferSync)
        {
            StreamBuffer.Clear();
        }

        Action<string> onDelta = delta =>
        {
            string snapshotText;
            lock (StreamBufferSync)
            {
                StreamBuffer.Append(delta);
                snapshotText = StreamBuffer.ToString();
            }

            Dispatcher.UIThread.Post(() =>
            {
                assistant.Content = snapshotText;
                if (bubble != null)
                {
                    bubble.Content = snapshotText;
                }
            }, DispatcherPriority.Normal);
        };

        try
        {
            ChatResult result = await SendRecordedChatAsync(profile, systemPrompt, null, onDelta, token, trailingUserMessage: null, throughSequence: throughSequence);
            string finalText = !string.IsNullOrEmpty(result.Content) ? result.Content : ReadStreamBuffer();
            if (result.CompletionState == ChatCompletionState.UserCancelled)
            {
                await FinalizeCancelledAssistantAsync(assistant, bubble, finalText);
            }
            else
            {
                await WorkspaceViewModel.RunOnUiAsync(() =>
                {
                    assistant.Content = finalText;
                    assistant.IsStopped = false;
                    if (!Session.Messages.Contains(assistant))
                    {
                        Session.Messages.Add(assistant);
                    }
                    if (bubble != null)
                    {
                        bubble.Content = finalText;
                        bubble.IsStopped = false;
                    }
                });
                await PersistSessionAsync();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            await FinalizeCancelledAssistantAsync(assistant, bubble, ReadStreamBuffer());
        }
        catch (ChatClientException ex) when (ex.Kind == ChatErrorKind.UserCancelled || token.IsCancellationRequested)
        {
            await FinalizeCancelledAssistantAsync(assistant, bubble, ex.PartialContent ?? ReadStreamBuffer());
        }
        catch (ChatClientException ex)
        {
            await RemoveDraftAssistantAsync(assistant);
            Logger?.Log(AppLogLevel.Warn, $"LLM 请求失败（{ex.Kind}）：{ex.Message}");
            string mapped = MapChatError(ex);
            await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = mapped);
        }
        catch (Exception ex)
        {
            await RemoveDraftAssistantAsync(assistant);
            Logger?.Log(AppLogLevel.Error, "LLM 请求未预期异常", ex);
            await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = "请求失败：" + ex.Message);
        }
    }

    protected string ReadStreamBuffer()
    {
        lock (StreamBufferSync)
        {
            return StreamBuffer.ToString();
        }
    }

    private async Task FinalizeCancelledAssistantAsync(ChatMessageData assistant, ChatMessageItemViewModel? bubble, string partialText)
    {
        if (!string.IsNullOrEmpty(partialText))
        {
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                assistant.Content = partialText;
                assistant.IsStopped = true;
                if (!Session.Messages.Contains(assistant))
                {
                    Session.Messages.Add(assistant);
                }
                if (bubble != null)
                {
                    bubble.Content = partialText;
                    bubble.IsStopped = true;
                }
            });
            await PersistSessionAsync();
        }
        else
        {
            await RemoveDraftAssistantAsync(assistant);
        }

        await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = "已停止生成");
    }

    private Task RemoveDraftAssistantAsync(ChatMessageData assistant)
    {
        return WorkspaceViewModel.RunOnUiAsync(() =>
        {
            Session.Messages.RemoveAll(m => m.Id == assistant.Id);
            var match = Messages.FirstOrDefault(i => i.Id == assistant.Id);
            if (match != null)
            {
                Messages.Remove(match);
            }

            NotifyPanelSpecificState();
        });
    }

    public static string MapChatError(ChatClientException ex)
    {
        return ex.Kind switch
        {
            ChatErrorKind.Timeout => ex.Message.Contains(ChatPromptBuilder.TimeoutMessage, StringComparison.Ordinal)
                ? ex.Message
                : $"{ChatPromptBuilder.TimeoutMessage}：{ex.Message}",
            ChatErrorKind.ContextLengthExceeded => ex.Message.Contains(ChatPromptBuilder.ContextFullMessage, StringComparison.Ordinal)
                ? ex.Message
                : $"{ChatPromptBuilder.ContextFullMessage}\n{ex.Message}",
            ChatErrorKind.ConfigError => $"{ex.Message}（请前往右上角“设置”页检查档案参数与 ExtraJson 配置）",
            _ => string.IsNullOrWhiteSpace(ex.Message) ? $"请求失败（{ex.Kind}）。" : ex.Message
        };
    }

    public async Task ShutdownAsync()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_activeTask != null)
        {
            try
            {
                await _activeTask.WaitAsync(TimeSpan.FromSeconds(8)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await PersistSessionAsync();
    }

    [RelayCommand]
    private void StopGeneration()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [RelayCommand]
    private void ClearError()
    {
        ErrorText = string.Empty;
    }

    [RelayCommand]
    private void ClearNotice()
    {
        NoticeText = string.Empty;
    }

    public virtual Task RegenerateAsync(ChatMessageItemViewModel item)
        => Task.CompletedTask;

    protected virtual bool CanEditUserMessages => true;

    public void BeginEdit(ChatMessageItemViewModel item)
    {
        if (IsGenerating || !item.IsUser || !CanEditUserMessages)
        {
            return;
        }

        foreach (ChatMessageItemViewModel other in Messages)
        {
            if (!ReferenceEquals(other, item) && other.IsEditing)
            {
                CancelEdit(other);
            }
        }

        item.EditDraft = item.Model.Content;
        item.IsEditing = true;
    }

    public void CancelEdit(ChatMessageItemViewModel item)
    {
        item.EditDraft = item.Model.Content;
        item.IsEditing = false;
    }

    public async Task CopyMessageAsync(ChatMessageItemViewModel item)
    {
        try
        {
            string raw = item.Model.Content ?? string.Empty;
            if (Clipboard != null)
            {
                await Clipboard.SetTextAsync(raw);
            }
            else
            {
                NoticeText = "当前环境剪贴板服务不可用。";
                return;
            }

            NoticeText = "已复制原文内容。";
        }
        catch (Exception ex)
        {
            ErrorText = "复制失败：" + ex.Message;
        }
    }

    public virtual Task SendAsync() => Task.CompletedTask;
    public abstract Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText);

    public async Task OpenReferenceAsync(ReferenceSnapshot reference)
    {
        ArgumentNullException.ThrowIfNull(reference);
        try
        {
            if (Paths == null)
            {
                ErrorText = "笔记根目录未配置，无法跳转参考来源。";
                return;
            }

            string fullPath = NotePathUtility.ResolveFromNotesRelativePath(Paths.NotesDirectory, reference.NoteRelativePath);
            NoteNavigationResult nav = await Workspace.OpenNoteAndSelectAsync(
                fullPath,
                reference.StartOffset,
                reference.Length,
                reference.Text,
                reference.LineHint,
                ensureEditMode: true);

            if (!nav.Success)
            {
                ErrorText = "参考来源定位失败：" + (nav.Message ?? "笔记内容已变动，未能定位片段。");
            }
        }
        catch (Exception ex) when (ex is NoteOperationException or IOException or UnauthorizedAccessException)
        {
            ErrorText = "参考来源跳转失败：" + ex.Message;
        }
    }

    public void Dispose()
    {
        try
        {
            _activeCts?.Cancel();
        }
        catch
        {
        }
    }
}
