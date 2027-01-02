using System.Text;
using System.Text.RegularExpressions;

namespace MyNote.Infrastructure;

public enum AppLogLevel
{
    Debug,
    Info,
    Warn,
    Error,
    Fatal
}

public interface IAppLogger
{
    string? LogDirectory { get; }
    void Log(AppLogLevel level, string message, Exception? exception = null);
}

public static class LogSanitizer
{
    private static readonly Regex AuthorizationRegex = new(
        @"(Authorization\s*[""']?\s*[:=]\s*[""']?(?:Bearer\s+|Basic\s+)?)[^\s;,""'\r\n}\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex ApiKeyRegex = new(
        @"((""(?:api[_-]?key|apikey|ApiKey)""|[a-zA-Z]*api[_-]?key)\s*[:=]\s*""?)[^"",\s\r\n}\]]+",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string result = AuthorizationRegex.Replace(text, "$1***REDACTED***");
        result = ApiKeyRegex.Replace(result, "$1***REDACTED***");
        return result;
    }
}

public sealed class FileLogger : IAppLogger, IDisposable
{
    private readonly object _gate = new();
    private readonly string _logDirectory;
    private StreamWriter? _writer;
    private string? _currentDate;
    private bool _disposed;

    public FileLogger(string logDirectory)
    {
        _logDirectory = logDirectory;
        Directory.CreateDirectory(logDirectory);
        WriteEntry(AppLogLevel.Info, "文件日志初始化成功。", null);
    }

    public string? LogDirectory => _logDirectory;

    internal bool IsHealthy
    {
        get
        {
            lock (_gate)
            {
                return !_disposed && _writer != null;
            }
        }
    }

    public void Log(AppLogLevel level, string message, Exception? exception = null)
    {
        WriteEntry(level, message, exception);
    }

    private void WriteEntry(AppLogLevel level, string message, Exception? exception)
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                string today = DateTime.Now.ToString("yyyyMMdd");
                if (_writer == null || !string.Equals(_currentDate, today, StringComparison.Ordinal))
                {
                    _writer?.Dispose();
                    _writer = null;
                    string filePath = Path.Combine(_logDirectory, $"mynote-{today}.log");
                    var options = new FileStreamOptions
                    {
                        Mode = FileMode.Append,
                        Access = FileAccess.Write,
                        Share = FileShare.ReadWrite | FileShare.Delete
                    };
                    if (!OperatingSystem.IsWindows())
                    {
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    var stream = new FileStream(filePath, options);
                    PosixFilePermissions.SetFileOwnerOnly(filePath);
                    _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                    _currentDate = today;
                }

                string safeMessage = LogSanitizer.Redact(message).Replace("\r", "\\r").Replace("\n", "\\n");
                string line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {safeMessage}";
                if (exception != null)
                {
                    string exText = $"{exception.GetType().FullName}: {LogSanitizer.Redact(exception.Message)}";
                    Exception? inner = exception.InnerException;
                    int depth = 0;
                    while (inner != null && depth < 4)
                    {
                        exText += $" | Inner({depth}): {inner.GetType().FullName}: {LogSanitizer.Redact(inner.Message)}";
                        inner = inner.InnerException;
                        depth++;
                    }

                    line += " | " + exText;
                    if (exception.StackTrace != null)
                    {
                        line += " | Stack: " + exception.StackTrace.Replace("\r", " ").Replace("\n", " ");
                    }
                }

                _writer.WriteLine(line);
            }
            catch
            {
                try
                {
                    _writer?.Dispose();
                }
                catch
                {
                }

                _writer = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            try
            {
                _writer?.Dispose();
            }
            catch
            {
            }

            _writer = null;
        }
    }
}
