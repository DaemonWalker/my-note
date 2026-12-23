using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MyNote.Tests;

public sealed record RecordedHttpRequest(string Method, string Path, Dictionary<string, string> Headers)
{
    public string? GetHeader(string name) => Headers.TryGetValue(name, out string? value) ? value : null;
}

public sealed class FakeHttpResponse
{
    public int StatusCode { get; set; } = 200;
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public Func<Stream, CancellationToken, Task>? WriteBodyAsync { get; set; }
}

public sealed class FakeHttpServer : IAsyncDisposable, IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly ConcurrentBag<Task> _clientTasks = new();
    private bool _disposed;

    public FakeHttpServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    public Func<RecordedHttpRequest, FakeHttpResponse>? Handler { get; set; }
    public Func<RecordedHttpRequest, Task<FakeHttpResponse>>? AsyncHandler { get; set; }

    public List<RecordedHttpRequest> Requests => _requests.ToList();
    private readonly ConcurrentQueue<RecordedHttpRequest> _requests = new();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception) when (_cts.IsCancellationRequested || _disposed)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }

            Task t = Task.Run(() => HandleClientAsync(client));
            _clientTasks.Add(t);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 2048, leaveOpen: true);

                string? requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                string[] parts = requestLine.Split(' ');
                string method = parts.Length > 0 ? parts[0] : "GET";
                string path = parts.Length > 1 ? parts[1] : "/";
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                while (true)
                {
                    string? line = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (line == null || line.Length == 0)
                    {
                        break;
                    }

                    int colon = line.IndexOf(':');
                    if (colon > 0)
                    {
                        headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                    }
                }

                var request = new RecordedHttpRequest(method, path, headers);
                _requests.Enqueue(request);

                FakeHttpResponse response = AsyncHandler != null
                    ? await AsyncHandler(request).ConfigureAwait(false)
                    : Handler != null
                        ? Handler(request)
                        : new FakeHttpResponse { StatusCode = 404 };

                string statusText = response.StatusCode switch
                {
                    200 => "OK",
                    206 => "Partial Content",
                    301 => "Moved Permanently",
                    302 => "Found",
                    404 => "Not Found",
                    416 => "Requested Range Not Satisfiable",
                    500 => "Internal Server Error",
                    502 => "Bad Gateway",
                    503 => "Service Unavailable",
                    _ => "Status"
                };

                var sb = new StringBuilder();
                sb.Append("HTTP/1.1 ").Append(response.StatusCode).Append(' ').Append(statusText).Append("\r\n");
                foreach (var kv in response.Headers)
                {
                    sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
                }

                if (!response.Headers.ContainsKey("Content-Length"))
                {
                    sb.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n");
                }

                sb.Append("Connection: close\r\n\r\n");
                byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
                await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);

                if (response.WriteBodyAsync != null)
                {
                    await response.WriteBodyAsync(stream, _cts.Token).ConfigureAwait(false);
                }
                else
                {
                    await stream.WriteAsync(response.Body, _cts.Token).ConfigureAwait(false);
                }

                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                // 客户端取消或提前断开连接属于断点/取消测试的正常路径。
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _listener.Stop();
        try
        {
            _acceptTask.GetAwaiter().GetResult();
        }
        catch
        {
        }

        try
        {
            Task.WhenAll(_clientTasks).GetAwaiter().GetResult();
        }
        catch
        {
        }

        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Task.CompletedTask;
    }
}
