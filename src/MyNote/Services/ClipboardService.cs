using Avalonia.Input;
using Avalonia.Input.Platform;

namespace MyNote.Services;

public interface IClipboardService
{
    Task SetTextAsync(string text);
    Task<string?> GetTextAsync();
}

public sealed class AvaloniaClipboardService : IClipboardService
{
    private readonly Func<IClipboard?> _clipboardProvider;

    public AvaloniaClipboardService(IClipboard clipboard)
        : this(() => clipboard)
    {
    }

    public AvaloniaClipboardService(Func<IClipboard?> clipboardProvider)
    {
        _clipboardProvider = clipboardProvider;
    }

    public async Task SetTextAsync(string text)
    {
        IClipboard clipboard = RequireClipboard();
        var dataTransfer = new DataTransfer();
        dataTransfer.Add(DataTransferItem.CreateText(text));
        await clipboard.SetDataAsync(dataTransfer);
    }

    public async Task<string?> GetTextAsync()
    {
        IClipboard clipboard = RequireClipboard();
        IAsyncDataTransfer? data = await clipboard.TryGetDataAsync();
        return data == null ? null : await data.TryGetTextAsync();
    }

    private IClipboard RequireClipboard()
    {
        return _clipboardProvider()
            ?? throw new InvalidOperationException("当前窗口尚未就绪，无法访问剪贴板。");
    }
}
