using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public enum SearchMode
{
    Keyword = 0,
    Semantic = 1
}

public partial class KeywordResultItemViewModel : ViewModelBase
{
    public KeywordResultItemViewModel(KeywordSearchResultItem model, Func<KeywordResultItemViewModel, Task> onOpen)
    {
        Model = model;
        OnOpen = onOpen;
    }

    public KeywordSearchResultItem Model { get; }
    public string FileName => Model.FileName;
    public string Month => Model.Month;
    public string Snippet => Model.SnippetDisplayText;

    [ObservableProperty]
    private bool _isSelected;

    public Func<KeywordResultItemViewModel, Task> OnOpen { get; }

    [RelayCommand]
    private Task OpenAsync() => OnOpen(this);
}

public partial class SemanticResultItemViewModel : ViewModelBase
{
    public SemanticResultItemViewModel(SearchResultItem model, Func<SemanticResultItemViewModel, Task> onOpen)
    {
        Model = model;
        OnOpen = onOpen;
    }

    public SearchResultItem Model { get; }
    public string NoteTitle => Model.NoteTitle;
    public string FileName => Model.NoteTitle + ".md";
    public string Month => Model.Month;
    public string Summary => Model.Summary;
    public string HeadingPath => Model.HeadingPath;
    public double Score => Model.RepresentativeScore;
    public string ScoreText => "相似度 " + Model.RepresentativeScore.ToString("0.000", CultureInfo.InvariantCulture);

    [ObservableProperty]
    private bool _isSelected;

    public Func<SemanticResultItemViewModel, Task> OnOpen { get; }

    [RelayCommand]
    private Task OpenAsync() => OnOpen(this);
}

public partial class SearchViewModel : ViewModelBase
{
    private readonly WorkspaceViewModel? _workspace;
    private readonly ISettingsStore? _settingsStore;
    private readonly IKeywordSearchService? _keywordSearch;
    private readonly ISemanticSearchService? _semanticSearch;
    private readonly Func<ISemanticSearchService>? _semanticSearchFactory;
    private readonly Func<IIndexCoordinator>? _indexCoordinatorFactory;
    private readonly IAppLogger? _logger;

    private IIndexCoordinator? _coordinator;
    private Task? _coordinatorStartTask;
    private CancellationTokenSource? _keywordCts;
    private CancellationTokenSource? _semanticCts;
    private long _keywordVersion;
    private long _semanticVersion;
    private bool _lastSemanticSearchSucceeded;
    private bool _lastThresholdEnabled = true;
    private int _lastEffectiveTopK = 5;

    public SearchViewModel(
        WorkspaceViewModel? workspace,
        SettingsViewModel settings,
        ISettingsStore? settingsStore,
        IKeywordSearchService? keywordSearch = null,
        ISemanticSearchService? semanticSearch = null,
        Func<IIndexCoordinator>? indexCoordinatorFactory = null,
        IAppLogger? logger = null,
        Func<ISemanticSearchService>? semanticSearchFactory = null)
    {
        _workspace = workspace;
        Settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _settingsStore = settingsStore;
        _keywordSearch = keywordSearch;
        _semanticSearch = semanticSearch;
        _semanticSearchFactory = semanticSearchFactory;
        _indexCoordinatorFactory = indexCoordinatorFactory;
        _logger = logger;

        if (workspace?.Paths != null && keywordSearch == null)
        {
            _keywordSearch = new KeywordSearchService(workspace.Paths, logger);
        }

        _lastEffectiveTopK = settingsStore?.Current.TopK ?? SearchConstants.DefaultTopK;
        _lowScoreToggleText = string.Format(SearchConstants.LowScoreTemplate, _lastEffectiveTopK);
    }

    public bool CanStartIndexCoordinator => _indexCoordinatorFactory != null;

    public SettingsViewModel Settings { get; }

    public ObservableCollection<KeywordResultItemViewModel> KeywordResults { get; } = new();
    public ObservableCollection<SemanticResultItemViewModel> SemanticResults { get; } = new();
    public ObservableCollection<SemanticResultItemViewModel> SemanticLowScoreResults { get; } = new();

