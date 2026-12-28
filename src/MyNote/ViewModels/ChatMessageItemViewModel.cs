using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public interface IChatPanelActions
{
    bool CanInteract { get; }
    bool IsQaPanel { get; }
    Task CopyMessageAsync(ChatMessageItemViewModel item);
    Task RegenerateAsync(ChatMessageItemViewModel item);
    void BeginEdit(ChatMessageItemViewModel item);
    Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText);
    void CancelEdit(ChatMessageItemViewModel item);
    Task OpenReferenceAsync(ReferenceSnapshot reference);
}

public partial class ChatReferenceItemViewModel : ViewModelBase
{
    private readonly Func<ChatReferenceItemViewModel, Task> _onOpen;

    public ChatReferenceItemViewModel(ReferenceSnapshot model, Func<ChatReferenceItemViewModel, Task> onOpen)
    {
        Model = model;
        _onOpen = onOpen;
    }

    public ReferenceSnapshot Model { get; }

    public string FileName => Model.NoteFileName;

    public string Summary
    {
        get
        {
            string flat = Model.Text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
            return flat.Length <= 40 ? flat : flat[..40] + "…";
        }
    }

    public string DisplayLabel => $"{FileName}  ({Model.Score:0.00})  {Summary}";

    [RelayCommand]
    private Task OpenAsync() => _onOpen(this);
}

public partial class ChatMessageItemViewModel : ViewModelBase
{
    private readonly IChatPanelActions _actions;

    public ChatMessageItemViewModel(ChatMessageData model, IChatPanelActions actions)
    {
        Model = model;
        _actions = actions;
        _content = model.Content;
        _isStopped = model.IsStopped;
        _editDraft = model.Content;
        References = new ObservableCollection<ChatReferenceItemViewModel>(
            model.References.Select(r => new ChatReferenceItemViewModel(r, _ => _actions.OpenReferenceAsync(r))));
        ApplyReceipts = new ObservableCollection<ApplyReceiptViewModel>();
    }

    public ReviewRoundCardViewModel? ReviewRoundCard
    {
        get => _reviewRoundCard;
        set
        {
            if (SetProperty(ref _reviewRoundCard, value))
            {
                OnPropertyChanged(nameof(HasReviewRoundCard));
                NotifyActionState();
            }
        }
    }

    private ReviewRoundCardViewModel? _reviewRoundCard;
    public bool HasReviewRoundCard => ReviewRoundCard != null;

    public ChatMessageData Model { get; }

    public ObservableCollection<ChatReferenceItemViewModel> References { get; }

    public string Id => Model.Id;
    public string Role => Model.Role;
    public bool IsUser => Model.IsUser;
    public bool IsAssistant => Model.IsAssistant;
    public bool IsQaBubble => _actions.IsQaPanel;
    public bool IsExpansionBubble => !_actions.IsQaPanel;
    public bool ShowQaAssistantActions => IsAssistant && IsQaBubble;

    [ObservableProperty]
    private AskUserCardViewModel? _askUserCard;

    public ObservableCollection<ApplyReceiptViewModel> ApplyReceipts { get; }

    public bool HasAskUserCard => AskUserCard != null;
    public bool HasApplyReceipts => ApplyReceipts.Count > 0;

    partial void OnAskUserCardChanged(AskUserCardViewModel? value)
    {
        OnPropertyChanged(nameof(HasAskUserCard));
        NotifyActionState();
    }

    public void NotifyReceiptsChanged()
    {
        OnPropertyChanged(nameof(HasApplyReceipts));
        NotifyActionState();
    }

    public bool HasQuotedText => !string.IsNullOrEmpty(Model.QuotedText);

    public string QuotedText => Model.QuotedText ?? string.Empty;

    public string QuotedSourceLabel
    {
        get
        {
            string rel = Model.SourceNoteRelativePath ?? string.Empty;
            string normalized = rel.Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            string name = slash >= 0 && slash + 1 < normalized.Length ? normalized[(slash + 1)..] : normalized;
            return string.IsNullOrEmpty(name) ? "引用选区" : $"引用自：{name}";
        }
    }

    [ObservableProperty]
    private string _content;

    [ObservableProperty]
    private bool _isStopped;

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private string _editDraft;

    public bool HasBodyText => IsAssistant || !string.IsNullOrEmpty(Content);
    public bool ShowNormalBody => HasBodyText && !IsEditing;
    public bool ShowEditor => IsEditing;
    public bool ShowEditButton => IsUser && !IsEditing && _actions is not ExpansionChatViewModel { IsReviewMode: true };
    public bool HasReferences => IsAssistant && References.Count > 0;
    public string StoppedBadgeText => "已停止";
    public bool ShowAssistantTextBubble => IsAssistant && !string.IsNullOrEmpty(Content);
    public bool ActionButtonsEnabled => _actions.CanInteract;

    partial void OnContentChanged(string value)
    {
        OnPropertyChanged(nameof(HasBodyText));
        OnPropertyChanged(nameof(ShowNormalBody));
        OnPropertyChanged(nameof(ShowAssistantTextBubble));
    }

    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowNormalBody));
        OnPropertyChanged(nameof(ShowEditor));
        OnPropertyChanged(nameof(ShowEditButton));
    }

    public void ReloadFromModel()
    {
        Content = Model.Content;
        IsStopped = Model.IsStopped;
        EditDraft = Model.Content;
        References.Clear();
        foreach (ReferenceSnapshot r in Model.References)
        {
            References.Add(new ChatReferenceItemViewModel(r, _ => _actions.OpenReferenceAsync(r)));
        }

        OnPropertyChanged(nameof(HasReferences));
        OnPropertyChanged(nameof(ShowAssistantTextBubble));
    }

    public void NotifyActionState()
    {
        CopyCommand.NotifyCanExecuteChanged();
        RegenerateCommand.NotifyCanExecuteChanged();
        BeginEditCommand.NotifyCanExecuteChanged();
        ConfirmEditCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ActionButtonsEnabled));
        OnPropertyChanged(nameof(ShowEditButton));
        AskUserCard?.NotifyCanInteractChanged();
        ReviewRoundCard?.NotifyCanInteractChanged();
    }

    private bool CanInteract() => _actions.CanInteract;

    [RelayCommand]
    private Task CopyAsync() => _actions.CopyMessageAsync(this);

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private Task RegenerateAsync() => _actions.RegenerateAsync(this);

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private void BeginEdit() => _actions.BeginEdit(this);

    [RelayCommand(CanExecute = nameof(CanInteract))]
    private Task ConfirmEditAsync() => _actions.ConfirmEditAsync(this, EditDraft);

    [RelayCommand]
    private void CancelEdit() => _actions.CancelEdit(this);
}
