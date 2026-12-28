using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Models;

namespace MyNote.ViewModels;

public partial class ReviewIssueItemViewModel : ViewModelBase
{
    private readonly ReviewIssueVersion _version;
    private readonly ExpansionChatViewModel _owner;
    private readonly bool _showDecisionButtons;

    public ReviewIssueItemViewModel(
        ReviewIssueRecord issue,
        ReviewIssueVersion version,
        ExpansionChatViewModel owner,
        bool showDecisionButtons,
        bool showOpenDetailButton)
    {
        Issue = issue;
        _version = version;
        _owner = owner;
        _showDecisionButtons = showDecisionButtons;
        ShowOpenDetailButton = showOpenDetailButton;
        AutomationId = "ReviewIssueCard_" + Sanitize(issue.Id);
        _customFeedback = issue.PendingFeedback ?? string.Empty;
        HistoryLines = new ObservableCollection<string>(BuildHistoryLines(issue));
    }

    public ReviewIssueRecord Issue { get; }
    public string Id => Issue.Id;
    public string AutomationId { get; }
    public string CategoryText => CategoryLabel(_version.Category);
    public string SeverityText => SeverityLabel(_version.Severity);
    public string CertaintyText => CertaintyLabel(_version.Certainty);
    public string StatusText => StatusLabel(Issue.Status);
    public string StatusBadgeText => $"状态：{StatusText}";
    public string Section => _version.Section ?? string.Empty;
    public bool HasSection => !string.IsNullOrWhiteSpace(Section);
    public string Quote => _version.Quote;
    public string Problem => _version.Problem;
    public string Suggestion => _version.Suggestion;
    public int VersionNumber => _version.VersionNumber;
    public int Round => _version.Round;
    public string VersionLabel => $"第 {Round} 轮 · 版本 {VersionNumber}";
    public bool ShowOpenDetailButton { get; }
    public bool ShowDecisionButtons => _showDecisionButtons;
    public string OpenDetailButtonText => IsUnresolved ? "详情与更多操作" : "查看详情 / 调整决策";

    public bool IsUnresolved => ReviewIssueStatuses.IsUnresolved(Issue.Status);
    public bool CanUseDecisionButtons => _showDecisionButtons && IsUnresolved && !_owner.ReviewState.IsEnded && !_owner.IsGenerating;
    public bool CanChangeDecision => ShowOpenDetailButton && !_owner.ReviewState.IsEnded && !_owner.IsGenerating;
    public bool CanOpenDetail => ShowOpenDetailButton && !_owner.IsGenerating;

    [ObservableProperty]
    private string _customFeedback = string.Empty;

    [ObservableProperty]
    private bool _isHistoryExpanded;

    public ObservableCollection<string> HistoryLines { get; }
    public bool HasHistory => HistoryLines.Count > 0;
    public string HistoryToggleText => IsHistoryExpanded ? "收起多轮记录" : $"展开多轮记录（{HistoryLines.Count}）";

    partial void OnIsHistoryExpandedChanged(bool value)
    {
        OnPropertyChanged(nameof(HistoryToggleText));
    }

    [RelayCommand(CanExecute = nameof(CanUseDecisionButtons))]
    private Task AcceptAsync() => _owner.DecideReviewIssueAsync(Id, true);

    [RelayCommand(CanExecute = nameof(CanUseDecisionButtons))]
    private Task RejectAsync() => _owner.DecideReviewIssueAsync(Id, false);

    [RelayCommand]
    private async Task SubmitFeedbackAsync()
    {
        if (string.IsNullOrWhiteSpace(CustomFeedback))
        {
            _owner.NoticeText = "请先输入自定义回复内容。";
            return;
        }

        bool sent = await _owner.SubmitReviewIssueFeedbackAsync(Id, CustomFeedback, reopenDecided: false);
        if (sent)
        {
            CustomFeedback = string.Empty;
        }
    }

    [RelayCommand]
    private void StageFeedback()
    {
        if (string.IsNullOrWhiteSpace(CustomFeedback))
        {
            _owner.NoticeText = "请先输入自定义回复内容。";
            return;
        }

        _owner.StageReviewIssueFeedback(Id, CustomFeedback);
    }

    [RelayCommand]
    private void OpenDetail() => _owner.OpenReviewIssueDetail(Id);

    [RelayCommand]
    private void ToggleHistory() => IsHistoryExpanded = !IsHistoryExpanded;

    public void NotifyCanInteractChanged()
    {
        OnPropertyChanged(nameof(CanUseDecisionButtons));
        OnPropertyChanged(nameof(CanChangeDecision));
        OnPropertyChanged(nameof(CanOpenDetail));
        AcceptCommand.NotifyCanExecuteChanged();
        RejectCommand.NotifyCanExecuteChanged();
        SubmitFeedbackCommand.NotifyCanExecuteChanged();
        StageFeedbackCommand.NotifyCanExecuteChanged();
    }

    public static string CategoryLabel(string category) => category switch
    {
        "logic" => "逻辑",
        "fact" => "事实",
        "structure" => "结构",
        _ => category
    };

    public static string SeverityLabel(string severity) => severity switch
    {
        "high" => "高",
        "medium" => "中",
        "low" => "低",
        _ => severity
    };

    public static string CertaintyLabel(string certainty) => certainty switch
    {
        "confirmed" => "明确",
        "needs_verification" => "待核实",
        _ => certainty
    };

    public static string StatusLabel(string status) => status switch
    {
        ReviewIssueStatuses.Pending => "待决定",
        ReviewIssueStatuses.Negotiating => "协商中",
        ReviewIssueStatuses.Accepted => "同意（将应用）",
        ReviewIssueStatuses.Rejected => "不同意（不应用）",
        ReviewIssueStatuses.Skipped => "已结束跳过（不应用）",
        _ => status
    };

    private static List<string> BuildHistoryLines(ReviewIssueRecord issue)
    {
        var lines = new List<string>();
        foreach (ReviewIssueHistoryEntry entry in issue.History.OrderBy(h => h.CreatedAt))
        {
            string label = entry.Kind switch
            {
                "version" => $"AI 意见 v{entry.VersionNumber}",
                "user_feedback" => "我的反馈",
                "decision" => "我的决定",
                _ => "记录"
            };
            lines.Add($"[第 {entry.Round} 轮 · {label}] {entry.Content}");
        }
        return lines;
    }

    private static string Sanitize(string raw)
        => new string(raw.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
}

public partial class ReviewRoundCardViewModel : ViewModelBase
{
    public ReviewRoundCardViewModel(int round, IEnumerable<ReviewIssueItemViewModel> issues, bool isEmptyResult)
    {
        Round = round;
        Issues = new ObservableCollection<ReviewIssueItemViewModel>(issues);
        IsEmptyResult = isEmptyResult;
        SummaryText = Issues.Count == 0
            ? "本轮未发现问题，材料未发现需要修改的审计项。"
            : $"本轮共 {Issues.Count} 项意见，请逐项选择同意、不同意或填写自定义回复。";
    }

    public int Round { get; }
    public string Title => $"第 {Round} 轮 AI 审计结果";
    public string SummaryText { get; }
    public bool IsEmptyResult { get; }
    public bool HasIssues => Issues.Count > 0;
    public ObservableCollection<ReviewIssueItemViewModel> Issues { get; }
    public string AutomationId => $"ReviewRoundCard_{Round}";

    public void NotifyCanInteractChanged()
    {
        foreach (ReviewIssueItemViewModel item in Issues)
        {
            item.NotifyCanInteractChanged();
        }
    }
}
