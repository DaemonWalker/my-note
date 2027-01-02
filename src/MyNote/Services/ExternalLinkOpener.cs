namespace MyNote.Services;

public interface IExternalLinkOpener
{
    void OpenUrl(string url);
}

public sealed class SystemExternalLinkOpener : IExternalLinkOpener
{
    private readonly IPlatformShell _shell;

    public SystemExternalLinkOpener()
        : this(new PlatformShell())
    {
    }

    public SystemExternalLinkOpener(IPlatformShell shell)
    {
        _shell = shell ?? throw new ArgumentNullException(nameof(shell));
    }

    public void OpenUrl(string url)
    {
        _shell.OpenHttpUrl(url);
    }
}
