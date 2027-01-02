using System.Text;
using System.Text.Json;
using MyNote.Infrastructure;
using MyNote.Models;

namespace MyNote.Services;

public sealed class SettingsStore : ISettingsStore, IDisposable
{
    private readonly SemaphoreSlim _mutex = new(1, 1);
    private readonly string _settingsFile;
    private readonly string _configDirectory;
    private readonly IAppLogger? _logger;
    private AppSettings _current = new();
    private bool _isCorrupted;
    private bool _disposed;

    internal Func<string, CancellationToken, Task>? BeforeCommitForTests { get; set; }

    public SettingsStore(AppPaths paths, IAppLogger? logger = null)
        : this(paths.SettingsFile, logger)
    {
    }

    public SettingsStore(string settingsFile, IAppLogger? logger = null)
    {
        _settingsFile = Path.GetFullPath(settingsFile);
        _configDirectory = Path.GetDirectoryName(_settingsFile)
            ?? throw new ArgumentException("设置文件路径必须包含目录。", nameof(settingsFile));
        _logger = logger;
    }

    public AppSettings Current
    {
        get
        {
            lock (_currentSync)
            {
                return _current.DeepClone();
            }
        }
    }

    private readonly object _currentSync = new();

    public bool IsCorrupted
    {
        get { lock (_currentSync) { return _isCorrupted; } }
    }

    public string? LastLoadError
    {
        get { lock (_currentSync) { return _lastLoadError; } }
    }

    public string? LastBackupFile
    {
        get { lock (_currentSync) { return _lastBackupFile; } }
    }

    private string? _lastLoadError;
    private string? _lastBackupFile;

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_settingsFile))
            {
                lock (_currentSync)
                {
                    _current = new AppSettings();
                    _isCorrupted = false;
                    _lastLoadError = null;
                    _lastBackupFile = null;
                    return _current.DeepClone();
                }
            }

            try
            {
                PosixFilePermissions.SetFileOwnerOnly(_settingsFile);
                byte[] bytes = await File.ReadAllBytesAsync(_settingsFile, cancellationToken).ConfigureAwait(false);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(bytes, SettingsJson.Options);
                if (loaded == null)
                {
                    throw new JsonException("JSON 根节点不是对象。");
                }

                loaded.NormalizeExpansionToolSettings();
                string[] problems = loaded.Validate().ToArray();
                if (problems.Length > 0)
                {
                    throw new JsonException(string.Join("；", problems));
                }

                lock (_currentSync)
                {
                    _current = loaded;
                    _isCorrupted = false;
                    _lastLoadError = null;
                    _lastBackupFile = null;
                    return _current.DeepClone();
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
            {
                string? backupPath = WriteCorruptBackupSafe();
                string message = $"配置文件“{_settingsFile}”读取失败：{ex.Message}。" +
                    (backupPath != null
                        ? $"已保留原文件并另存备份“{backupPath}”，内存暂用默认值，拒绝自动覆盖原文件。"
                        : "已保留原文件未做任何覆盖（备份写入失败，请手动备份后检查）。");

                lock (_currentSync)
                {
                    _current = new AppSettings();
                    _isCorrupted = true;
                    _lastLoadError = message;
                    _lastBackupFile = backupPath;
                }

                _logger?.Log(AppLogLevel.Error, $"settings.json 加载失败：{LogSanitizer.Redact(ex.Message)}");
                return Current;
            }
        }
        finally
        {
            _mutex.Release();
        }
    }

    public async Task<AppSettings> UpdateAsync(
        Func<AppSettings, AppSettings> update,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        ThrowIfDisposed();

        await _mutex.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_currentSync)
            {
                if (_isCorrupted)
                {
                    throw new SettingsStoreException(
                        "当前配置文件存在损坏或非法值，已保留原文件及备份，禁止用默认值覆盖（避免丢失其中的 API Key 等配置）。" +
                        "请先手动备份并修复 config/settings.json，或删除损坏文件后重新启动。");
                }
            }

            AppSettings baseSnapshot = Current;
            AppSettings next = update(baseSnapshot) ?? throw new SettingsStoreException("设置更新回调返回了 null。");
            next.NormalizeExpansionToolSettings();
            string[] problems = next.Validate().ToArray();
            if (problems.Length > 0)
            {
                throw new SettingsStoreException("设置值不合法：" + string.Join("；", problems));
            }

            string json = JsonSerializer.Serialize(next, SettingsJson.Options);
            byte[] utf8Bytes = Encoding.UTF8.GetBytes(json);

            try
            {
                Directory.CreateDirectory(_configDirectory);
                string tempFile = Path.Combine(_configDirectory, $".settings-{Guid.NewGuid():N}.tmp");
                try
                {
                    using (FileStream fs = PosixFilePermissions.CreateOwnerOnlyFileStream(tempFile, FileMode.CreateNew))
                    {
                        await fs.WriteAsync(utf8Bytes, cancellationToken).ConfigureAwait(false);
                        await fs.FlushAsync(cancellationToken).ConfigureAwait(false);
                        fs.Flush(true);
                    }

                    if (BeforeCommitForTests != null)
                    {
                        await BeforeCommitForTests(tempFile, cancellationToken).ConfigureAwait(false);
                    }

                    File.Move(tempFile, _settingsFile, overwrite: true);
                    PosixFilePermissions.SetFileOwnerOnly(_settingsFile);
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tempFile))
                        {
                            File.Delete(tempFile);
                        }
                    }
                    catch
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or OperationCanceledException)
            {
                _logger?.Log(AppLogLevel.Error, $"settings.json 原子写入失败，保持原配置不变：{LogSanitizer.Redact(ex.Message)}");
                throw new SettingsStoreException($"设置保存失败，未修改原文件与当前生效设置：{ex.Message}", ex);
            }

            lock (_currentSync)
            {
                _current = next.DeepClone();
            }

            return Current;
        }
        finally
        {
            _mutex.Release();
        }
    }

    private string? WriteCorruptBackupSafe()
    {
        try
        {
            string backupName = $"settings.json.corrupt-{DateTime.Now:yyyyMMddHHmmssfff}.bak";
            string backupPath = Path.Combine(_configDirectory, backupName);
            File.Copy(_settingsFile, backupPath, overwrite: false);
            PosixFilePermissions.SetFileOwnerOnly(backupPath);
            return backupPath;
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "备份损坏设置文件失败：" + ex.Message, ex);
            return null;
        }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException(nameof(SettingsStore));
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _mutex.Dispose();
    }
}
