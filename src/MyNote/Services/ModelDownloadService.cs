using System.Diagnostics;
using System.Net;
using MyNote.Infrastructure;

namespace MyNote.Services;

public sealed record ModelDownloadProgress(
    string CurrentFileName,
    long CurrentFileDownloadedBytes,
    long CurrentFileTotalBytes,
    long CompletedBytes,
    long TotalBytes,
    double OverallPercent,
    double CurrentFilePercent,
    double BytesPerSecond,
    string SourceBaseUrl,
    string StatusMessage);

public sealed record ModelDownloadResult(
    bool Succeeded,
    IReadOnlyList<string> DownloadedFiles,
    string Message,
    TimeSpan Elapsed);

public sealed class ModelDownloadException : Exception
{
    public ModelDownloadException(string message, IReadOnlyList<string> sourceErrors, Exception? innerException = null)
        : base(message, innerException)
    {
        SourceErrors = sourceErrors;
    }

    public IReadOnlyList<string> SourceErrors { get; }
}

public interface IModelDownloadService
{
    Task<ModelIntegrityReport> CheckIntegrityAsync(
        string modelDirectory,
        CancellationToken cancellationToken = default);

    Task<ModelDownloadResult> DownloadMissingAsync(
        string modelDirectory,
        IProgress<ModelDownloadProgress>? progress = null,
        IReadOnlyList<string>? sourceBaseUrls = null,
        CancellationToken cancellationToken = default);
}

