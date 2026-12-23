using MyNote.ViewModels;

namespace MyNote.Services;

public interface ISettingsWindowService
{
    void ShowOrFocus(SettingsViewModel viewModel);
}
