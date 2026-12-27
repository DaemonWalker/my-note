using System.Collections.Concurrent;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;

namespace MyNote.Tests;

public sealed class FakeSemanticSearchService : ISemanticSearchService
{
    public sealed record Call(
        string Query,
        int TopK,
        double? Threshold,
        IReadOnlyList<ChunkExclusion>? Exclusions,
        IReadOnlyList<string>? IncludedRelativePaths = null);

    private readonly List<Call> _calls = new();
    public IReadOnlyList<Call> Calls { get { lock (_calls) { return _calls.ToList(); } } }
    public int CallCount => Calls.Count;

    public List<SearchResultItem> DefaultItems { get; set; } = new();
    public Func<Call, int, Task<SemanticSearchResult>>? Responder { get; set; }

    public Task<SemanticSearchResult> SearchAsync(
        string queryText,
        int topK,
        double? thresholdOrNull,
        SemanticSearchOptions? options = null,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        List<string>? includedPaths = SemanticSearchOptions.NormalizeIncludedPaths(options?.IncludedRelativePaths);
        Call call = new(queryText, topK, thresholdOrNull, options?.Exclusions, includedPaths);
        int index;
        lock (_calls)
        {
            _calls.Add(call);
            index = _calls.Count - 1;
        }

        if (Responder != null)
        {
            return Responder(call, index);
        }

        IEnumerable<SearchResultItem> pool = DefaultItems;
        if (includedPaths is { Count: > 0 })
        {
            var allowed = includedPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            pool = pool.Where(item => allowed.Contains(SemanticSearchOptions.NormalizeRelativePath(item.RelativePath)));
        }
        IReadOnlyList<SearchResultItem> main = pool.Take(topK).ToList();
        return Task.FromResult(new SemanticSearchResult(
            SemanticSearchStatus.Success, main, new List<SearchResultItem>(), thresholdOrNull.HasValue, topK));
    }

    public static SearchResultItem MakeItem(
        string relativePath,
        string noteTitle,
        int start,
        int end,
        string text,
        double score = 0.8,
        int lineHint = 1,
        IReadOnlyList<SourceChunkInfo>? chunks = null)
    {
        string fullPath = "C:/unused/" + relativePath;
        chunks ??= new List<SourceChunkInfo>
        {
            new SourceChunkInfo(1, 1, relativePath, 0, start, end, "h", "", score)
        };
        return new SearchResultItem
        {
            NotePath = fullPath,
            RelativePath = relativePath.Replace('\\', '/'),
            NoteTitle = noteTitle,
            Month = relativePath.Contains('/') ? relativePath.Split('/')[0] : "2026-12",
            MergedStartOffset = start,
            MergedEndOffset = end,
            Text = text,
            Summary = text.Length <= 40 ? text : text[..40],
            HeadingPath = noteTitle,
            RepresentativeScore = score,
            SourceChunks = chunks,
            LineHint = lineHint
        };
    }

    public static SemanticSearchResult Ok(params SearchResultItem[] items)
        => new(SemanticSearchStatus.Success, items.ToList(), new List<SearchResultItem>(), true, Math.Max(1, items.Length));

    public static SemanticSearchResult IndexFail(string msg = "部分笔记索引更新失败：2026-12/bad.md")
        => new(SemanticSearchStatus.IndexFailed, Array.Empty<SearchResultItem>(), Array.Empty<SearchResultItem>(), true, 5, msg, new List<string> { "2026-12/bad.md" });
}

public sealed class FakeChatClient : IChatClient
{
    public sealed record Request(ModelProfile Profile, IReadOnlyList<ChatMessage> Messages, IReadOnlyList<ChatToolDefinition>? Tools = null);

    private readonly List<Request> _requests = new();
    public IReadOnlyList<Request> Requests { get { lock (_requests) { return _requests.ToList(); } } }
    public int CallCount => Requests.Count;

    public Func<int, ModelProfile, IReadOnlyList<ChatMessage>, Action<string>?, CancellationToken, Task<ChatResult>>? Handler { get; set; }

    public Task<ChatResult> SendAsync(ModelProfile profile, IReadOnlyList<ChatMessage> messages, Action<string>? onDelta = null, CancellationToken cancellationToken = default, IReadOnlyList<ChatToolDefinition>? tools = null)
    {
        int index;
        lock (_requests)
        {
            _requests.Add(new Request(profile.DeepClone(), messages.ToList(), tools?.ToList()));
            index = _requests.Count - 1;
        }

        if (Handler != null)
        {
            return Handler(index, profile, messages, onDelta, cancellationToken);
        }

        return Task.FromResult(new ChatResult
        {
            Content = "默认AI回复" + index,
            IsStream = profile.StreamEnabled,
            CompletionState = ChatCompletionState.Completed
        });
    }

    public Task<ConnectionTestResult> TestConnectionAsync(ModelProfile profile, CancellationToken cancellationToken = default)
        => Task.FromResult(new ConnectionTestResult { Success = true, Message = "ok" });
}

