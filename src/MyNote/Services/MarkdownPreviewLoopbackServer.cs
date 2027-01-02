using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using MyNote.Infrastructure;

namespace MyNote.Services;

public interface IMarkdownPreviewLoopbackServer : IDisposable
{
    bool IsRunning { get; }
    string BaseUrl { get; }
    Uri PageUri { get; }
    int Port { get; }
    void EnsureStarted();
}

public sealed class MarkdownPreviewLoopbackServer : IMarkdownPreviewLoopbackServer
{
    public const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private static readonly string[] PageSegments = ["page"];
    private static readonly string[] CssSegments = ["assets", "style.css"];
    private static readonly string[] PreviewJsSegments = ["assets", "preview.js"];
    private static readonly string[] HighlightJsSegments = ["assets", "highlight.min.js"];

    private readonly object _sync = new();
    private readonly string _notesDirectory;
    private readonly IAppLogger? _logger;
    private readonly Func<string, Stream?> _assetOpener;
    private HttpListener? _listener;
    private CancellationTokenSource? _cts;
    private string _token = string.Empty;
    private int _port;
    private bool _disposed;

    public MarkdownPreviewLoopbackServer(AppPaths paths, IAppLogger? logger = null, Func<string, Stream?>? assetOpener = null)
        : this(paths.NotesDirectory, logger, assetOpener)
    {
    }

    public MarkdownPreviewLoopbackServer(string notesDirectory, IAppLogger? logger = null, Func<string, Stream?>? assetOpener = null)
    {
        _notesDirectory = Path.GetFullPath(notesDirectory);
        _logger = logger;
        _assetOpener = assetOpener ?? DefaultAssetOpener;
    }

    public bool IsRunning
    {
        get { lock (_sync) return _listener?.IsListening == true && !_disposed; }
    }

    public int Port
    {
        get { EnsureStarted(); lock (_sync) return _port; }
    }

    public string BaseUrl
    {
        get
        {
            EnsureStarted();
            lock (_sync) return $"http://127.0.0.1:{_port}/{_token}/";
        }
    }

    public Uri PageUri => new(BaseUrl + "page", UriKind.Absolute);

    public void EnsureStarted()
    {
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_listener?.IsListening == true) return;

            for (int attempt = 0; attempt < 15; attempt++)
            {
                int candidatePort = FindFreeLoopbackPort();
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{candidatePort}/");
                try
                {
                    listener.Start();
                    _listener = listener;
                    _port = candidatePort;
                    _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    _cts = new CancellationTokenSource();
                    _logger?.Log(AppLogLevel.Info, $"Markdown 预览回环服务已启动（127.0.0.1 端口 {candidatePort}）");
                    _ = AcceptLoopAsync(listener, _cts.Token);
                    return;
                }
                catch (Exception ex) when (ex is HttpListenerException or SocketException or InvalidOperationException)
                {
                    try { listener.Close(); } catch { }
                }
            }

