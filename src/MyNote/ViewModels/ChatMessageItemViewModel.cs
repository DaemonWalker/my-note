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
    bool CanReplace(ChatMessageItemViewModel item);
    Task CopyMessageAsync(ChatMessageItemViewModel item);
    Task RegenerateAsync(ChatMessageItemViewModel item);
    void BeginEdit(ChatMessageItemViewModel item);
    Task ConfirmEditAsync(ChatMessageItemViewModel item, string? newText);
    void CancelEdit(ChatMessageItemViewModel item);
    Task InsertToCursorAsync(ChatMessageItemViewModel item);
    Task ReplaceSelectedSourceAsync(ChatMessageItemViewModel item);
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
    }

    public ChatMessageData Model { get; }

    public ObservableCollection<ChatReferenceItemViewModel> References { get; }

    public string Id => Model.Id;
    public string Role => Model.Role;
    public bool IsUser => Model.IsUser;
    public bool IsAssistant => Model.IsAssistant;
    public bool IsQaBubble => _actions.IsQaPanel;
    public bool IsExpansionBubble => !_actions.IsQaPanel;
    public bool ShowQaAssistantActions => IsAssistant && IsQaBubble;
    public bool ShowExpansionAssistantActions => IsAssistant && IsExpansionBubble;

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
    public bool ShowEditButton => IsUser && !IsEditing;
    public bool HasReferences => IsAssistant && References.Count > 0;
    public string StoppedBadgeText => "已停止";
    public bool CanReplaceSelected => _actions.CanReplace(this);
    public bool ActionButtonsEnabled => _actions.CanInteract;
    public string ReplaceButtonToolTip => CanReplaceSelected
        ? "替换原始引用选区（校验原文未变后替换）"
        : "需引用选区才能替换原始选区内容（纯输入来源不支持替换）";

    partial void OnContentChanged(string value)
    {
        OnPropertyChanged(nameof(HasBodyText));
        OnPropertyChanged(nameof(ShowNormalBody));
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
    }

    public void NotifyActionState()
    {
        CopyCommand.NotifyCanExecuteChanged();
        RegenerateCommand.NotifyCanExecuteChanged();
        BeginEditCommand.NotifyCanExecuteChanged();
        ConfirmEditCommand.NotifyCanExecuteChanged();
        InsertCommand.NotifyCanExecuteChanged();
        ReplaceSelectedCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(CanReplaceSelected));
        OnPropertyChanged(nameof(ActionButtonsEnabled));
        OnPropertyChanged(nameof(ReplaceButtonToolTip));
    }

    private bool CanInteract() => _actions.CanInteract;

    private bool CanExecuteReplace() => _actions.CanReplace(this);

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

    [RelayCommand]
    private Task InsertAsync() => _actions.InsertToCursorAsync(this);

    [RelayCommand(CanExecute = nameof(CanExecuteReplace))]
    private Task ReplaceSelectedAsync() => _actions.ReplaceSelectedSourceAsync(this);
}
