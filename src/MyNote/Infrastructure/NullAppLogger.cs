namespace MyNote.Infrastructure;

public sealed class NullAppLogger : IAppLogger
{
    public static readonly NullAppLogger Instance = new();

    private NullAppLogger()
    {
    }

    public string? LogDirectory => null;

    public void Log(AppLogLevel level, string message, Exception? exception = null)
    {
    }
}
