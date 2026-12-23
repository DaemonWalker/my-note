using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace MyNote.Tests;

public sealed record RawHttpRequest(
    string Method,
    string RawTarget,
    IReadOnlyDictionary<string, List<string>> Headers,
    byte[] BodyBytes)
{
    public string BodyText => Encoding.UTF8.GetString(BodyBytes);

    public string? GetHeader(string name)
        => Headers.TryGetValue(name, out List<string>? values) && values.Count > 0 ? string.Join(",", values) : null;

    public IReadOnlyList<string> GetHeaderValues(string name)
        => Headers.TryGetValue(name, out List<string>? values) ? values : Array.Empty<string>();
}

public sealed class RawHttpResponse
{
    public int StatusCode { get; set; } = 200;
    public string ReasonPhrase { get; set; } = "OK";
    public List<KeyValuePair<string, string>> Headers { get; set; } = new()
    {
        new("Content-Type", "application/json")
    };
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public bool UseChunkedTransferEncoding { get; set; }
    public bool CloseAfterResponse { get; set; } = true;
    public Func<Stream, CancellationToken, Task>? WriteBodyAsync { get; set; }

    public static RawHttpResponse Json(string json, int statusCode = 200)
        => new()
        {
            StatusCode = statusCode,
            Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "application/json") },
            Body = Encoding.UTF8.GetBytes(json)
        };

    public static RawHttpResponse Sse(string body)
        => new()
        {
            StatusCode = 200,
            Headers = new List<KeyValuePair<string, string>> { new("Content-Type", "text/event-stream") },
            Body = Encoding.UTF8.GetBytes(body)
        };
}

