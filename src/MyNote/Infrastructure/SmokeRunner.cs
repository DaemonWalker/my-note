using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using MyNote.Views;

namespace MyNote.Infrastructure;

public static class SmokeRunner
{
    public const string ExpectedLlmReplyToken = "SMOKE_LLM_OK_2027";

    public static bool IsEnabled
        => IsScenarioEnabled(Environment.GetEnvironmentVariable(SmokeEnvironment.Scenario));

    internal static bool IsScenarioEnabled(string? scenarioValue)
        => !string.IsNullOrWhiteSpace(scenarioValue);

    public static void Schedule(
        MainWindow mainWindow,
        IServiceProvider services,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        ArgumentNullException.ThrowIfNull(mainWindow);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(desktop);

        Dispatcher.UIThread.Post(() =>
        {
            _ = RunEntryAsync(mainWindow, services, desktop);
        }, DispatcherPriority.Normal);
    }

    private static async Task RunEntryAsync(
        MainWindow mainWindow,
        IServiceProvider services,
        IClassicDesktopStyleApplicationLifetime desktop)
    {
        var session = new SmokeSession(mainWindow, services, desktop);
        await session.ExecuteAsync();
    }

    internal static bool IsTruthyScriptResult(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        try
        {
            return JsonSerializer.Deserialize<bool>(trimmed);
        }
        catch (JsonException)
        {
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[^1] == '"')
            {
                return string.Equals(trimmed[1..^1], "true", StringComparison.OrdinalIgnoreCase);
            }

            return false;
        }
    }

    private sealed class SmokeSession
    {
        private const string MarkerSentence = "冒烟语义检索标记：紫藤花落在青石台阶";
        private const string InitialBodyA = "# 冒烟笔记A\n\n" + MarkerSentence + "。\n";

        private static readonly byte[] OnePixelPng = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");

        private static readonly UnixFileMode PermissionLow9Mask = (UnixFileMode)0x1FF;
        private static readonly UnixFileMode DirOwnerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        private readonly MainWindow _mainWindow;
        private readonly IServiceProvider _services;
        private readonly IClassicDesktopStyleApplicationLifetime _desktop;
        private readonly SmokeReport _report = new();
        private readonly string _scenario;
        private readonly string? _apiKey;
        private readonly string? _reportPath;

        private AppPaths _paths = null!;
        private MainWindowViewModel _vm = null!;
        private MarkdownPreviewPresenter? _presenter;
        private EditorTabViewModel? _tabA;
        private string _noteAPath = string.Empty;
        private string _noteARelative = string.Empty;

        private bool _isolatedRootOk;
        private bool _modelGateReady;
        private bool _notesSavedOk;
        private bool _previewReadyOk;
        private bool _llmProfileSaved;

        private ModelProfile? _llmProfile;
        private bool _previewImageLoaded;
        private bool _previewBridgeRoundTrip;
        private bool _llmCompleted;

        internal SmokeSession(
            MainWindow mainWindow,
            IServiceProvider services,
            IClassicDesktopStyleApplicationLifetime desktop)
        {
            _mainWindow = mainWindow;
            _services = services;
            _desktop = desktop;
            _scenario = Environment.GetEnvironmentVariable(SmokeEnvironment.Scenario) ?? string.Empty;
            _apiKey = Environment.GetEnvironmentVariable(SmokeEnvironment.LlmApiKey);
            _reportPath = Environment.GetEnvironmentVariable(SmokeEnvironment.Report);
        }

        internal async Task ExecuteAsync()
        {
            await Task.Yield();

            try
            {
                if (!SmokeReportSupport.IsValidAbsoluteReportPath(_reportPath))
                {
                    Console.Error.WriteLine("[SMOKE] MYNOTE_SMOKE_REPORT 缺失或不是绝对路径，终止冒烟。");
                    PostShutdown(1);
                    return;
                }

                _paths = _services.GetRequiredService<AppPaths>();
                _vm = _services.GetRequiredService<MainWindowViewModel>();
                _report.Scenario = _scenario;
                _report.BaseDirectory = AppContext.BaseDirectory;
                _report.RuntimeDirectory = Path.TrimEndingDirectorySeparator(RuntimeEnvironment.GetRuntimeDirectory());
                _report.ProcessPath = Environment.ProcessPath ?? string.Empty;
                _report.DataRoot = _paths.Root;

                string? envRoot = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvironmentVariable);
                _isolatedRootOk = !string.IsNullOrWhiteSpace(envRoot)
                    && PathsEqual(Path.GetFullPath(envRoot), Path.GetFullPath(_paths.Root));
                _report.Assertions.Add(new SmokeAssertionResult
                {
                    Name = "isolation.data-root-override",
                    Passed = _isolatedRootOk
                });

                if (!_isolatedRootOk)
                {
                    _report.Failures.Add("isolation.data-root-override: MYNOTE_DATA_DIR 为空或与 paths.Root 不一致，拒绝触碰数据目录。");
                    await FinalizeReportAndExitAsync();
                    return;
                }

                await StepAsync("runtime.self-contained-coreclr", TimeSpan.FromSeconds(15), CheckSelfContainedRuntimeAsync);
                await StepAsync("runtime.bundled-onnx-loaded", TimeSpan.FromSeconds(30), CheckBundledOnnxAsync);
                await StepAsync("app.model-files-present-and-gate", TimeSpan.FromSeconds(120), CheckModelGateAsync);
                await StepAsync("permissions.managed-directories-0700", TimeSpan.FromSeconds(15), CheckDirectoryPermissionsAsync);

                await StepAsync("llm.custom-profile-saved", TimeSpan.FromSeconds(20), SaveLlmProfileAsync);
                await StepAsync(
                    "llm.loopback-sse-conversation",
                    TimeSpan.FromSeconds(60),
                    RunLoopbackLlmConversationAsync,
                    prerequisiteFailed: !_llmProfileSaved ? "llm.custom-profile-saved" : null);
                await StepAsync(
                    "llm.logs-redact-api-key",
                    TimeSpan.FromSeconds(20),
                    CheckLogsRedactionAsync,
                    prerequisiteFailed: !_llmProfileSaved ? "llm.custom-profile-saved" : null);

                await StepAsync(
                    "notes.create-open-dirty-save",
                    TimeSpan.FromSeconds(60),
                    CreateAndSaveNotesAsync,
                    _modelGateReady ? null : "app.model-files-present-and-gate");
                await StepAsync(
                    "notes.keyword-search-finds-a",
                    TimeSpan.FromSeconds(20),
                    CheckKeywordSearchAsync,
                    !_notesSavedOk ? "notes.create-open-save" : null);
                await StepAsync(
                    "notes.delete-c-to-trash",
                    TimeSpan.FromSeconds(30),
                    CheckTrashDeletionAsync,
                    _modelGateReady ? null : "app.model-files-present-and-gate");
                await StepAsync(
                    "notes.bge-semantic-search-a",
                    TimeSpan.FromSeconds(90),
                    CheckSemanticSearchAsync,
                    !_notesSavedOk ? "notes.create-open-save" : null);

                await StepAsync(
                    "preview.enter-wk-preview",
                    TimeSpan.FromSeconds(60),
                    EnterWkPreviewAsync,
                    !_notesSavedOk ? "notes.create-open-save" : null);
                await StepAsync(
                    "preview.shell-bridge-and-dom",
                    TimeSpan.FromSeconds(20),
                    CheckPreviewShellAndDomAsync,
                    !_previewReadyOk ? "preview.enter-wk-preview" : null);
                await StepAsync(
                    "preview.loopback-image-loaded",
                    TimeSpan.FromSeconds(20),
                    CheckPreviewImageLoadedAsync,
                    !_previewReadyOk ? "preview.enter-wk-preview" : null);
                await StepAsync(
                    "preview.bridge-meta-e-roundtrip",
                    TimeSpan.FromSeconds(20),
                    CheckPreviewBridgeRoundTripAsync,
                    !_previewReadyOk ? "preview.enter-wk-preview" : null);
                await StepAsync(
                    "preview.native-selection-copy-and-restore",
                    TimeSpan.FromSeconds(40),
                    CheckPreviewCopyAndRestoreAsync,
                    !_previewReadyOk ? "preview.enter-wk-preview" : null);
            }
            catch (Exception ex)
            {
                _report.Failures.Add(SmokeReportSupport.RedactFailure(
                    "runner.unhandled: " + ex.GetType().Name + ": " + ex.Message, _apiKey));
            }
            finally
            {
                if (_tabA != null && _tabA.IsPreviewMode)
                {
                    try
                    {
                        await _vm.Workspace.SetPreviewModeAsync(_tabA, false);
                    }
                    catch
                    {
                    }
                }

                _report.PreviewImageLoaded = _previewImageLoaded;
                _report.PreviewBridgeRoundTrip = _previewBridgeRoundTrip;
                _report.LlmCompleted = _llmCompleted;
                _report.LoadedOnnxRuntimePath = OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath ?? string.Empty;
            }

            await FinalizeReportAndExitAsync();
        }

        private async Task FinalizeReportAndExitAsync()
        {
            int exitCode = 1;
            bool reportWritten = false;
            if (SmokeReportSupport.IsValidAbsoluteReportPath(_reportPath))
            {
                try
                {
                    _report.Passed = _report.Assertions.Count > 0
                        && _report.Assertions.All(a => a.Passed)
                        && _report.Failures.Count == 0;
                    exitCode = _report.Passed ? 0 : 1;
                    await SmokeReportSupport.WriteReportAsync(_reportPath!, _report, _apiKey);
                    reportWritten = true;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[SMOKE] 写入冒烟报告失败（类型=" + ex.GetType().Name + "）。");
                    exitCode = 1;
                }
            }

            if (!reportWritten)
            {
                exitCode = 1;
            }

            Console.WriteLine(exitCode == 0 ? "[SMOKE] DONE PASS" : "[SMOKE] DONE FAIL");
            PostShutdown(exitCode);
        }

        private void PostShutdown(int exitCode)
        {
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    try
                    {
                        _mainWindow.PrepareForImmediateShutdown();
                    }
                    catch
                    {
                    }

                    if (OperatingSystem.IsMacOS() && Application.Current is App app)
                    {
                        typeof(App)
                            .GetField("_macExitPrepared", BindingFlags.Instance | BindingFlags.NonPublic)
                            ?.SetValue(app, true);
                    }

                    _desktop.Shutdown(exitCode);
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine("[SMOKE] desktop.Shutdown 异常（类型=" + ex.GetType().Name + "）。");
                }
            }, DispatcherPriority.Normal);
        }

        private async Task<bool> StepAsync(
            string name,
            TimeSpan timeout,
            Func<CancellationToken, Task<string?>> check,
            string? prerequisiteFailed = null)
        {
            if (prerequisiteFailed != null)
            {
                _report.Assertions.Add(new SmokeAssertionResult { Name = name, Passed = false });
                _report.Failures.Add(name + ": 因前置步骤失败而跳过（前置=" + prerequisiteFailed + "）。");
                Console.WriteLine("[SMOKE] " + name + " SKIP-FAIL");
                return false;
            }

            try
            {
                using var cts = new CancellationTokenSource();
                cts.CancelAfter(timeout);
                string? error = await check(cts.Token).WaitAsync(timeout);
                if (error == null)
                {
                    _report.Assertions.Add(new SmokeAssertionResult { Name = name, Passed = true });
                    Console.WriteLine("[SMOKE] " + name + " PASS");
                    return true;
                }

                _report.Assertions.Add(new SmokeAssertionResult { Name = name, Passed = false });
                _report.Failures.Add(SmokeReportSupport.RedactFailure(name + ": " + error, _apiKey));
                Console.WriteLine("[SMOKE] " + name + " FAIL");
                return false;
            }
            catch (Exception ex)
            {
                string reason = ex is TimeoutException
                    ? "步骤执行超时（上限 " + (int)timeout.TotalSeconds + " 秒）"
                    : ex.GetType().Name + ": " + ex.Message;
                _report.Assertions.Add(new SmokeAssertionResult { Name = name, Passed = false });
                _report.Failures.Add(SmokeReportSupport.RedactFailure(name + ": " + reason, _apiKey));
                Console.WriteLine("[SMOKE] " + name + " FAIL");
                return false;
            }
        }

        private static Task<string?> CheckSelfContainedRuntimeAsync(CancellationToken ct)
        {
            string baseDir = AppContext.BaseDirectory;
            string runtimeDir = RuntimeEnvironment.GetRuntimeDirectory();
            string coreClrName = OperatingSystem.IsWindows()
                ? "coreclr.dll"
                : OperatingSystem.IsMacOS() ? "libcoreclr.dylib" : "libcoreclr.so";

            if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(runtimeDir))
            {
                return Task.FromResult<string?>("BaseDirectory 或 RuntimeDirectory 为空。");
            }

            string rtFull = Path.GetFullPath(runtimeDir);
            string baseFull = Path.GetFullPath(baseDir);
            string coreClrPath = Path.Combine(rtFull, coreClrName);
            bool ok = IsUnderOrEqual(baseFull, rtFull) && File.Exists(coreClrPath) && IsUnderOrEqual(baseFull, coreClrPath);
            return Task.FromResult(ok ? null : "RuntimeDirectory 不在 BaseDirectory 内或缺少 CoreCLR 原生库。");
        }

        private static Task<string?> CheckBundledOnnxAsync(CancellationToken ct)
        {
            OnnxRuntimeNativeLoader.EnsureLoaded();
            string? path = OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath;
            string expectedFileName = OperatingSystem.IsWindows()
                ? "onnxruntime.dll"
                : OperatingSystem.IsMacOS() ? "libonnxruntime.dylib" : "libonnxruntime.so";

            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                return Task.FromResult<string?>("LoadedOnnxRuntimePath 为空或对应文件不存在。");
            }

            if (!string.Equals(Path.GetFileName(path), expectedFileName, StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult<string?>("LoadedOnnxRuntimePath 文件名不符合随包库名预期。");
            }

            if (!IsUnderOrEqual(AppContext.BaseDirectory, path))
            {
                return Task.FromResult<string?>("ONNX Runtime 未从应用目录加载。");
            }

            return Task.FromResult<string?>(null);
        }

        private async Task<string?> CheckModelGateAsync(CancellationToken ct)
        {
            string[] requiredFiles = ModelManifest.BgeSmallZhV15.Files.Select(f => f.LocalFileName).ToArray();
            var missing = requiredFiles.Where(name => !File.Exists(Path.Combine(_paths.EmbeddingModelDirectory, name))).ToList();
            if (missing.Count > 0)
            {
                return "隔离模型目录缺少模型文件，已拒绝初始化以免触发联网下载（缺失数=" + missing.Count + "）。";
            }

            await _vm.InitializeAsync();
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && (_vm.IsModelSetupVisible || !_vm.IsMainInterfaceVisible))
            {
                await Task.Delay(100, ct);
            }

            if (_vm.IsModelSetupVisible || !_vm.IsMainInterfaceVisible)
            {
                return "主界面未就绪（模型门禁引导页仍可见）。";
            }

            _modelGateReady = true;
            return null;
        }

        private Task<string?> CheckDirectoryPermissionsAsync(CancellationToken ct)
        {
            if (OperatingSystem.IsWindows())
            {
                return Task.FromResult<string?>(null);
            }

            foreach (string dir in new[]
            {
                _paths.NotesDirectory, _paths.ConfigDirectory, _paths.DataDirectory, _paths.LogsDirectory
            })
            {
                if (!Directory.Exists(dir))
                {
                    return Task.FromResult<string?>("受管目录不存在：" + Path.GetFileName(dir));
                }

                UnixFileMode mode = File.GetUnixFileMode(dir) & PermissionLow9Mask;
                if (mode != DirOwnerOnly)
                {
                    return Task.FromResult<string?>("目录权限非 0700：" + Path.GetFileName(dir) + "，实际低 9 位数值=" + (int)mode);
                }
            }

            return Task.FromResult<string?>(null);
        }

        private async Task<string?> SaveLlmProfileAsync(CancellationToken ct)
        {
            string? baseUrl = Environment.GetEnvironmentVariable(SmokeEnvironment.LlmBaseUrl);
            string? apiKey = Environment.GetEnvironmentVariable(SmokeEnvironment.LlmApiKey);
            if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrEmpty(apiKey))
            {
                return "LlmBaseUrl 或 LlmApiKey 环境变量为空。";
            }

            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri)
                || uri.Scheme != Uri.UriSchemeHttp
                || !uri.IsLoopback)
            {
                return "LlmBaseUrl 必须是 http scheme 的本地回环地址。";
            }

            var profile = new ModelProfile
            {
                Id = Guid.NewGuid().ToString("N"),
                Name = "MyNote Smoke Loopback",
                BaseUrl = baseUrl.Trim().TrimEnd('/'),
                ModelName = "mynote-smoke-model",
                ApiKey = apiKey,
                IdleTimeoutSeconds = 30,
                StreamEnabled = true,
                ProxyUrl = string.Empty,
                ExtraJson = string.Empty
            };
            profile.SetProviderType(ProfileProviderTypes.Custom);
            IReadOnlyList<string> validationErrors = ModelProfileManager.ValidateForSave(profile);
            if (validationErrors.Count > 0)
            {
                return "模型档案校验未通过（错误数=" + validationErrors.Count + "）。";
            }

            ISettingsStore settingsStore = _services.GetRequiredService<ISettingsStore>();
            await settingsStore.UpdateAsync(s =>
            {
                s.Profiles.RemoveAll(p => string.Equals(p.Name, profile.Name, StringComparison.Ordinal));
                s.Profiles.Add(profile.DeepClone());
                s.ActiveProfileId = profile.Id;
                return s;
            }, ct);

            if (!File.Exists(_paths.SettingsFile))
            {
                return "settings.json 保存后不存在。";
            }

            if (!OperatingSystem.IsWindows())
            {
                UnixFileMode mode = File.GetUnixFileMode(_paths.SettingsFile) & PermissionLow9Mask;
                if (mode != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
                {
                    return "settings.json 权限非 0600。";
                }
            }

            ModelProfile? savedActive = settingsStore.Current.Profiles.FirstOrDefault(p => p.Id == profile.Id);
            if (savedActive == null || settingsStore.Current.ActiveProfileId != profile.Id
                || savedActive.BaseUrl != profile.BaseUrl || savedActive.ApiKey != apiKey
                || savedActive.ProviderType != ProfileProviderTypes.Custom)
            {
                return "settings.json 内档案或激活档案 Id 校验不一致。";
            }

            _llmProfile = profile.DeepClone();
            _llmProfileSaved = true;
            return null;
        }

        private async Task<string?> RunLoopbackLlmConversationAsync(CancellationToken ct)
        {
            IChatClient chatClient = _services.GetRequiredService<IChatClient>();
            var collected = new StringBuilder();
            var messages = new[] { new ChatMessage("user", "请回复冒烟测试口令") };
            ChatResult result = await chatClient.SendAsync(
                _llmProfile!,
                messages,
                onDelta: delta =>
                {
                    lock (collected)
                    {
                        collected.Append(delta);
                    }
                },
                cancellationToken: ct);

            string deltaText;
            lock (collected)
            {
                deltaText = collected.ToString();
            }

            bool ok = result.IsCompleted
                && result.IsStream
                && !string.IsNullOrEmpty(result.Content)
                && result.Content.Contains(ExpectedLlmReplyToken, StringComparison.Ordinal)
                && deltaText.Contains(ExpectedLlmReplyToken, StringComparison.Ordinal);

            if (!ok)
            {
                return "LLM 对话未按流式完成或未包含约定口令（completed=" + result.IsCompleted
                    + ", stream=" + result.IsStream + ", contentLen=" + result.Content.Length + "）。";
            }

            _llmCompleted = true;
            return null;
        }

        private Task<string?> CheckLogsRedactionAsync(CancellationToken ct)
        {
            if (string.IsNullOrEmpty(_apiKey) || !Directory.Exists(_paths.LogsDirectory))
            {
                return Task.FromResult<string?>("日志目录或 ApiKey 条件不满足。");
            }

            string[] logFiles = Directory.GetFiles(_paths.LogsDirectory, "*.log", SearchOption.TopDirectoryOnly);
            if (logFiles.Length == 0)
            {
                return Task.FromResult<string?>("日志目录下没有 .log 文件。");
            }

            foreach (string file in logFiles)
            {
                ct.ThrowIfCancellationRequested();
                string content = File.ReadAllText(file);
                if (content.Contains(_apiKey, StringComparison.Ordinal))
                {
                    return Task.FromResult<string?>("日志文件包含完整假 API Key（文件名=" + Path.GetFileName(file) + "）。");
                }
            }

            return Task.FromResult<string?>(null);
        }

        private async Task<string?> CreateAndSaveNotesAsync(CancellationToken ct)
        {
            NoteFileService noteFiles = _services.GetRequiredService<NoteFileService>();
            string month = DateTimeOffset.Now.ToString("yyyy-MM");

            NoteInfo noteA = await noteFiles.CreateAsync(month, "冒烟笔记A", ct);
            NoteInfo noteB = await noteFiles.CreateAsync(month, "冒烟笔记B", ct);
            await noteFiles.SaveContentAsync(noteB.FilePath, "# 冒烟笔记B\n\n完全不同的普通内容，不含特定标记。\n", ct);
            await noteFiles.SaveContentAsync(noteA.FilePath, InitialBodyA, ct);

            EditorTabViewModel? tabA = await _vm.Workspace.OpenNoteAsync(noteA.FilePath, ct, ensureEditMode: true);
            if (tabA == null)
            {
                return "Workspace.OpenNoteAsync 未返回打开的 Tab。";
            }

            tabA.Document.Text = InitialBodyA + "\n手动保存补充：未保存缓冲验证段落。\n";
            if (!tabA.IsDirty)
            {
                return "编辑器缓冲插入文本后 IsDirty 未变为 true。";
            }

            await _vm.Workspace.SaveActiveTabAsync();
            byte[] savedBytes = await File.ReadAllBytesAsync(noteA.FilePath, ct);
            bool hasBom = savedBytes.Length >= 3
                && savedBytes[0] == 0xEF && savedBytes[1] == 0xBB && savedBytes[2] == 0xBF;
            string savedText = Encoding.UTF8.GetString(savedBytes);
            if (tabA.IsDirty || hasBom || !savedText.Contains("手动保存补充", StringComparison.Ordinal)
                || !savedText.Contains(MarkerSentence, StringComparison.Ordinal))
            {
                return "手动保存后 IsDirty、BOM 或落盘文本断言未通过。";
            }

            _noteAPath = noteA.FilePath;
            _noteARelative = noteA.RelativePath;
            _tabA = tabA;
            _notesSavedOk = true;
            return null;
        }

        private async Task<string?> CheckKeywordSearchAsync(CancellationToken ct)
        {
            IKeywordSearchService keywordSearch = _services.GetRequiredService<IKeywordSearchService>();
            IReadOnlyList<KeywordSearchResultItem> results = await keywordSearch.SearchAsync("紫藤花", ct);
            bool found = results.Any(r =>
                PathsEqual(r.FilePath, _noteAPath)
                || NormalizeRelative(r.RelativePath) == NormalizeRelative(_noteARelative));
            return found ? null : "关键词检索未命中笔记 A。";
        }

        private async Task<string?> CheckTrashDeletionAsync(CancellationToken ct)
        {
            NoteFileService noteFiles = _services.GetRequiredService<NoteFileService>();
            string month = DateTimeOffset.Now.ToString("yyyy-MM");
            NoteInfo noteC = await noteFiles.CreateAsync(month, "冒烟临时笔记C", ct);
            await noteFiles.SaveContentAsync(noteC.FilePath, "临时笔记 C 待删除正文。", ct);

            string trashPath = await noteFiles.DeleteToTrashAsync(noteC.FilePath, ct);
            if (File.Exists(noteC.FilePath) || !File.Exists(trashPath))
            {
                return "移入回收站后原文件仍存在或回收站目标不存在。";
            }

            string trashFull = Path.GetFullPath(trashPath);
            string trashRoot = Path.GetFullPath(_paths.TrashDirectory);
            if (!IsUnderOrEqual(trashRoot, trashFull) || PathsEqual(trashFull, trashRoot))
            {
                return "回收站目标路径不在 trash/ 目录内。";
            }

            var groups = await noteFiles.ScanAsync(ct);
            if (groups.SelectMany(g => g.Notes).Any(n => PathsEqual(n.FilePath, noteC.FilePath)))
            {
                return "ScanAsync 仍包含已删除的笔记 C。";
            }

            bool onDisk = Directory.EnumerateFiles(_paths.NotesDirectory, "*.md", SearchOption.AllDirectories)
                .Any(f => PathsEqual(f, noteC.FilePath));
            return onDisk ? "notes/ 扫描仍发现笔记 C 文件。" : null;
        }

        private async Task<string?> CheckSemanticSearchAsync(CancellationToken ct)
        {
            IIndexCoordinator coordinator = _services.GetRequiredService<IIndexCoordinator>();
            await coordinator.StartAsync(ct);
            long sequence = coordinator.CurrentSequence;
            IndexBarrierResult barrier = await coordinator.WaitForBarrierAsync(sequence, ct);
            if (barrier.HasFailures)
            {
                return "索引 barrier 返回部分失败（失败数=" + barrier.FailedRelativePaths.Count + "）。";
            }

            await coordinator.WaitForIdleAsync(TimeSpan.FromSeconds(20), ct);

            ISemanticSearchService semantic = _services.GetRequiredService<ISemanticSearchService>();
            SemanticSearchResult search = await semantic.SearchAsync("紫藤花 青石台阶", 5, 0.1, null, ct);
            if (search.Status != SemanticSearchStatus.Success)
            {
                return "语义检索状态非 Success（Status=" + search.Status + "）。";
            }

            bool found = search.MainResults.Concat(search.LowScoreResults).Any(item =>
                NormalizeRelative(item.RelativePath) == NormalizeRelative(_noteARelative)
                || PathsEqual(item.NotePath, _noteAPath));
            if (!found)
            {
                return "语义检索结果未包含笔记 A 的相对路径（结果数=" + search.MainResults.Count + "）。";
            }

            string? loaded = OnnxRuntimeNativeLoader.LoadedOnnxRuntimePath;
            if (string.IsNullOrWhiteSpace(loaded) || !File.Exists(loaded))
            {
                return "语义检索真实推理后 LoadedOnnxRuntimePath 为空或文件不存在。";
            }

            return null;
        }

        private async Task<string?> EnterWkPreviewAsync(CancellationToken ct)
        {
            if (_tabA == null)
            {
                return "笔记 A 的 Tab 不存在。";
            }

            if (!_mainWindow.IsVisible)
            {
                _mainWindow.Show();
            }

            MarkdownPreviewPresenter? presenter =
                _mainWindow.FindControl<MarkdownPreviewPresenter>("MarkdownPreviewPresenter")
                ?? _vm.Workspace.PreviewPresenter as MarkdownPreviewPresenter;
            if (presenter == null)
            {
                return "找不到主窗口的 MarkdownPreviewPresenter 实例。";
            }

            string? noteDir = Path.GetDirectoryName(_noteAPath);
            if (string.IsNullOrWhiteSpace(noteDir))
            {
                return "无法解析笔记 A 所在目录。";
            }

            string imagePath = Path.Combine(noteDir, "smoke-dot.png");
            if (!_paths.IsUnderRoot(imagePath))
            {
                return "测试图片路径不在隔离 notes 根下。";
            }

            await File.WriteAllBytesAsync(imagePath, OnePixelPng, ct);

            const string previewMarkdown = "# 冒烟预览验证\n\n**WK加粗标记甲乙丙**\n\n图片段落：\n\n![圆点](smoke-dot.png)\n";
            IMarkdownPreviewHtmlRenderer renderer = _services.GetRequiredService<IMarkdownPreviewHtmlRenderer>();
            string renderedHtml = renderer.RenderBodyHtml(previewMarkdown, noteDir, loopbackBaseUrl: null);
            if (!renderedHtml.Contains("image?src=", StringComparison.Ordinal)
                || !renderedHtml.Contains("<img ", StringComparison.Ordinal)
                || renderedHtml.Contains("src=\"smoke-dot.png\"", StringComparison.Ordinal)
                || renderedHtml.Contains("](smoke-dot.png)", StringComparison.Ordinal)
                || !renderedHtml.Contains("<strong>", StringComparison.Ordinal))
            {
                return "MarkdownPreviewHtmlRenderer 本地图片回环地址转换断言未通过。";
            }

            _tabA.Document.Text = previewMarkdown;
            if (!_tabA.IsDirty)
            {
                return "预览测试正文写入后 IsDirty 未为 true。";
            }

            bool saved = await _vm.Workspace.SaveTabAsync(_tabA, ct);
            if (!saved || _tabA.IsDirty || !File.Exists(imagePath))
            {
                return "预览测试正文与图片保存未成功。";
            }

            await _vm.Workspace.SetPreviewModeAsync(_tabA, true);

            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (presenter.IsReady && !presenter.IsFallbackVisibleForSmoke && _tabA.IsPreviewMode)
                {
                    _presenter = presenter;
                    _previewReadyOk = true;
                    return null;
                }

                await Task.Delay(100, ct);
            }

            return "20 秒内 WKWebView 预览未就绪或仍显示兜底面板。";
        }

        private async Task<string?> CheckPreviewShellAndDomAsync(CancellationToken ct)
        {
            MarkdownPreviewPresenter p = _presenter!;
            bool shellOk = SmokeRunner.IsTruthyScriptResult(await p.EvaluateSmokeScriptAsync(
                "typeof window.mynotePreview === 'object' && window.mynotePreview !== null", ct));
            bool bridgeOk = SmokeRunner.IsTruthyScriptResult(await p.EvaluateSmokeScriptAsync(
                "typeof window.invokeCSharpAction === 'function' || typeof invokeCSharpAction === 'function' || !!(window.webkit && window.webkit.messageHandlers && window.webkit.messageHandlers.postAvWebViewMessage)", ct));
            bool domOk = SmokeRunner.IsTruthyScriptResult(await p.EvaluateSmokeScriptAsync(
                "!!document.querySelector('strong') && document.body.innerText.indexOf('WK加粗标记') >= 0", ct));

            if (!shellOk) return "window.mynotePreview 壳 JS 未就绪。";
            if (!bridgeOk) return "Avalonia WKWebView C# 桥函数未注入。";
            if (!domOk) return "WK DOM 未包含 <strong> 与预期加粗文本。";
            return null;
        }

        private async Task<string?> CheckPreviewImageLoadedAsync(CancellationToken ct)
        {
            MarkdownPreviewPresenter p = _presenter!;
            const string imageJs = "Array.prototype.some.call(document.images, function(i){ return i.complete && i.naturalWidth > 0; })";
            DateTime deadline = DateTime.UtcNow.AddSeconds(12);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                string? raw = await p.EvaluateSmokeScriptAsync(imageJs, ct);
                if (SmokeRunner.IsTruthyScriptResult(raw))
                {
                    _previewImageLoaded = true;
                    return null;
                }

                await Task.Delay(150, ct);
            }

            return "12 秒内未检测到 naturalWidth > 0 的回环图片。";
        }

        private async Task<string?> CheckPreviewBridgeRoundTripAsync(CancellationToken ct)
        {
            MarkdownPreviewPresenter p = _presenter!;
            EditorTabViewModel tab = _tabA!;

            await Task.Delay(300, ct);
            await p.EvaluateSmokeScriptAsync(
                "document.dispatchEvent(new KeyboardEvent('keydown', {key:'e', ctrlKey:true, metaKey:false, altKey:false, shiftKey:false, bubbles:true, cancelable:true})); 'ok'", ct);
            await Task.Delay(400, ct);
            if (!tab.IsPreviewMode)
            {
                return "Mac 下 Ctrl+E 错误触发了预览切换。";
            }

            await Task.Delay(300, ct);
            await p.EvaluateSmokeScriptAsync(
                "document.dispatchEvent(new KeyboardEvent('keydown', {key:'e', ctrlKey:false, metaKey:true, altKey:false, shiftKey:false, bubbles:true, cancelable:true})); 'ok'", ct);

            DateTime deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                if (!tab.IsPreviewMode)
                {
                    _previewBridgeRoundTrip = true;
                    return null;
                }

                await Task.Delay(100, ct);
            }

            return "Meta+E 快捷键 8 秒内未通过 JS 桥退出预览模式。";
        }

        private async Task<string?> CheckPreviewCopyAndRestoreAsync(CancellationToken ct)
        {
            MarkdownPreviewPresenter p = _presenter!;
            EditorTabViewModel tab = _tabA!;
            IClipboardService clipboardService = _services.GetRequiredService<IClipboardService>();

            string? originalClipboard = null;
            try
            {
                originalClipboard = await clipboardService.GetTextAsync();
            }
            catch
            {
            }

            string? failure = null;
            try
            {
                await _vm.Workspace.SetPreviewModeAsync(tab, true);
                DateTime deadline = DateTime.UtcNow.AddSeconds(10);
                while (DateTime.UtcNow < deadline
                    && (!p.IsReady || p.IsFallbackVisibleForSmoke || !tab.IsPreviewMode))
                {
                    ct.ThrowIfCancellationRequested();
                    await Task.Delay(100, ct);
                }

                if (!p.IsReady || p.IsFallbackVisibleForSmoke || !tab.IsPreviewMode)
                {
                    return "重新进入预览态等待 IsReady 超时。";
                }

                await p.EvaluateSmokeScriptAsync("window.getSelection().selectAllChildren(document.body); 'ok'", ct);
                if (!p.TryCopySelection())
                {
                    failure = "presenter.TryCopySelection() 返回 false。";
                }
            }
            catch (Exception)
            {
                failure = "复制流程抛出异常，未能完成验证。";
            }
            finally
            {
                if (!string.IsNullOrEmpty(originalClipboard))
                {
                    try { await clipboardService.SetTextAsync(originalClipboard); } catch { }
                }

                try
                {
                    await _vm.Workspace.SetPreviewModeAsync(tab, false);
                }
                catch
                {
                }
            }

            if (tab.IsPreviewMode)
            {
                return "切回编辑态后 IsPreviewMode 仍为 true。";
            }

            return failure;
        }

        private static bool PathsEqual(string a, string b)
            => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static string NormalizeRelative(string path)
            => path.Replace('\\', '/').TrimStart('/');

        private static bool IsUnderOrEqual(string rootDirectory, string candidatePath)
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
            string candidate = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidatePath));
            string relative = Path.GetRelativePath(root, candidate);
            return relative == "."
                || (!Path.IsPathRooted(relative)
                    && relative != ".."
                    && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
        }
    }
}
