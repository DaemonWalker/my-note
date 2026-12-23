using MyNote.Models;

namespace MyNote.Services;

public interface ISettingsStore
{
    AppSettings Current { get; }
    bool IsCorrupted { get; }
    string? LastLoadError { get; }
    string? LastBackupFile { get; }
    Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default);
    Task<AppSettings> UpdateAsync(Func<AppSettings, AppSettings> update, CancellationToken cancellationToken = default);
}

public sealed class SettingsStoreException : Exception
{
    public SettingsStoreException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}
