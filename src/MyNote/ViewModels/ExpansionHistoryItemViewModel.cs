using CommunityToolkit.Mvvm.Input;
using MyNote.Models;

namespace MyNote.ViewModels;

public partial class ExpansionHistoryItemViewModel : ViewModelBase
{
    private readonly ExpansionChatViewModel _owner;

    public ExpansionHistoryItemViewModel(ChatSessionSummary model, ExpansionChatViewModel owner)
    {
        Model = model;
        _owner = owner;

        string flat = (model.Preview ?? string.Empty)
            .Replace("\r\n", " ")
            .Replace('\n', ' ')
            .Trim();
        PreviewTitle = string.IsNullOrWhiteSpace(flat)
            ? "（选区扩写会话）"
            : flat.Length <= 48 ? flat : flat[..48] + "…";

        string meta = $"{model.MessageCount} 条消息";
        if (!string.IsNullOrWhiteSpace(model.SourceNoteRelativePath))
        {
            string normalized = model.SourceNoteRelativePath.Replace('\\', '/');
            int slash = normalized.LastIndexOf('/');
            meta += " · 来源 " + (slash >= 0 ? normalized[(slash + 1)..] : normalized);
        }
        MetaText = meta;
    }

    public ChatSessionSummary Model { get; }
    public string SessionId => Model.SessionId;
    public string PreviewTitle { get; }
    public string MetaText { get; }
    public string TimeText => Model.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    [RelayCommand]
    private Task OpenAsync() => _owner.OpenHistoryItemAsync(this);

    [RelayCommand]
    private Task DeleteAsync() => _owner.DeleteHistoryItemAsync(this);
}
