using System.Diagnostics;

namespace MyNote.Services;

public interface IExternalLinkOpener
{
    void OpenUrl(string url);
}

public sealed class SystemExternalLinkOpener : IExternalLinkOpener
{
    public void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url)
        {
            UseShellExecute = true
        });
    }
}