    [ObservableProperty]
    private SearchMode _mode = SearchMode.Keyword;

    [ObservableProperty]
    private KeywordResultItemViewModel? _selectedKeywordResult;

    [ObservableProperty]
    private SemanticResultItemViewModel? _selectedSemanticResult;

    [ObservableProperty]
    private SemanticResultItemViewModel? _selectedLowScoreResult;

    [ObservableProperty]
    private string _keywordQuery = string.Empty;

    [ObservableProperty]
    private string _semanticQuery = string.Empty;

    [ObservableProperty]
    private bool _hasKeywordSearched;

    [ObservableProperty]
    private bool _hasSemanticSearched;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _keywordStatusText = string.Empty;

    [ObservableProperty]
    private string _semanticStatusText = string.Empty;

    [ObservableProperty]
    private string _emptyStateText = string.Empty;

    [ObservableProperty]
    private bool _showSemanticEmptyState;

    [ObservableProperty]
    private bool _isLowScoreExpanded;

    [ObservableProperty]
    private string _lowScoreToggleText;

    [ObservableProperty]
    private bool _isRetrievalSettingsOpen;

    [ObservableProperty]
    private string _indexStatusText = NoteIndexCoordinator.InitialStatusText;

    public bool IsKeywordMode => Mode == SearchMode.Keyword;
    public bool IsSemanticMode => Mode == SearchMode.Semantic;

    public string CurrentQuery
    {
        get => IsKeywordMode ? KeywordQuery : SemanticQuery;
        set
        {
            if (IsKeywordMode)
            {
                KeywordQuery = value;
            }
            else
            {
                SemanticQuery = value;
            }

            OnPropertyChanged(nameof(CurrentQuery));
            if (string.IsNullOrWhiteSpace(value))
            {
                HasActiveSearchViewOverride = false;
                RefreshVisibility();
            }
        }
    }

    public bool HasActiveSearchViewOverride { get; private set; }

    public bool KeywordResultsVisible => IsKeywordMode && HasKeywordSearched && HasActiveSearchViewOverride && !string.IsNullOrWhiteSpace(KeywordQuery);
    public bool SemanticResultsVisible => IsSemanticMode && HasSemanticSearched && HasActiveSearchViewOverride && !string.IsNullOrWhiteSpace(SemanticQuery);
    public bool NormalListVisible => !KeywordResultsVisible && !SemanticResultsVisible;
    public bool IsLowScoreSectionVisible => SemanticResultsVisible && _lastThresholdEnabled;
    public bool IsCancelSearchVisible => IsSearching;
    public bool HasLowScoreResults => SemanticLowScoreResults.Count > 0;

    public IIndexCoordinator? Coordinator => _coordinator;

    public Task StartIndexCoordinatorAsync(CancellationToken cancellationToken = default)
    {
        if (_coordinatorStartTask != null)
        {
            return _coordinatorStartTask;
        }

        if (_indexCoordinatorFactory == null)
        {
            return Task.CompletedTask;
        }

        _coordinatorStartTask = StartCoordinatorCoreAsync(cancellationToken);
        return _coordinatorStartTask;
    }

    private async Task StartCoordinatorCoreAsync(CancellationToken cancellationToken)
    {
        IIndexCoordinator coordinator = _indexCoordinatorFactory!();
        _coordinator = coordinator;
        coordinator.StatusTextChanged += OnCoordinatorStatusTextChanged;
        IndexStatusText = coordinator.CurrentStatusText;
        await coordinator.StartAsync(cancellationToken).ConfigureAwait(false);
        IndexStatusText = coordinator.CurrentStatusText;
    }

    public void AttachStartedCoordinator(IIndexCoordinator coordinator)
    {
        _coordinator = coordinator;
        coordinator.StatusTextChanged += OnCoordinatorStatusTextChanged;
        IndexStatusText = coordinator.CurrentStatusText;
    }