public sealed class ModelDownloadService : IModelDownloadService, IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly ModelManifest _manifest;
    private readonly ISettingsStore? _settingsStore;
    private readonly IAppLogger? _logger;
    private readonly IReadOnlyList<string>? _fixedSourceBaseUrls;
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private bool _disposed;

    public ModelDownloadService(
        ISettingsStore? settingsStore = null,
        IAppLogger? logger = null,
        ModelManifest? manifest = null,
        HttpClient? httpClient = null,
        IReadOnlyList<string>? fixedSourceBaseUrls = null)
    {
        _settingsStore = settingsStore;
        _logger = logger;
        _manifest = manifest ?? ModelManifest.BgeSmallZhV15;
        _fixedSourceBaseUrls = fixedSourceBaseUrls;
        if (httpClient != null)
        {
            _httpClient = httpClient;
            _ownsHttpClient = false;
        }
        else
        {
            _httpClient = new HttpClient { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
            _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("MyNote/1.0");
            _ownsHttpClient = true;
        }
    }

    public Task<ModelIntegrityReport> CheckIntegrityAsync(
        string modelDirectory,
        CancellationToken cancellationToken = default)
        => ModelIntegrityChecker.CheckAsync(modelDirectory, _manifest, cancellationToken);

    public async Task<ModelDownloadResult> DownloadMissingAsync(
        string modelDirectory,
        IProgress<ModelDownloadProgress>? progress = null,
        IReadOnlyList<string>? sourceBaseUrls = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelDirectory);
        ObjectDisposedException.ThrowIf(_disposed, this);

        await _operationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var stopwatch = Stopwatch.StartNew();
        try
        {
            Directory.CreateDirectory(modelDirectory);
            ModelIntegrityReport initial = await CheckIntegrityAsync(modelDirectory, cancellationToken).ConfigureAwait(false);
            long totalBytes = _manifest.TotalExpectedBytes;
            if (initial.IsComplete)
            {
                Report(progress, new ModelDownloadProgress(
                    string.Empty, 0, 0, totalBytes, totalBytes, 100, 100, 0, string.Empty,
                    "本地模型 5 个文件均已通过大小与 SHA-256 校验，无需下载。"));
                return new ModelDownloadResult(true, Array.Empty<string>(), "本地模型已齐全且校验通过。", stopwatch.Elapsed);
            }

            IReadOnlyList<string> sources = sourceBaseUrls ?? _fixedSourceBaseUrls
                ?? ModelManifest.BuildSourceBaseUrls(_settingsStore?.Current.CustomModelDownloadBaseUrl);
            if (sources.Count == 0)
            {
                throw new ModelDownloadException("没有可用的模型下载源。", Array.Empty<string>());
            }

            long completedBytes = _manifest.Files.Count > 0
                ? totalBytes - initial.InvalidFiles.Sum(f => f.Spec.ExpectedSize)
                : 0;
            var downloadedNames = new List<string>();

            foreach (ModelFileCheckResult item in initial.InvalidFiles)
            {
                ModelFileSpec spec = item.Spec;
                var errors = new List<string>();
                bool succeeded = false;
                Exception? lastError = null;

                for (int sourceIndex = 0; sourceIndex < sources.Count; sourceIndex++)
                {
                    string rawBase = sources[sourceIndex];
                    cancellationToken.ThrowIfCancellationRequested();
                    string sourceBase = rawBase.TrimEnd('/');
                    string url = ModelManifest.BuildFileUrl(sourceBase, spec.RemoteRelativePath);
                    string sourceLabel = GetSourceLabel(sourceBase);

                    try
                    {
                        Report(progress, new ModelDownloadProgress(
                            spec.LocalFileName, 0, spec.ExpectedSize, completedBytes, totalBytes,
                            ToPercent(completedBytes, totalBytes), 0, 0, sourceBase,
                            $"正在从 {sourceLabel} 下载 {spec.LocalFileName}…"));

                        long fileDownloaded = await DownloadFileFromSourceAsync(
                            spec, modelDirectory, url, sourceBase, sourceLabel,
                            completedBytes, totalBytes, progress, cancellationToken).ConfigureAwait(false);

                        completedBytes += spec.ExpectedSize;
                        downloadedNames.Add(spec.LocalFileName);
                        _logger?.Log(AppLogLevel.Info, $"模型文件 {spec.LocalFileName} 下载并校验通过（来源 {sourceBase}，{fileDownloaded} 字节）。");
                        succeeded = true;
                        break;
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        _logger?.Log(AppLogLevel.Info, $"模型下载被取消：{spec.LocalFileName}。");
                        throw;
                    }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or TaskCanceledException)
                    {
                        lastError = ex;
                        string detail = $"{sourceLabel}（{sourceBase}）：{ex.Message}";
                        errors.Add(detail);
                        _logger?.Log(AppLogLevel.Warn, $"下载源失败：{spec.LocalFileName} <- {url}：{ex.Message}", ex);

                        bool hasNext = sourceIndex < sources.Count - 1;
                        string nextMessage = hasNext
                            ? $"下载源 {sourceLabel} 失败，正在自动切换下一源重试…"
                            : "所有下载源均尝试失败。";
                        long currentPart = GetPartLength(modelDirectory, spec);
                        Report(progress, new ModelDownloadProgress(
                            spec.LocalFileName, currentPart, spec.ExpectedSize, completedBytes, totalBytes,
                            ToPercent(completedBytes, totalBytes),
                            ToPercent(currentPart, spec.ExpectedSize), 0, sourceBase,
                            $"源 {sourceLabel} 下载 {spec.LocalFileName} 失败（{ex.Message}）；{nextMessage}"));
                    }
                }

                if (!succeeded)
                {
                    string message =
                        $"模型文件“{spec.LocalFileName}”下载失败（已尝试 {sources.Count} 个下载源）。" +
                        $"原因摘要：{string.Join("；", errors)}。" +
                        "请检查网络后点击“重试”，也可手动把模型文件放入指定目录后点击“重新检查”。";
                    throw new ModelDownloadException(message, errors, lastError);
                }
            }

            ModelIntegrityReport finalReport = await CheckIntegrityAsync(modelDirectory, cancellationToken).ConfigureAwait(false);
            if (!finalReport.IsComplete)
            {
                string bad = string.Join("、", finalReport.InvalidFiles.Select(f => $"{f.LocalFileName}({f.StatusText})"));
                throw new ModelDownloadException($"下载完成后本地复检未通过：{bad}。", Array.Empty<string>());
            }

            stopwatch.Stop();
            Report(progress, new ModelDownloadProgress(
                string.Empty, 0, 0, totalBytes, totalBytes, 100, 100, 0, string.Empty,
                "全部模型文件下载并通过 SHA-256 校验，即将进入主界面。"));
            return new ModelDownloadResult(true, downloadedNames, "模型补齐完成且全部校验通过。", stopwatch.Elapsed);
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private async Task<long> DownloadFileFromSourceAsync(
        ModelFileSpec spec,
        string modelDirectory,
        string url,
        string sourceBase,
        string sourceLabel,
        long completedBeforeFile,
        long totalBytes,
        IProgress<ModelDownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        string targetPath = Path.Combine(modelDirectory, spec.LocalFileName);
        string tempPath = spec.SupportsResume
            ? Path.Combine(modelDirectory, spec.LocalFileName + ".part")
            : Path.Combine(modelDirectory, $".{spec.LocalFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            bool restartedAfterInvalidRange = false;
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                long offset = spec.SupportsResume ? GetExistingPartLength(tempPath, spec.ExpectedSize) : 0;

                using var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version11 };
                request.Headers.TryAddWithoutValidation("User-Agent", "MyNote/1.0");
                if (spec.SupportsResume && offset > 0)
                {
                    request.Headers.TryAddWithoutValidation("Range", $"bytes={offset}-");
                }

                using HttpResponseMessage response = await _httpClient.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);

                if (spec.SupportsResume && offset > 0 && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable
                    && !restartedAfterInvalidRange)
                {
                    restartedAfterInvalidRange = true;
                    TryDeleteFile(tempPath);
                    continue;
                }

                if (response.StatusCode != HttpStatusCode.OK && response.StatusCode != HttpStatusCode.PartialContent)
                {
                    throw new HttpRequestException($"服务器返回 HTTP {(int)response.StatusCode} ({response.StatusCode})");
                }

                bool append = false;
                if (spec.SupportsResume && offset > 0 && response.StatusCode == HttpStatusCode.PartialContent)
                {
                    var contentRange = response.Content.Headers.ContentRange;
                    if (contentRange == null || !contentRange.From.HasValue || contentRange.From.Value != offset)
                    {
                        TryDeleteFile(tempPath);
                        if (!restartedAfterInvalidRange)
                        {
                            restartedAfterInvalidRange = true;
                            continue;
                        }

                        throw new InvalidDataException($"服务器返回 206 但 Content-Range 起点与请求偏移 {offset} 不符。");
                    }

                    append = true;
                }
                else if (spec.SupportsResume && offset > 0 && response.StatusCode == HttpStatusCode.OK)
                {
                    offset = 0;
                }

                long initialBytes = append ? offset : 0;
                long downloaded = initialBytes;
                var speedWindow = new Queue<(long Timestamp, long Bytes)>();
                double lastSpeed = 0;
                long lastReportTimestamp = 0;

                await using (Stream contentStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (var fileStream = new FileStream(
                    tempPath,
                    append ? FileMode.Open : FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 65_536,
                    FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    if (append)
                    {
                        fileStream.Position = initialBytes;
                    }

                    byte[] buffer = new byte[65_536];
                    string statusText = append
                        ? $"正在从 {sourceLabel} 断点续传 {spec.LocalFileName}（从 {FormatSize(initialBytes)} 处继续）…"
                        : $"正在从 {sourceLabel} 下载 {spec.LocalFileName}…";

                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int read = await contentStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                        if (read <= 0)
                        {
                            break;
                        }

                        await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                        downloaded += read;

                        long now = Stopwatch.GetTimestamp();
                        if (downloaded - initialBytes > 0 || lastReportTimestamp == 0)
                        {
                            speedWindow.Enqueue((now, downloaded));
                            while (speedWindow.Count > 2)
                            {
                                var oldest = speedWindow.Peek();
                                double ageSeconds = (now - oldest.Timestamp) / (double)Stopwatch.Frequency;
                                if (ageSeconds <= 3.0)
                                {
                                    break;
                                }

                                speedWindow.Dequeue();
                            }

                            double seconds = (now - speedWindow.Peek().Timestamp) / (double)Stopwatch.Frequency;
                            if (speedWindow.Count >= 2 && seconds > 0.0005)
                            {
                                lastSpeed = (downloaded - speedWindow.Peek().Bytes) / seconds;
                            }
                        }

                        if (lastReportTimestamp == 0 || (now - lastReportTimestamp) / (double)Stopwatch.Frequency >= 0.08 || read == 0)
                        {
                            lastReportTimestamp = now;
                            long overallNow = completedBeforeFile + Math.Min(downloaded, spec.ExpectedSize);
                            Report(progress, new ModelDownloadProgress(
                                spec.LocalFileName, Math.Min(downloaded, spec.ExpectedSize), spec.ExpectedSize,
                                overallNow, totalBytes,
                                ToPercent(overallNow, totalBytes),
                                ToPercent(downloaded, spec.ExpectedSize),
                                lastSpeed, sourceBase,
                                statusText));
                        }
                    }

                    await fileStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                    fileStream.Flush(flushToDisk: true);
                }

                string finalStatus = spec.SupportsResume && offset == 0 && initialBytes == 0
                    ? "下载完成，正在校验文件长度与 SHA-256…"
                    : "续传数据写入完成，正在校验总长度与 SHA-256…";
                Report(progress, new ModelDownloadProgress(
                    spec.LocalFileName, spec.ExpectedSize, spec.ExpectedSize,
                    completedBeforeFile + spec.ExpectedSize, totalBytes,
                    ToPercent(completedBeforeFile + spec.ExpectedSize, totalBytes), 100, lastSpeed, sourceBase, finalStatus));

                FileInfo tempInfo = new(tempPath);
                if (tempInfo.Length != spec.ExpectedSize)
                {
                    if (tempInfo.Length > spec.ExpectedSize || !spec.SupportsResume)
                    {
                        TryDeleteFile(tempPath);
                    }

                    throw new InvalidDataException($"文件长度不符：期望 {spec.ExpectedSize} 字节，实际下载得到 {tempInfo.Length} 字节。");
                }

                string hash = await ModelIntegrityChecker.ComputeSha256HexAsync(tempPath, cancellationToken).ConfigureAwait(false);
                if (!hash.Equals(spec.Sha256, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(tempPath);
                    throw new InvalidDataException($"SHA-256 校验失败（实际 {hash}，期望 {spec.Sha256}）。");
                }

                File.Move(tempPath, targetPath, overwrite: true);
                return spec.ExpectedSize;
            }
        }
        finally
        {
            if (!spec.SupportsResume)
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    private static long GetExistingPartLength(string tempPath, long expectedSize)
    {
        if (!File.Exists(tempPath))
        {
            return 0;
        }

        long length = new FileInfo(tempPath).Length;
        if (length > expectedSize)
        {
            TryDeleteFile(tempPath);
            return 0;
        }

        return length;
    }

    private static long GetPartLength(string modelDirectory, ModelFileSpec spec)
    {
        string partPath = Path.Combine(modelDirectory, spec.LocalFileName + ".part");
        return File.Exists(partPath) ? new FileInfo(partPath).Length : 0;
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private static string GetSourceLabel(string sourceBase)
    {
        if (sourceBase.Contains("modelscope.cn", StringComparison.OrdinalIgnoreCase))
        {
            return "ModelScope（首选源）";
        }

        if (sourceBase.Contains("hf-mirror.com", StringComparison.OrdinalIgnoreCase))
        {
            return "hf-mirror（备用源）";
        }

        if (Uri.TryCreate(sourceBase, UriKind.Absolute, out Uri? uri))
        {
            return $"自定义/指定源（{uri.Host}）";
        }

        return "指定下载源";
    }

    private static double ToPercent(long part, long total)
        => total <= 0 ? 0 : Math.Clamp(part * 100.0 / total, 0, 100);

    private static void Report(IProgress<ModelDownloadProgress>? progress, ModelDownloadProgress value)
        => progress?.Report(value);

    internal static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
        {
            return $"{bytes / (1024.0 * 1024):F1} MB";
        }

        if (bytes >= 1024)
        {
            return $"{bytes / 1024.0:F1} KB";
        }

        return $"{bytes} B";
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        _operationGate.Dispose();
    }
}