            throw new InvalidOperationException("无法在本机回环地址启动预览资源服务。");
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, CancellationToken token)
    {
        while (!token.IsCancellationRequested && listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or InvalidOperationException or ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(context), CancellationToken.None);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context)
    {
        int statusCode = 404;
        try
        {
            if (!string.Equals(context.Request.HttpMethod, "GET", StringComparison.Ordinal))
            {
                context.Response.Headers["Allow"] = "GET";
                statusCode = 405;
                WriteEmptyStatus(context, statusCode);
                return;
            }

            string? rawUrl = context.Request.RawUrl;
            string? query = context.Request.Url?.Query;
            string rawPath = rawUrl ?? string.Empty;
            int q = rawPath.IndexOf('?');
            if (q >= 0) rawPath = rawPath[..q];

            if (!TryDecodeRouteSegments(rawPath, out string[] segments)
                || segments.Length < 2
                || !string.Equals(segments[0], _token, StringComparison.Ordinal))
            {
                WriteEmptyStatus(context, 404);
                return;
            }

            if (MatchesSegments(segments, PageSegments))
            {
                statusCode = await ServeAssetAsync(context, "shell.html", "text/html; charset=utf-8", addCsp: true).ConfigureAwait(false);
            }
            else if (MatchesSegments(segments, CssSegments))
            {
                statusCode = await ServeAssetAsync(context, "style.css", "text/css; charset=utf-8", addCsp: false).ConfigureAwait(false);
            }
            else if (MatchesSegments(segments, PreviewJsSegments))
            {
                statusCode = await ServeAssetAsync(context, "preview.js", "text/javascript; charset=utf-8", addCsp: false).ConfigureAwait(false);
            }
            else if (MatchesSegments(segments, HighlightJsSegments))
            {
                statusCode = await ServeAssetAsync(context, "highlight.min.js", "text/javascript; charset=utf-8", addCsp: false).ConfigureAwait(false);
            }
            else if (segments.Length == 2 && string.Equals(segments[1], "image", StringComparison.Ordinal))
            {
                statusCode = await ServeImageAsync(context, query).ConfigureAwait(false);
            }
            else
            {
                WriteEmptyStatus(context, 404);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or HttpListenerException)
        {
            statusCode = 404;
            try { WriteEmptyStatus(context, 404); } catch { }
        }
        catch (Exception ex)
        {
            statusCode = 500;
            _logger?.Log(AppLogLevel.Warn, "预览回环请求处理异常（类型=" + ex.GetType().Name + "）");
            try { WriteEmptyStatus(context, 500); } catch { }
        }
        finally
        {
            try { context.Response.OutputStream.Close(); } catch { }
            try { context.Response.Close(); } catch { }
        }
    }

    private async Task<int> ServeAssetAsync(HttpListenerContext context, string assetName, string contentType, bool addCsp)
    {
        byte[] bytes;
        try
        {
            using Stream? stream = _assetOpener(assetName);
            if (stream == null)
            {
                WriteEmptyStatus(context, 404);
                return 404;
            }

            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms).ConfigureAwait(false);
            bytes = ms.ToArray();
        }
        catch (Exception)
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = contentType;
        context.Response.ContentLength64 = bytes.Length;
        ApplyCommonHeaders(context, addCsp);
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        return 200;
    }

    private async Task<int> ServeImageAsync(HttpListenerContext context, string? query)
    {
        string? encodedSrc = MarkdownPreviewHtmlRenderer.GetQueryValue(query ?? string.Empty, "src");
        if (encodedSrc == null)
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        string decoded;
        try { decoded = Uri.UnescapeDataString(encodedSrc); }
        catch (UriFormatException)
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        if (decoded.Length == 0 || decoded.IndexOfAny(['\0', ':', '\\']) >= 0
            || decoded.StartsWith('/') || decoded.Contains("//", StringComparison.Ordinal))
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        string candidate;
        try
        {
            candidate = Path.GetFullPath(Path.Combine(_notesDirectory, decoded.Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        string extension = Path.GetExtension(candidate);
        if (!MarkdownPreviewHtmlRenderer.IsPathInsideNotes(_notesDirectory, candidate, out _)
            || NotePathPolicy.HasLinkSegments(_notesDirectory, candidate)
            || !MarkdownPreviewHtmlRenderer.AllowedImageExtensions.Contains(extension)
            || !File.Exists(candidate))
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        byte[] bytes;
        try
        {
            await using var fs = new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            bytes = new byte[fs.Length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int read = await fs.ReadAsync(bytes.AsMemory(offset)).ConfigureAwait(false);
                if (read == 0) break;
                offset += read;
            }

            if (offset < bytes.Length) Array.Resize(ref bytes, offset);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteEmptyStatus(context, 404);
            return 404;
        }

        context.Response.StatusCode = 200;
        context.Response.ContentType = extension.ToLowerInvariant() switch
        {
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".bmp" => "image/bmp",
            _ => "application/octet-stream"
        };
        context.Response.ContentLength64 = bytes.Length;
        ApplyCommonHeaders(context, addCsp: false);
        await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
        return 200;
    }

    private static void ApplyCommonHeaders(HttpListenerContext context, bool addCsp)
    {
        context.Response.Headers["Cache-Control"] = "no-cache";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        if (addCsp)
        {
            context.Response.Headers["Content-Security-Policy"] = ContentSecurityPolicy;
        }
    }

    private static void WriteEmptyStatus(HttpListenerContext context, int statusCode)
    {
        byte[] body = Encoding.ASCII.GetBytes(statusCode.ToString());
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        context.Response.ContentLength64 = body.Length;
        context.Response.OutputStream.Write(body, 0, body.Length);
        context.Response.OutputStream.Close();
    }

    private static bool TryDecodeRouteSegments(string rawPath, out string[] segments)
    {
        segments = Array.Empty<string>();
        if (!rawPath.StartsWith('/') || rawPath.Contains('\\') || rawPath.IndexOf('\0') >= 0) return false;
        string[] rawSegments = rawPath[1..].Split('/');
        var decoded = new string[rawSegments.Length];
        for (int i = 0; i < rawSegments.Length; i++)
        {
            string raw = rawSegments[i];
            if (raw.Length == 0) return false;
            string value;
            try { value = Uri.UnescapeDataString(raw); }
            catch (UriFormatException) { return false; }

            if (value.IndexOfAny(['/', '\\', '\0', ':', '%']) >= 0 || value is "." or "..") return false;
            decoded[i] = value;
        }

        segments = decoded;
        return true;
    }

    private static bool MatchesSegments(string[] segments, string[] tail)
        => segments.Length == tail.Length + 1 && segments.Skip(1).SequenceEqual(tail, StringComparer.Ordinal);

    private static Stream? DefaultAssetOpener(string assetName)
    {
        string? manifestName = assetName switch
        {
            "shell.html" => "MyNote.MarkdownPreview.shell.html",
            "style.css" => "MyNote.MarkdownPreview.style.css",
            "preview.js" => "MyNote.MarkdownPreview.preview.js",
            "highlight.min.js" => "MyNote.MarkdownPreview.highlight.min.js",
            _ => null
        };
        return manifestName == null
            ? null
            : typeof(MarkdownPreviewLoopbackServer).Assembly.GetManifestResourceStream(manifestName);
    }

    private static int FindFreeLoopbackPort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try { return ((IPEndPoint)probe.LocalEndpoint).Port; }
        finally { probe.Stop(); }
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (_listener == null) return;
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            _listener = null;
            try { _cts?.Cancel(); } catch { }
            _cts?.Dispose();
            _cts = null;
            _logger?.Log(AppLogLevel.Info, $"Markdown 预览回环服务已停止（端口 {_port}）");
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            Stop();
            _disposed = true;
        }
    }
}
