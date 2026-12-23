using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class ModelDownloadViewModel : ViewModelBase, IDisposable
{
    private readonly IModelDownloadService _downloadService;
    private readonly IAppLogger? _logger;
    private readonly bool _autoStartDownload;
    private readonly Action? _exitApplication;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private CancellationTokenSource? _downloadCts;
    private Task? _activeDownloadTask;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private bool _disposed;

    public ModelDownloadViewModel(
        IModelDownloadService downloadService,
        string modelDirectory,
        IAppLogger? logger = null,
        bool autoStartDownload = true,
        Action? exitApplication = null)
    {
        _downloadService = downloadService;
        ModelDirectory = modelDirectory;
        _logger = logger;
        _autoStartDownload = autoStartDownload;
        _exitApplication = exitApplication;
    }

    public event Action? ModelReady;

    public string ModelDirectory { get; }

    public string ManualInstructionText =>
        "也可手动下载并放置这 5 个文件到上述目录：model.onnx（远端位于 onnx/model.onnx，落盘为模型目录根下 model.onnx）、" +
        "vocab.txt、tokenizer_config.json、special_tokens_map.json、config.json。放齐后点击“重新检查”，仅做本地校验、不联网。";

    [ObservableProperty]
    private string _statusText = "正在后台检查本地模型文件完整性…";

    [ObservableProperty]
    private string _missingSummaryText = string.Empty;

    [ObservableProperty]
    private double _progressValue;

    [ObservableProperty]
    private string _progressPercentText = "0.0%";

    [ObservableProperty]
    private string _speedText = "速度：—";

    [ObservableProperty]
    private string _currentFileText = "当前文件：—";

    [ObservableProperty]
    private string _overallBytesText = string.Empty;

    [ObservableProperty]
    private string _errorText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryDownload))]
    [NotifyPropertyChangedFor(nameof(CanRecheck))]
    private bool _isChecking;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryDownload))]
    [NotifyPropertyChangedFor(nameof(CanRecheck))]
    private bool _isDownloading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRetryDownload))]
    [NotifyPropertyChangedFor(nameof(CanRecheck))]
    private bool _isModelReady;

    public bool CanRetryDownload => !IsChecking && !IsDownloading && !IsModelReady;
    public bool CanRecheck => !IsChecking && !IsModelReady;
    public bool HasError => !string.IsNullOrEmpty(ErrorText);

    partial void OnErrorTextChanged(string value) => OnPropertyChanged(nameof(HasError));

    public async Task InitializeAsync()
    {
        ThrowIfDisposed();
        ModelIntegrityReport report = await CheckLocalCoreAsync().ConfigureAwait(false);
        if (report.IsComplete)
        {
            MarkReady();
            return;
        }

        _logger?.Log(AppLogLevel.Info, $"本地模型缺失或校验未通过，进入阻塞模型下载引导页（目录={ModelDirectory}）。");

        if (_autoStartDownload && !_lifetimeCts.IsCancellationRequested)
        {
            await RetryDownloadAsync().ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public async Task RetryDownloadAsync()
    {
        if (IsModelReady || IsDownloading || IsChecking || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        await RunExclusiveAsync(async () =>
        {
            if (IsModelReady || _lifetimeCts.IsCancellationRequested)
            {
                return;
            }

            await RunDownloadCoreAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task RecheckAsync()
    {
        if (IsModelReady || IsChecking || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }

        _downloadCts?.Cancel();
        if (_activeDownloadTask != null)
        {
            try
            {
                await _activeDownloadTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        await RunExclusiveAsync(async () =>
        {
            ModelIntegrityReport report = await CheckLocalCoreAsync().ConfigureAwait(false);
            if (report.IsComplete)
            {
                MarkReady();
            }
        }).ConfigureAwait(false);
    }

    [RelayCommand]
    public async Task ExitAsync()
    {
        _lifetimeCts.Cancel();
        _downloadCts?.Cancel();
        if (_activeDownloadTask != null)
        {
            try
            {
                await _activeDownloadTask.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        RunOnUi(() => _exitApplication?.Invoke());
    }

    public void CancelActiveDownload()
    {
        try
        {
            _lifetimeCts.Cancel();
            _downloadCts?.Cancel();
        }
        catch
        {
        }
    }

    private async Task RunExclusiveAsync(Func<Task> body)
    {
        await _commandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await body().ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    private async Task<ModelIntegrityReport> CheckLocalCoreAsync()
    {
        _logger?.Log(AppLogLevel.Info, $"模型启动后台完整性检查开始（仅本地校验，不联网）：目录={ModelDirectory}");
        SetOnUi(() =>
        {
            IsChecking = true;
            StatusText = "正在后台检查本地模型文件大小与 SHA-256（不联网检查更新）…";
            MissingSummaryText = string.Empty;
            ErrorText = string.Empty;
        });

        try
        {
            ModelIntegrityReport report = await _downloadService.CheckIntegrityAsync(ModelDirectory, _lifetimeCts.Token)
                .ConfigureAwait(false);

            SetOnUi(() =>
            {
                if (report.IsComplete)
                {
                    StatusText = "本地模型 5 个文件全部校验通过。";
                    MissingSummaryText = "所有模型文件均已就绪。";
                    ProgressValue = 100;
                    ProgressPercentText = "100.0%";
                }
                else
                {
                    StatusText = "本地模型缺失或校验未通过，需补齐后进入主界面。";
                    MissingSummaryText = "待补齐文件：" + string.Join("；", report.InvalidFiles.Select(f => $"{f.LocalFileName}（{f.StatusText}）"));
                }
            });
            return report;
        }
        catch (OperationCanceledException) when (_lifetimeCts.IsCancellationRequested)
        {
            return new ModelIntegrityReport(Array.Empty<ModelFileCheckResult>());
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "本地模型完整性检查异常", ex);
            SetOnUi(() =>
            {
                ErrorText = $"本地模型检查失败：{ex.Message}";
                StatusText = "本地模型检查出现异常，请检查目录权限后点击“重新检查”。";
            });
            return new ModelIntegrityReport(Array.Empty<ModelFileCheckResult>());
        }
        finally
        {
            SetOnUi(() => IsChecking = false);
        }
    }

    private async Task RunDownloadCoreAsync()
    {
        SetOnUi(() =>
        {
            IsDownloading = true;
            ErrorText = string.Empty;
            MissingSummaryText = string.Empty;
            StatusText = "开始补齐缺失或校验未通过的模型文件（仅补未通过项）…";
            ProgressValue = 0;
            ProgressPercentText = "0.0%";
            SpeedText = "速度：计算中…";
        });

        _downloadCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        CancellationToken token = _downloadCts.Token;
        var progress = new UiProgress<ModelDownloadProgress>(ApplyProgress);
        Task<ModelDownloadResult> task = _downloadService.DownloadMissingAsync(ModelDirectory, progress, cancellationToken: token);
        _activeDownloadTask = task;

        try
        {
            await task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            ModelIntegrityReport finalCheck = await _downloadService.CheckIntegrityAsync(ModelDirectory, token).ConfigureAwait(false);
            if (finalCheck.IsComplete)
            {
                SetOnUi(() =>
                {
                    ProgressValue = 100;
                    ProgressPercentText = "100.0%";
                    SpeedText = "速度：已完成";
                    CurrentFileText = "当前文件：全部 5 个模型文件校验通过";
                    StatusText = "模型下载与最终完整性校验已完成，正在进入主界面…";
                });
                MarkReady();
            }
            else
            {
                SetOnUi(() =>
                {
                    ErrorText = "下载结束后复检仍有文件未通过校验：" + string.Join("、", finalCheck.InvalidFiles.Select(f => f.LocalFileName));
                    StatusText = "模型尚未完整，请点击“重试”或手动放置后点击“重新检查”。";
                });
            }
        }
        catch (OperationCanceledException)
        {
            _logger?.Log(AppLogLevel.Info, "模型下载任务已取消，正式文件未写入未完成内容。");
            SetOnUi(() =>
            {
                StatusText = "下载已取消；已保留 .part 断点文件，可点击“重试”继续下载，或点击“退出”关闭程序。";
                SpeedText = "速度：已停止";
            });
        }
        catch (ModelDownloadException ex)
        {
            _logger?.Log(AppLogLevel.Error, "模型下载失败（所有可用源均已尝试）：" + string.Join(" | ", ex.SourceErrors), ex);
            SetOnUi(() =>
            {
                ErrorText = ex.Message;
                StatusText = "下载失败，请点击“重试”继续（支持断点续传），或手动放置后点击“重新检查”。";
                SpeedText = "速度：已停止";
            });
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "模型下载发生未预期异常", ex);
            SetOnUi(() =>
            {
                ErrorText = $"下载过程中发生错误：{ex.Message}";
                StatusText = "下载出现异常，请点击“重试”，或手动放置模型后点击“重新检查”。";
                SpeedText = "速度：已停止";
            });
        }
        finally
        {
            _activeDownloadTask = null;
            _downloadCts?.Dispose();
            _downloadCts = null;
            SetOnUi(() => IsDownloading = false);
        }
    }

    private void ApplyProgress(ModelDownloadProgress p)
    {
        if (IsModelReady)
        {
            return;
        }

        ProgressValue = p.OverallPercent;
        ProgressPercentText = $"{p.OverallPercent:F1}%";
        SpeedText = $"速度：{FormatSpeed(p.BytesPerSecond)}";
        CurrentFileText = string.IsNullOrEmpty(p.CurrentFileName)
            ? "当前文件：全部文件已校验"
            : $"当前文件：{p.CurrentFileName}（{ModelDownloadService.FormatSize(p.CurrentFileDownloadedBytes)} / {ModelDownloadService.FormatSize(p.CurrentFileTotalBytes)}）";
        OverallBytesText = $"总进度：{ModelDownloadService.FormatSize(p.CompletedBytes)} / {ModelDownloadService.FormatSize(p.TotalBytes)}（{p.OverallPercent:F1}%）";
        StatusText = p.StatusMessage;
    }

    private void MarkReady()
    {
        SetOnUi(() =>
        {
            if (IsModelReady)
            {
                return;
            }

            IsModelReady = true;
            IsDownloading = false;
            IsChecking = false;
            ProgressValue = 100;
            ProgressPercentText = "100.0%";
            ErrorText = string.Empty;
            _logger?.Log(AppLogLevel.Info, "本地模型校验通过，进入主界面。");
            ModelReady?.Invoke();
        });
    }

    private static void SetOnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
        }
        else
        {
            Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal).GetAwaiter().GetResult();
        }
    }

    private static void RunOnUi(Action action) => SetOnUi(action);

    private static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0)
        {
            return "—";
        }

        return ModelDownloadService.FormatSize((long)bytesPerSecond) + "/s";
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(ModelDownloadViewModel));
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        CancelActiveDownload();
        _disposed = true;
        _lifetimeCts.Dispose();
        _commandGate.Dispose();
    }

    private sealed class UiProgress<T>(Action<T> callback) : IProgress<T>
    {
        public void Report(T value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                callback(value);
            }
            else
            {
                Dispatcher.UIThread.InvokeAsync(() => callback(value), DispatcherPriority.Normal).GetAwaiter().GetResult();
            }
        }
    }
}
