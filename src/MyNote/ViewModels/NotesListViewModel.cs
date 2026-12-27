using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class MonthGroupViewModel : ViewModelBase
{
    public MonthGroupViewModel(string month, IEnumerable<NoteListItemViewModel> notes, Action<MonthGroupViewModel> onSelect)
    {
        Month = month;
        Notes = new ObservableCollection<NoteListItemViewModel>(notes);
        OnSelectRequested = onSelect;
    }

    public string Month { get; }

    public string HeaderText => $"{Month}";

    public string NoteCountText => Notes.Count.ToString();

    public ObservableCollection<NoteListItemViewModel> Notes { get; }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isExpanded = true;

    public string ExpandCollapseGlyph => IsExpanded ? "▾" : "▸";

    partial void OnIsExpandedChanged(bool value) => OnPropertyChanged(nameof(ExpandCollapseGlyph));

    public Action<MonthGroupViewModel> OnSelectRequested { get; }

    [RelayCommand]
    private void SelectMonth() => OnSelectRequested(this);

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;
}

public partial class NoteListItemViewModel : ViewModelBase
{
    public NoteListItemViewModel(NoteInfo info, Func<NoteListItemViewModel, Task> onOpen)
    {
        Info = info;
        RenameText = info.Title;
        OnOpenRequested = onOpen;
    }

    public NoteInfo Info { get; }

    public string FileName => Info.FileName;
    public string FilePath => Info.FilePath;
    public string Month => Info.Month;

    public string ModifiedTimeText
    {
        get
        {
            DateTime localTime = Info.LastWriteTimeUtc.LocalDateTime;
            return localTime.Date == DateTime.Today
                ? $"今天 {localTime:HH:mm}"
                : localTime.ToString("MM-dd HH:mm");
        }
    }

    [ObservableProperty]
    private bool _isSelected;

    [ObservableProperty]
    private bool _isRenaming;

    [ObservableProperty]
    private string _renameText = string.Empty;

    public Func<NoteListItemViewModel, Task> OnOpenRequested { get; }

    [RelayCommand]
    private Task OpenNoteAsync() => OnOpenRequested(this);
}

public partial class NotesListViewModel : ViewModelBase
{
    private readonly WorkspaceViewModel _workspace;
    private readonly NoteFileService? _noteFiles;
    private readonly INoteDialogService _dialogs;
    private readonly IAppLogger? _logger;
    private bool _isApplyingSelection;

    public NotesListViewModel(
        WorkspaceViewModel workspace,
        NoteFileService? noteFiles,
        INoteDialogService dialogs,
        IAppLogger? logger = null)
    {
        _workspace = workspace;
        _noteFiles = noteFiles;
        _dialogs = dialogs;
        _logger = logger;
    }

    public ObservableCollection<MonthGroupViewModel> MonthGroups { get; } = new();

    [ObservableProperty]
    private MonthGroupViewModel? _selectedMonthGroup;

    [ObservableProperty]
    private NoteListItemViewModel? _selectedNote;

    [ObservableProperty]
    private string _newNoteName = string.Empty;

    [ObservableProperty]
    private string _renameInput = string.Empty;

    [ObservableProperty]
    private bool _isNoteListContainerVisible = true;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    private bool _isNewNoteInputVisible;

    public string SelectedMonthDisplay => SelectedMonthGroup == null
        ? $"新建默认月份：当前月份（{DateTime.Now:yyyy-MM}）"
        : $"目标月份：{SelectedMonthGroup.Month}";

    [RelayCommand]
    private Task RefreshNotesAsync() => RefreshAsync();

