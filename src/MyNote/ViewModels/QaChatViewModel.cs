using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class QaChatViewModel : ChatPanelViewModelBase
{
    public QaChatViewModel(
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
    }

    public override string SessionId => ChatSessionIds.Qa;
    public override bool IsQaPanel => true;

    public override Task SendAsync()
    {
        if (IsGenerating)
        {
            return Task.CompletedTask;
        }

        ErrorText = string.Empty;
        NoticeText = string.Empty;
        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null)
        {
            return Task.CompletedTask;
        }

        string question = InputPrompt ?? string.Empty;
        if (string.IsNullOrWhiteSpace(question))
        {
            NoticeText = "请输入问题内容后再发送。";
            return Task.CompletedTask;
        }

        InputPrompt = string.Empty;
        var userMsg = new ChatMessageData
        {
            Id = Guid.NewGuid().ToString("N"),
            SessionId = SessionId,
            Role = ChatRoles.User,
            Content = question,
            Sequence = NextSequence(),
            CreatedAt = DateTimeOffset.UtcNow
        };

        return StartExclusiveTurnAsync(ct => RunQaTurnAsync(profile, userMsg, insertUser: true, ct));
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private Task SendChatAsync() => SendAsync();

    public IAsyncRelayCommand SendCommand => SendChatCommand;

    protected override void NotifyPanelCommandsCanExecute()
    {
        SendChatCommand.NotifyCanExecuteChanged();
        ClearChatCommand.NotifyCanExecuteChanged();
    }

    private async Task RunQaTurnAsync(ModelProfile profile, ChatMessageData userMsg, bool insertUser, CancellationToken token)
    {
        if (insertUser)
        {
            await AddUserMessageOnUiAsync(userMsg);
            await PersistSessionAsync();
        }

        string query = ChatPromptBuilder.BuildRetrievalQuery(Session.Messages, userMsg);
        List<ReferenceSnapshot> refs = await RetrieveReferencesAsync(query, null, token);

        userMsg.ModelContextText = ChatPromptBuilder.FormatReferenceContextBlock(refs, isExpansion: false);
        string systemPrompt = ChatPromptBuilder.BuildSystemPrompt(isExpansion: false);
        await RunAssistantGenerationAsync(profile, systemPrompt, refs, token);
    }

    public override async Task RegenerateAsync(ChatMessageItemViewModel item)
    {
        if (IsGenerating || !item.IsAssistant)
        {
            return;
        }

        ChatMessageData? target = Session.Messages.FirstOrDefault(m => m.Id == item.Model.Id);
        if (target == null || !target.IsAssistant)
        {
            return;
        }

        ChatMessageData? userBefore = Session.Messages
            .Where(m => m.IsUser && m.Sequence < target.Sequence)
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefault();
        if (userBefore == null)
        {
            ErrorText = "目标回复之前没有有效的用户提问，无法重新生成，未修改会话数据。";
            return;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null)
        {
            return;
        }

        ErrorText = string.Empty;
        NoticeText = string.Empty;
        await StartExclusiveTurnAsync(async token =>
        {
            await RemoveMessagesOnUiAsync(m => m.Sequence >= target.Sequence);
            await PersistSessionAsync();
            await RunQaTurnAsync(profile, userBefore, insertUser: false, token);
        });
    }

    public override Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText)
    {
        if (IsGenerating || !item.IsUser)
        {
            return Task.CompletedTask;
        }

        string text = newText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
        {
            ErrorText = "编辑内容不能为空，请修改后再确认。";
            return Task.CompletedTask;
        }

        ChatMessageData? target = Session.Messages.FirstOrDefault(m => m.Id == item.Model.Id);
        if (target == null || !target.IsUser)
        {
            return Task.CompletedTask;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null)
        {
            return Task.CompletedTask;
        }

        ErrorText = string.Empty;
        NoticeText = string.Empty;
        return StartExclusiveTurnAsync(async token =>
        {
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                target.Content = text;
                target.AddedReferenceIds = new List<string>();
                item.Content = text;
                item.IsEditing = false;
            });
            await RemoveMessagesOnUiAsync(m => m.Sequence > target.Sequence);
            await PersistSessionAsync();
            await RunQaTurnAsync(profile, target, insertUser: false, token);
        });
    }

    [RelayCommand(CanExecute = nameof(CanInteract))]
    public async Task ClearChatAsync()
    {
        if (IsGenerating)
        {
            return;
        }

        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            Session = new ChatSessionData { SessionId = SessionId, ReferenceNotesEnabled = true };
            Messages.Clear();
            ErrorText = string.Empty;
            NoticeText = "已清空当前问答会话。";
            InputPrompt = string.Empty;
            NotifyPanelSpecificState();
        });
        await PersistSessionAsync();
    }
}
