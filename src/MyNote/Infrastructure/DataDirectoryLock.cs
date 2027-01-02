namespace MyNote.Infrastructure;

public sealed class DataDirectoryLock : IDisposable
{
    private FileStream? _stream;

    private DataDirectoryLock(FileStream stream)
    {
        _stream = stream;
    }

    public static bool TryAcquire(string dataDirectory, out DataDirectoryLock? acquired)
    {
        acquired = null;
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return false;
        }

        try
        {
            Directory.CreateDirectory(dataDirectory);
            string lockPath = Path.Combine(dataDirectory, "mynote.lock");
            var stream = PosixFilePermissions.CreateOwnerOnlyFileStream(
                lockPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None);
            acquired = new DataDirectoryLock(stream);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _stream?.Dispose();
        _stream = null;
    }
}
