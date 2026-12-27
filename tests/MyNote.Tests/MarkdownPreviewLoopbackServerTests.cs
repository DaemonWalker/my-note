using System.Net;
using MyNote.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Services;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class MarkdownPreviewLoopbackServerTests
{
    private static (AppPaths Paths, string Root) CreatePaths()
    {
        string root = TestVisualTreeExtensions.CreateTempCaseDir("mynote-preview-http");
        var paths = new AppPaths(root);
        paths.EnsureDirectories();
        return (paths, root);
    }

    [Fact]
    public async Task LoopbackServer_ServesFixedAssetsAndWhitelistedImages_WithStrictCspAndNoCors()
    {
        var (paths, _) = CreatePaths();
        string pngPath = Path.Combine(paths.NotesDirectory, "2026-12", "pic.png");
        Directory.CreateDirectory(Path.GetDirectoryName(pngPath)!);
        byte[] pngBytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        await File.WriteAllBytesAsync(pngPath, pngBytes);

        using var server = new MarkdownPreviewLoopbackServer(paths, NullAppLogger.Instance);
        server.EnsureStarted();
        Assert.True(server.IsRunning);
        var pageUri = server.PageUri;
        Assert.Equal("127.0.0.1", pageUri.Host);
        Assert.Equal("http", pageUri.Scheme);
        string token = new Uri(server.BaseUrl).Segments[^1].TrimEnd('/');
        Assert.Equal(32, token.Length);
        Assert.Matches("^[0-9a-f]{32}$", token);

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        var pageResp = await http.GetAsync(server.PageUri);
        Assert.Equal(HttpStatusCode.OK, pageResp.StatusCode);
        string csp = pageResp.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'none'", csp);
        Assert.Contains("script-src 'self'", csp);
        Assert.DoesNotContain("script-src 'self' 'unsafe-inline'", csp);
        Assert.Contains("connect-src 'none'", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
        Assert.False(pageResp.Headers.Contains("Access-Control-Allow-Origin"));
        string pageHtml = await pageResp.Content.ReadAsStringAsync();
        Assert.Contains("id=\"content\" class=\"markdown-body\"", pageHtml);

        foreach ((string relative, string mime, string marker) in new[]
        {
            ("assets/style.css", "text/css", ".markdown-body"),
            ("assets/preview.js", "text/javascript", "getAttribute('href')"),
            ("assets/highlight.min.js", "text/javascript", "Highlight.js v11.13.0")
        })
        {
            using var resp = await http.GetAsync(server.BaseUrl + relative);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Contains(mime, resp.Content.Headers.ContentType!.ToString());
            string text = await resp.Content.ReadAsStringAsync();
            Assert.Contains(marker, text);
        }

        using var imgResp = await http.GetAsync(server.BaseUrl + "image?src=" + Uri.EscapeDataString("2026-12/pic.png"));
        Assert.Equal(HttpStatusCode.OK, imgResp.StatusCode);
        Assert.Equal("image/png", imgResp.Content.Headers.ContentType!.MediaType);
        Assert.Contains("no-cache", imgResp.Headers.GetValues("Cache-Control").Single());
        Assert.Equal(pngBytes, await imgResp.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task LoopbackServer_RejectsBadTokenMethodsTraversalAndNonWhitelistedFiles_WithoutLeakingContent()
    {
        var (paths, _) = CreatePaths();
        Directory.CreateDirectory(Path.Combine(paths.Root, "trash"));
        string secretDir = Path.Combine(paths.Root, "notes-evil");
        Directory.CreateDirectory(secretDir);
        string secretText = "SUPER-SECRET-API-KEY-9f8e7d6c";
        await File.WriteAllTextAsync(paths.SettingsFile, "{\"ApiKey\":\"" + secretText + "\"}");
        await File.WriteAllBytesAsync(Path.Combine(secretDir, "secret.png"), System.Text.Encoding.UTF8.GetBytes(secretText));
        await File.WriteAllBytesAsync(Path.Combine(paths.NotesDirectory, "note.md"), System.Text.Encoding.UTF8.GetBytes(secretText));
        await File.WriteAllBytesAsync(Path.Combine(paths.NotesDirectory, "evil.svg"), System.Text.Encoding.UTF8.GetBytes(secretText));
        await File.WriteAllBytesAsync(Path.Combine(paths.DataDirectory, "index.db"), System.Text.Encoding.UTF8.GetBytes(secretText));

        using var server = new MarkdownPreviewLoopbackServer(paths, NullAppLogger.Instance);
        server.EnsureStarted();
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        foreach (string url in new[]
        {
            "http://127.0.0.1:" + server.Port + "/page",
            "http://127.0.0.1:" + server.Port + "/wrongtoken/page",
            server.BaseUrl + "assets/%2e%2e%2fimage?src=x",
            server.BaseUrl + "%2e%2e%2fconfig%2fsettings.json",
            server.BaseUrl + "assets/%5c..%5cpreview.js",
            server.BaseUrl + "%252e%252e%2fpage",
            server.BaseUrl + "unknown",
            server.BaseUrl + "image"
        })
        {
            using var resp = await http.GetAsync(url);
            Assert.NotEqual(HttpStatusCode.OK, resp.StatusCode);
            string body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretText, body);
        }

        foreach (string method in new[] { "POST", "PUT", "DELETE" })
        {
            using var req = new HttpRequestMessage(new HttpMethod(method), server.PageUri);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, resp.StatusCode);
        }

        foreach (string badSrc in new[]
        {
            "../../config/settings.json",
            "..%2f..%2fconfig%2fsettings.json",
            "..\\..\\config\\settings.json",
            "note.md",
            "evil.svg",
            "../notes-evil/secret.png",
            "../data/index.db",
            "C:\\Windows\\win.png",
            "/etc/passwd.png"
        })
        {
            string querySrc = badSrc.Contains('%') ? badSrc : Uri.EscapeDataString(badSrc);
            using var resp = await http.GetAsync(server.BaseUrl + "image?src=" + querySrc);
            Assert.True(resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"src={badSrc} returned {resp.StatusCode}");
            string body = await resp.Content.ReadAsStringAsync();
            Assert.DoesNotContain(secretText, body);
        }
    }

    [Fact]
    public async Task LoopbackServer_DisposeStopsListener_AndDiDisposeClosesRegisteredListener()
    {
        var (paths, _) = CreatePaths();
        var server = new MarkdownPreviewLoopbackServer(paths, NullAppLogger.Instance);
        server.EnsureStarted();
        string pageUrl = server.PageUri.AbsoluteUri;
        int port = server.Port;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync(pageUrl)).StatusCode);

        server.Dispose();
        Assert.False(server.IsRunning);
        await Assert.ThrowsAsync<HttpRequestException>(async () => await http.GetAsync(pageUrl));

        ServiceProviderContainerProbe(paths);
    }

    private static void ServiceProviderContainerProbe(AppPaths paths)
    {
        using var provider = MyNote.Program.BuildServiceProvider(paths, NullAppLogger.Instance);
        var loopback = provider.GetRequiredService<IMarkdownPreviewLoopbackServer>();
        loopback.EnsureStarted();
        Assert.True(loopback.IsRunning);
        int port = loopback.Port;
        provider.Dispose();
        Assert.False(loopback.IsRunning);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var probe = new System.Net.Sockets.TcpClient();
            probe.Connect(IPAddress.Loopback, port);
        });
    }
}