    public async Task RefreshAsync(string? preferredSelectedMonth = null, string? preferredNotePath = null, CancellationToken cancellationToken = default)
    {
        if (_noteFiles == null)
        {
            return;
        }

        string? monthToRestore = preferredSelectedMonth ?? SelectedMonthGroup?.Month;
        string? notePathToRestore = preferredNotePath ?? SelectedNote?.FilePath;

        IsRefreshing = true;
        try
        {
            IReadOnlyList<NoteMonthGroupData> groups = await _noteFiles.ScanAsync(cancellationToken).ConfigureAwait(false);
            await RunOnUiAsync(() =>
            {
                MonthGroups.Clear();
                foreach (NoteMonthGroupData group in groups)
                {
                    var groupVm = new MonthGroupViewModel(
                        group.Month,
                        group.Notes.Select(n => new NoteListItemViewModel(n, OpenItemAsync)),
                        SelectMonthGroup);
                    MonthGroups.Add(groupVm);
                }

                _isApplyingSelection = true;
                try
                {
                    foreach (MonthGroupViewModel g in MonthGroups)
                    {
                        g.IsSelected = monthToRestore != null
                            && string.Equals(g.Month, monthToRestore, StringComparison.Ordinal);
                    }

                    SelectedMonthGroup = MonthGroups.FirstOrDefault(g => g.IsSelected);
                    NoteListItemViewModel? foundNote = null;
                    if (notePathToRestore != null)
                    {
                        foundNote = MonthGroups.SelectMany(g => g.Notes)
                            .FirstOrDefault(n => NotePathUtility.IsPathEqual(n.FilePath, notePathToRestore));
                    }

                    foreach (NoteListItemViewModel n in MonthGroups.SelectMany(g => g.Notes))
                    {
                        n.IsSelected = foundNote != null && ReferenceEquals(n, foundNote);
                    }

                    SelectedNote = foundNote;
                    if (foundNote != null)
                    {
                        ApplyMonthSelectionInternal(foundNote.Month);
                    }
                }
                finally
                {
                    _isApplyingSelection = false;
                }

                OnPropertyChanged(nameof(SelectedMonthDisplay));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger?.Log(AppLogLevel.Error, "扫描笔记目录失败", ex);
            _workspace.ReportExternalStatus("扫描笔记目录失败：" + ex.Message);
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    public void SelectMonthGroup(MonthGroupViewModel? group)
    {
        if (group == null)
        {
            SelectedMonthGroup = null;
            OnPropertyChanged(nameof(SelectedMonthDisplay));
            return;
        }

        foreach (MonthGroupViewModel item in MonthGroups)
        {
            item.IsSelected = ReferenceEquals(item, group);
        }

        SelectedMonthGroup = group;
        OnPropertyChanged(nameof(SelectedMonthDisplay));
    }

    public void SelectMonthByName(string month)
    {
        MonthGroupViewModel? group = MonthGroups.FirstOrDefault(g => string.Equals(g.Month, month, StringComparison.Ordinal));
        SelectMonthGroup(group);
    }

    public async Task OpenItemAsync(NoteListItemViewModel item)
    {
        SelectItem(item);
        await _workspace.OpenNoteAsync(item.FilePath, ensureEditMode: true);
    }

    public void SelectItem(NoteListItemViewModel? item)
    {
        foreach (NoteListItemViewModel note in MonthGroups.SelectMany(g => g.Notes))
        {
            note.IsSelected = item != null && ReferenceEquals(note, item);
        }

        SelectedNote = item;
        if (item != null)
        {
            ApplyMonthSelectionInternal(item.Month);
        }
    }

    private void ApplyMonthSelectionInternal(string month)
    {
        foreach (MonthGroupViewModel g in MonthGroups)
        {
            g.IsSelected = string.Equals(g.Month, month, StringComparison.Ordinal);
        }

        SelectedMonthGroup = MonthGroups.FirstOrDefault(g => string.Equals(g.Month, month, StringComparison.Ordinal));
        OnPropertyChanged(nameof(SelectedMonthDisplay));
    }

    [RelayCommand]
    private void BeginNewNote()
    {
        CancelRename();
        IsNewNoteInputVisible = true;
    }

    [RelayCommand]
    private void CancelNewNote()
    {
        NewNoteName = string.Empty;
        IsNewNoteInputVisible = false;
    }

    public void BeginRename(NoteListItemViewModel item)
    {
        IsNewNoteInputVisible = false;
        foreach (NoteListItemViewModel note in MonthGroups.SelectMany(g => g.Notes))
        {
            note.IsRenaming = ReferenceEquals(note, item);
        }

        SelectItem(item);
        item.RenameText = item.Info.Title;
        RenameInput = item.RenameText;
        item.IsRenaming = true;
    }

    public void CancelRename()
    {
        foreach (NoteListItemViewModel note in MonthGroups.SelectMany(g => g.Notes))
        {
            note.IsRenaming = false;
        }
    }

    [RelayCommand]
    public async Task<bool> CreateNewNoteAsync()
    {
        if (_noteFiles == null)
        {
            return false;
        }

        string? targetMonth = SelectedMonthGroup?.Month;
        try
        {
            NoteInfo created = await _noteFiles.CreateAsync(targetMonth, NewNoteName);
            string selectedMonth = created.Month;
            NewNoteName = string.Empty;
            IsNewNoteInputVisible = false;
            await RefreshAsync(selectedMonth, created.FilePath);
            await _workspace.OpenNoteAsync(created.FilePath);
            _workspace.ReportExternalStatus($"已新建并打开「{created.FileName}」（{created.Month}）");
            return true;
        }
        catch (NoteOperationException ex)
        {
            await _dialogs.ShowMessageAsync("新建笔记失败", ex.Message);
            _workspace.ReportExternalStatus("新建失败：" + ex.Message);
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            await _dialogs.ShowMessageAsync("新建笔记失败", ex.Message);
            _workspace.ReportExternalStatus("新建失败：" + ex.Message);
            return false;
        }
    }

    [RelayCommand]
    public async Task<bool> RenameSelectedNoteAsync()
    {
        if (SelectedNote == null)
        {
            await _dialogs.ShowMessageAsync("重命名提示", "请先在左侧列表选择要重命名的笔记。");
            return false;
        }

        bool renamed = await _workspace.RenameNoteAsync(SelectedNote.FilePath, RenameInput);
        if (renamed)
        {
            CancelRename();
        }

        return renamed;
    }

    public async Task<bool> RenameItemAsync(NoteListItemViewModel item)
    {
        SelectItem(item);
        RenameInput = item.RenameText;
        return await RenameSelectedNoteAsync();
    }

    [RelayCommand]
    public async Task<bool> DeleteSelectedNoteAsync()
    {
        if (SelectedNote == null)
        {
            await _dialogs.ShowMessageAsync("删除提示", "请先在左侧列表选择要删除的笔记。");
            return false;
        }

        return await _workspace.DeleteNoteAsync(SelectedNote.FilePath);
    }

    partial void OnSelectedNoteChanged(NoteListItemViewModel? value)
    {
        if (!_isApplyingSelection)
        {
            RenameInput = value?.Info.Title ?? string.Empty;
        }
        else if (value != null)
        {
            RenameInput = value.Info.Title;
        }

        OnPropertyChanged(nameof(SelectedMonthDisplay));
    }

    partial void OnSelectedMonthGroupChanged(MonthGroupViewModel? value)
    {
        if (!_isApplyingSelection)
        {
            foreach (MonthGroupViewModel g in MonthGroups)
            {
                g.IsSelected = value != null && ReferenceEquals(g, value);
            }
        }

        OnPropertyChanged(nameof(SelectedMonthDisplay));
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
}