public sealed class LoopbackChatServer : IAsyncDisposable, IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptTask;
    private readonly ConcurrentDictionary<TcpClient, byte> _clients = new();
    private readonly ConcurrentBag<Task> _clientTasks = new();
    private readonly ConcurrentQueue<RawHttpRequest> _requests = new();
    private bool _disposed;

    public LoopbackChatServer(string? bindAddress = null)
    {
        IPAddress address = string.IsNullOrEmpty(bindAddress) ? IPAddress.Loopback : IPAddress.Parse(bindAddress);
        _listener = new TcpListener(address, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://{(address.Equals(IPAddress.Any) ? "127.0.0.1" : address)}:{port}";
        Port = port;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }
    public int Port { get; }
    public CancellationToken ServerToken => _cts.Token;

    public Func<RawHttpRequest, Task<RawHttpResponse>>? AsyncHandler { get; set; }
    public Func<RawHttpRequest, RawHttpResponse>? Handler { get; set; }

    public IReadOnlyList<RawHttpRequest> Requests => _requests.ToList();

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                break;
            }

            client.NoDelay = true;
            _clients.TryAdd(client, 0);
            Task task = Task.Run(() => HandleClientAsync(client));
            _clientTasks.Add(task);
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                NetworkStream stream = client.GetStream();
                byte[] buffer = new byte[8192];
                var pending = new MemoryStream();
                int headerEndIndex = -1;

                while (headerEndIndex < 0)
                {
                    int read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }

                    pending.Write(buffer, 0, read);
                    byte[] soFar = pending.ToArray();
                    headerEndIndex = IndexOfHeaderTerminator(soFar);
                }

                byte[] allBytes = pending.ToArray();
                string headerText = Encoding.ASCII.GetString(allBytes, 0, headerEndIndex);
                string[] lines = headerText.Split("\r\n");
                string[] requestParts = lines[0].Split(' ');
                string method = requestParts.Length > 0 ? requestParts[0] : "POST";
                string rawTarget = requestParts.Length > 1 ? requestParts[1] : "/";

                var headers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                for (int i = 1; i < lines.Length; i++)
                {
                    int colon = lines[i].IndexOf(':');
                    if (colon <= 0)
                    {
                        continue;
                    }

                    string name = lines[i][..colon].Trim();
                    string value = lines[i][(colon + 1)..].Trim();
                    if (!headers.TryGetValue(name, out List<string>? list))
                    {
                        list = new List<string>();
                        headers[name] = list;
                    }

                    list.Add(value);
                }

                int contentLength = 0;
                if (headers.TryGetValue("Content-Length", out List<string>? cl) && cl.Count > 0)
                {
                    int.TryParse(cl[0], out contentLength);
                }

                int bodyOffset = headerEndIndex + 4;
                using var bodyMs = new MemoryStream();
                if (allBytes.Length > bodyOffset)
                {
                    bodyMs.Write(allBytes, bodyOffset, Math.Min(contentLength, allBytes.Length - bodyOffset));
                }

                while (bodyMs.Length < contentLength)
                {
                    int read = await stream.ReadAsync(buffer, _cts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        break;
                    }

                    bodyMs.Write(buffer, 0, read);
                }

                var request = new RawHttpRequest(method, rawTarget, headers, bodyMs.ToArray());
                _requests.Enqueue(request);

                RawHttpResponse response = AsyncHandler != null
                    ? await AsyncHandler(request).ConfigureAwait(false)
                    : Handler != null
                        ? Handler(request)
                        : RawHttpResponse.Json("{\"error\":\"no handler\"}", 500);

                await WriteResponseAsync(stream, response).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // 客户端取消、超时断开或服务器主动停止时写流失败属于预期路径。
        }
        finally
        {
            _clients.TryRemove(client, out _);
        }
    }

    private async Task WriteResponseAsync(NetworkStream stream, RawHttpResponse response)
    {
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(response.StatusCode).Append(' ').Append(response.ReasonPhrase).Append("\r\n");
        foreach (KeyValuePair<string, string> header in response.Headers)
        {
            sb.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        bool chunked = response.UseChunkedTransferEncoding || response.WriteBodyAsync != null;
        if (chunked)
        {
            sb.Append("Transfer-Encoding: chunked\r\n");
        }
        else
        {
            sb.Append("Content-Length: ").Append(response.Body.Length).Append("\r\n");
        }

        sb.Append("Connection: close\r\n\r\n");
        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);

        Stream bodyOut = chunked ? new ChunkFramingStream(stream, _cts.Token) : stream;
        if (response.WriteBodyAsync != null)
        {
            await response.WriteBodyAsync(bodyOut, _cts.Token).ConfigureAwait(false);
        }
        else
        {
            await bodyOut.WriteAsync(response.Body, _cts.Token).ConfigureAwait(false);
        }

        if (chunked)
        {
            byte[] endChunk = Encoding.ASCII.GetBytes("0\r\n\r\n");
            await stream.WriteAsync(endChunk, _cts.Token).ConfigureAwait(false);
        }

        await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
    }

    private sealed class ChunkFramingStream : Stream
    {
        private readonly Stream _inner;
        private readonly CancellationToken _serverToken;

        public ChunkFramingStream(Stream inner, CancellationToken serverToken)
        {
            _inner = inner;
            _serverToken = serverToken;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            byte[] chunkHeader = Encoding.ASCII.GetBytes(count.ToString("X") + "\r\n");
            _inner.Write(chunkHeader);
            _inner.Write(buffer, offset, count);
            _inner.Write("\r\n"u8.ToArray());
            _inner.Flush();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _serverToken);
            byte[] chunkHeader = Encoding.ASCII.GetBytes(buffer.Length.ToString("X") + "\r\n");
            await _inner.WriteAsync(chunkHeader, linked.Token).ConfigureAwait(false);
            await _inner.WriteAsync(buffer, linked.Token).ConfigureAwait(false);
            await _inner.WriteAsync("\r\n"u8.ToArray(), linked.Token).ConfigureAwait(false);
            await _inner.FlushAsync(linked.Token).ConfigureAwait(false);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => await WriteAsync(buffer.AsMemory(offset, count), cancellationToken).ConfigureAwait(false);
    }

    private static int IndexOfHeaderTerminator(byte[] bytes)
    {
        for (int i = 0; i + 3 < bytes.Length; i++)
        {
            if (bytes[i] == '\r' && bytes[i + 1] == '\n' && bytes[i + 2] == '\r' && bytes[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }

    public static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        foreach (TcpClient client in _clients.Keys)
        {
            try { client.Close(); } catch { }
        }

        try { _acceptTask.GetAwaiter().GetResult(); } catch { }
        try { Task.WhenAll(_clientTasks).Wait(TimeSpan.FromSeconds(5)); } catch { }
        _cts.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        Dispose();
        await Task.CompletedTask;
    }
}