public sealed class FakeClipboardService : IClipboardService
{
    public string? LastText { get; private set; }
    public List<string> History { get; } = new();

    public Task SetTextAsync(string text)
    {
        LastText = text;
        History.Add(text);
        return Task.CompletedTask;
    }

    public Task<string?> GetTextAsync() => Task.FromResult(LastText);
}

public sealed class M5TestContext : IDisposable
{
    public required string Root { get; init; }
    public required AppPaths Paths { get; init; }
    public required SettingsStore SettingsStore { get; init; }
    public required ModelProfileManager ProfileManager { get; init; }
    public required ChatDatabaseStore Store { get; init; }
    public required FakeSemanticSearchService Search { get; init; }
    public required FakeChatClient Chat { get; init; }
    public required FakeClipboardService Clipboard { get; init; }
    public required NullChatDialogService Dialogs { get; init; }
    public required WorkspaceViewModel Workspace { get; init; }
    public required NoteFileService NoteFiles { get; init; }
    public required NoteChangeNotifier Notifier { get; init; }

    public static async Task<M5TestContext> CreateAsync(string? root = null)
    {
        root ??= Path.Combine(Path.GetTempPath(), "mynote-m5-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var paths = new AppPaths(root);
        paths.EnsureDirectories();

        var settings = new SettingsStore(paths, NullAppLogger.Instance);
        await settings.LoadAsync();
        var pm = new ModelProfileManager(settings);

        var notifier = new NoteChangeNotifier();
        var noteFiles = new NoteFileService(paths, notifier, NullAppLogger.Instance);
        var draftStore = new DraftStore(paths, NullAppLogger.Instance);
        var ws = new WorkspaceViewModel(paths, noteFiles, draftStore, NullNoteDialogService.Instance, null, null, NullAppLogger.Instance);

        return new M5TestContext
        {
            Root = root,
            Paths = paths,
            SettingsStore = settings,
            ProfileManager = pm,
            Store = new ChatDatabaseStore(paths, NullAppLogger.Instance),
            Search = new FakeSemanticSearchService(),
            Chat = new FakeChatClient(),
            Clipboard = new FakeClipboardService(),
            Dialogs = new NullChatDialogService(),
            Workspace = ws,
            NoteFiles = noteFiles,
            Notifier = notifier
        };
    }

    public async Task<ModelProfile> AddProfileAsync(
        string baseUrl = "http://127.0.0.1:1/v1",
        string model = "model-default",
        bool stream = true,
        int idleTimeout = 60,
        double? temperature = null)
    {
        var profile = new ModelProfile
        {
            Name = model,
            BaseUrl = baseUrl,
            ModelName = model,
            StreamEnabled = stream,
            IdleTimeoutSeconds = idleTimeout,
            ApiKey = ""
        };
        profile.SetProviderType(ProfileProviderTypes.Custom);
        if (temperature.HasValue)
        {
            profile.EnabledParameters.Add(new ProfileParameter
            {
                Name = "temperature",
                Kind = ProfileParameterKinds.Number,
                Enabled = true,
                Value = temperature.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)
            });
        }

        await ProfileManager.SaveProfileAsync(profile);
        await ProfileManager.SetActiveProfileAsync(profile.Id);
        return profile;
    }

    public async Task SetTopKAsync(int topK, bool thresholdEnabled = true, double threshold = 0.52)
    {
        await SettingsStore.UpdateAsync(s =>
        {
            s.TopK = topK;
            s.SimilarityThresholdEnabled = thresholdEnabled;
            s.SimilarityThreshold = threshold;
            return s;
        });
    }

    public QaChatViewModel NewQaVm(ChatDatabaseStore? store = null, ModelProfileManager? pm = null) =>
        new(Workspace, store ?? Store, Search, Chat, pm ?? ProfileManager, SettingsStore, Clipboard, NullAppLogger.Instance, Paths, Dialogs);

    public ExpansionChatViewModel NewExpansionVm(ChatDatabaseStore? store = null, IChatClient? chatClient = null) =>
        new(Workspace, store ?? Store, Search, chatClient ?? Chat, ProfileManager, SettingsStore, Clipboard, NullAppLogger.Instance, Paths, Dialogs);

    public async Task<string> WriteNoteOnDiskAsync(string fileName, string text)
    {
        string rel = "2026-12/" + fileName + ".md";
        string full = NotePathUtility.ResolveFromNotesRelativePath(Paths.NotesDirectory, rel);
        await SafeFileWriter.WriteUtf8NoBomAtomicAsync(full, text);
        return full;
    }

    public bool KeepRootOnDispose { get; set; }

    public void Dispose()
    {
        Store.Dispose();
        SettingsStore.Dispose();
        if (!KeepRootOnDispose)
        {
            TestModelPaths.SafeDeleteDir(Root);
        }
    }
}
