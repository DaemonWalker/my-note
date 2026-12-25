using CommunityToolkit.Mvvm.Input;

namespace MyNote.ViewModels;

public partial class PromptSuggestionItemViewModel : ViewModelBase
{
    private readonly Action<string> _onApply;

    public PromptSuggestionItemViewModel(string label, string text, Action<string> onApply)
    {
        Label = label;
        Text = text;
        _onApply = onApply;
    }

    public string Label { get; }
    public string Text { get; }

    [RelayCommand]
    private void Apply() => _onApply(Text);
}