    private void OnCoordinatorStatusTextChanged(object? sender, string text)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            IndexStatusText = text;
        }
        else
        {
            Dispatcher.UIThread.Post(() => IndexStatusText = text, DispatcherPriority.Normal);
        }
    }

    [RelayCommand]
    public void SetSearchMode(string mode)
    {
        SearchMode next = string.Equals(mode, "Semantic", StringComparison.OrdinalIgnoreCase)
            || string.Equals(mode, "语义", StringComparison.OrdinalIgnoreCase)
            ? SearchMode.Semantic
            : SearchMode.Keyword;

        if (Mode != next)
        {
            Mode = next;
            HasActiveSearchViewOverride = true;
            OnPropertyChanged(nameof(CurrentQuery));
            RefreshVisibility();
        }
    }

    partial void OnModeChanged(SearchMode value)
    {
        OnPropertyChanged(nameof(IsKeywordMode));
        OnPropertyChanged(nameof(IsSemanticMode));
        RefreshVisibility();
    }

    partial void OnKeywordQueryChanged(string value)
    {
        if (IsKeywordMode)
        {
            OnPropertyChanged(nameof(CurrentQuery));
            if (string.IsNullOrWhiteSpace(value))
            {
                HasActiveSearchViewOverride = false;
                RefreshVisibility();
            }
        }
    }

    partial void OnSemanticQueryChanged(string value)
    {
        if (IsSemanticMode)
        {
            OnPropertyChanged(nameof(CurrentQuery));
            if (string.IsNullOrWhiteSpace(value))
            {
                HasActiveSearchViewOverride = false;
                RefreshVisibility();
            }
        }
    }

    partial void OnKeywordStatusTextChanged(string value) => RefreshVisibility();
    partial void OnHasKeywordSearchedChanged(bool value) => RefreshVisibility();
    partial void OnHasSemanticSearchedChanged(bool value) => RefreshVisibility();

    partial void OnIsSearchingChanged(bool value)
    {
        OnPropertyChanged(nameof(IsCancelSearchVisible));
    }

    partial void OnIsLowScoreExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsLowScoreSectionVisible));
    }

    private void RefreshVisibility()
    {
        OnPropertyChanged(nameof(KeywordResultsVisible));
        OnPropertyChanged(nameof(SemanticResultsVisible));
        OnPropertyChanged(nameof(NormalListVisible));
        OnPropertyChanged(nameof(IsLowScoreSectionVisible));
        if (_workspace != null)
        {
            _workspace.Notes.IsNoteListContainerVisible = NormalListVisible;
        }
    }

    [RelayCommand]
    public async Task SearchAsync()
    {
        HasActiveSearchViewOverride = true;
        RefreshVisibility();
        if (IsKeywordMode)
        {
            await RunKeywordSearchAsync(CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await RunSemanticSearchAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    [RelayCommand]
    public void ClearSearch()
    {
        if (IsKeywordMode)
        {
            _keywordCts?.Cancel();
            KeywordQuery = string.Empty;
            CurrentQuery = string.Empty;
            HasKeywordSearched = false;
            KeywordStatusText = string.Empty;
            KeywordResults.Clear();
            SelectedKeywordResult = null;
        }
        else
        {
            _semanticCts?.Cancel();
            SemanticQuery = string.Empty;
            CurrentQuery = string.Empty;
            HasSemanticSearched = false;
            HasSemanticSearchSucceeded(false);
            SemanticStatusText = string.Empty;
            SemanticResults.Clear();
            SemanticLowScoreResults.Clear();
            SelectedSemanticResult = null;
            SelectedLowScoreResult = null;
        }

        HasActiveSearchViewOverride = false;
        RefreshVisibility();
    }

    private void HasSemanticSearchSucceeded(bool value)
    {
        _lastSemanticSearchSucceeded = value;
        ShowSemanticEmptyState = false;
        EmptyStateText = string.Empty;
    }

    [RelayCommand]
    public void CancelSearch()
    {
        if (IsKeywordMode)
        {
            _keywordCts?.Cancel();
            KeywordStatusText = "已取消本次搜索";
        }
        else
        {
            _semanticCts?.Cancel();
            SemanticStatusText = "已取消本次搜索";
            ShowSemanticEmptyState = false;
            EmptyStateText = string.Empty;
        }
    }

    [RelayCommand]
    private void ToggleRetrievalSettings() => IsRetrievalSettingsOpen = !IsRetrievalSettingsOpen;

    [RelayCommand]
    private void ToggleLowScoreResults() => IsLowScoreExpanded = !IsLowScoreExpanded;

    private async Task RunKeywordSearchAsync(CancellationToken cancellationToken)
    {
        string query = KeywordQuery.Trim();
        _keywordCts?.Cancel();
        if (string.IsNullOrWhiteSpace(query) || _keywordSearch == null)
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _keywordCts = cts;
        long version = ++_keywordVersion;
        IsSearching = true;
        try
        {
            IReadOnlyList<KeywordSearchResultItem> items = await _keywordSearch.SearchAsync(query, cts.Token).ConfigureAwait(false);
            if (version != _keywordVersion || cts.IsCancellationRequested)
            {
                return;
            }

            await RunOnUiAsync(() =>
            {
                KeywordResults.Clear();
                foreach (KeywordSearchResultItem item in items)
                {
                    KeywordResults.Add(new KeywordResultItemViewModel(item, OpenKeywordResultAsync));
                }

                SelectedKeywordResult = null;
                HasKeywordSearched = true;
                KeywordStatusText = items.Count == 0 ? "未找到匹配的笔记" : $"找到 {items.Count} 个匹配笔记";
                HasActiveSearchViewOverride = true;
                RefreshVisibility();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await RunOnUiAsync(() => { KeywordStatusText = "已取消本次搜索"; }).ConfigureAwait(false);
        }
        finally
        {
            if (version == _keywordVersion)
            {
                await RunOnUiAsync(() => { IsSearching = false; }).ConfigureAwait(false);
            }
        }
    }

    private async Task RunSemanticSearchAsync(CancellationToken cancellationToken)
    {
        string query = SemanticQuery.Trim();
        _semanticCts?.Cancel();
        if (string.IsNullOrWhiteSpace(query))
        {
            return;
        }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _semanticCts = cts;
        long version = ++_semanticVersion;
        IsSearching = true;
        SemanticStatusText = "正在检索…";
        HasSemanticSearchSucceeded(false);

        bool finished = false;
        var progress = new DelegateProgress(message =>
        {
            if (!finished && version == _semanticVersion && !cts.IsCancellationRequested)
            {
                SemanticStatusText = message;
            }
        });

        try
        {
            ISemanticSearchService? semanticService = _semanticSearch ?? _semanticSearchFactory?.Invoke();
            if (semanticService == null)
            {
                SemanticStatusText = "本地向量模型尚未就绪，请稍后再试。";
                return;
            }

            AppSettings settings = _settingsStore?.Current ?? new AppSettings();
            double? threshold = settings.SimilarityThresholdEnabled ? settings.SimilarityThreshold : null;
            SemanticSearchResult result = await semanticService.SearchAsync(
                query, settings.TopK, threshold, null, cts.Token, progress).ConfigureAwait(false);

            if (version != _semanticVersion)
            {
                return;
            }

            await RunOnUiAsync(() =>
            {
                _lastEffectiveTopK = result.TopK;
                _lastThresholdEnabled = result.ThresholdEnabled;
                LowScoreToggleText = string.Format(SearchConstants.LowScoreTemplate, result.TopK);
                HasSemanticSearched = true;
                HasActiveSearchViewOverride = true;

                if (result.Status == SemanticSearchStatus.Canceled || cts.IsCancellationRequested)
                {
                    SemanticStatusText = "已取消本次搜索";
                    ShowSemanticEmptyState = false;
                    EmptyStateText = string.Empty;
                    return;
                }

                SemanticResults.Clear();
                SemanticLowScoreResults.Clear();
                SelectedSemanticResult = null;
                SelectedLowScoreResult = null;

                if (result.Status == SemanticSearchStatus.IndexFailed)
                {
                    _lastSemanticSearchSucceeded = false;
                    SemanticStatusText = result.ErrorMessage ?? SearchConstants.PartialIndexFailureMessage;
                    ShowSemanticEmptyState = false;
                    EmptyStateText = string.Empty;
                }
                else
                {
                    foreach (SearchResultItem item in result.MainResults)
                    {
                        SemanticResults.Add(new SemanticResultItemViewModel(item, OpenSemanticResultAsync));
                    }

                    foreach (SearchResultItem item in result.LowScoreResults)
                    {
                        SemanticLowScoreResults.Add(new SemanticResultItemViewModel(item, OpenSemanticResultAsync));
                    }

                    _lastSemanticSearchSucceeded = true;
                    ShowSemanticEmptyState = SemanticResults.Count == 0;
                    EmptyStateText = ShowSemanticEmptyState ? SearchConstants.NoAboveThresholdMessage : string.Empty;
                    SemanticStatusText = $"检索完成：主结果 {result.MainResults.Count} 条（未调用大模型）";
                }

                OnPropertyChanged(nameof(HasLowScoreResults));
                RefreshVisibility();
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (version == _semanticVersion)
            {
                await RunOnUiAsync(() =>
                {
                    SemanticStatusText = "已取消本次搜索";
                    ShowSemanticEmptyState = false;
                    EmptyStateText = string.Empty;
                }).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.Log(AppLogLevel.Error, "语义搜索失败", ex);
            await RunOnUiAsync(() => { SemanticStatusText = "语义搜索失败：" + ex.Message; }).ConfigureAwait(false);
        }
        finally
        {
            finished = true;
            if (version == _semanticVersion)
            {
                await RunOnUiAsync(() => { IsSearching = false; }).ConfigureAwait(false);
            }
        }
    }

    private async Task OpenKeywordResultAsync(KeywordResultItemViewModel item)
    {
        foreach (KeywordResultItemViewModel other in KeywordResults)
        {
            other.IsSelected = ReferenceEquals(other, item);
        }

        SelectedKeywordResult = item;
        if (_workspace == null)
        {
            return;
        }

        if (item.Model.ContentMatched)
        {
            NoteNavigationResult result = await _workspace.OpenNoteAndSelectAsync(
                item.Model.FilePath,
                item.Model.FirstMatchOffset,
                item.Model.MatchedText.Length,
                item.Model.MatchedText,
                item.Model.LineHint).ConfigureAwait(false);
            if (!result.Success)
            {
                KeywordStatusText = result.Message ?? "未能定位首个匹配正文。";
            }
        }
        else
        {
            await _workspace.OpenNoteAsync(item.Model.FilePath, ensureEditMode: true).ConfigureAwait(false);
        }
    }

    public Task OpenKeywordResultItemAsync(KeywordResultItemViewModel item) => OpenKeywordResultAsync(item);
    public Task OpenSemanticResultItemAsync(SemanticResultItemViewModel item) => OpenSemanticResultAsync(item);

    private async Task OpenSemanticResultAsync(SemanticResultItemViewModel item)
    {
        bool isLow = SemanticLowScoreResults.Contains(item);
        foreach (SemanticResultItemViewModel other in SemanticResults)
        {
            other.IsSelected = !isLow && ReferenceEquals(other, item);
        }

        foreach (SemanticResultItemViewModel other in SemanticLowScoreResults)
        {
            other.IsSelected = isLow && ReferenceEquals(other, item);
        }

        if (isLow)
        {
            SelectedLowScoreResult = item;
        }
        else
        {
            SelectedSemanticResult = item;
        }

        if (_workspace == null)
        {
            return;
        }

        SearchResultItem model = item.Model;
        NoteNavigationResult result = await _workspace.OpenNoteAndSelectAsync(
            model.NotePath, model.MergedStartOffset, model.Length, model.Text, model.LineHint).ConfigureAwait(false);
        if (!result.Success)
        {
            SemanticStatusText = result.Message ?? "未能定位目标片段，未选中正文。";
        }
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action, DispatcherPriority.Normal).GetTask();
    }

    private sealed class DelegateProgress : IProgress<string>
    {
        private readonly Action<string> _action;
        public DelegateProgress(Action<string> action) => _action = action;
        public void Report(string value)
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                _action(value);
            }
            else
            {
                Dispatcher.UIThread.Post(() => _action(value), DispatcherPriority.Normal);
            }
        }
    }
}
