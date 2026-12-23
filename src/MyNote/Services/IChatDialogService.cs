namespace MyNote.Services;

public interface IChatDialogService
{
    Task<bool> ConfirmAsync(string title, string message);
}

public sealed class NullChatDialogService : IChatDialogService
{
    public static readonly NullChatDialogService Instance = new();
    public bool DefaultAnswer { get; set; } = true;
    public int ConfirmCallCount { get; private set; }
    public string? LastTitle { get; private set; }
    public string? LastMessage { get; private set; }

    public Task<bool> ConfirmAsync(string title, string message)
    {
        ConfirmCallCount++;
        LastTitle = title;
        LastMessage = message;
        return Task.FromResult(DefaultAnswer);
    }
}
