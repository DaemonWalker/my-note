using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class ExpansionChatViewModel
{
    public const string ReviewFirstRoundNoIssuesNotice = "本轮审计未发现问题，已进入汇总页。";
    private bool _syncingReviewDraft;
    private string? _loadedDetailDraftIssueId;

    [ObservableProperty]
    private bool _isApplyingReview;

    [ObservableProperty]
    private string _reviewDetailDraft = string.Empty;

    public ObservableCollection<ReviewIssueItemViewModel> ReviewAcceptedItems { get; } = new();
    public ObservableCollection<ReviewIssueItemViewModel> ReviewRejectedItems { get; } = new();
    public ObservableCollection<string> ReviewDetailHistory { get; } = new();
    public ObservableCollection<ApplyReceiptViewModel> ReviewApplyReceipts { get; } = new();

    public AiReviewState ReviewState => Session.ReviewState ??= new AiReviewState();
    public bool IsReviewMode => ExpansionModes.IsReview(Session.ExpansionMode);
    public string CurrentReviewView => ReviewState.CurrentView;
    public bool IsReviewSummaryView => IsReviewMode && ReviewState.CurrentView == ReviewViewKinds.Summary;
    public bool IsReviewDetailView => IsReviewMode && ReviewState.CurrentView == ReviewViewKinds.Detail;
    public bool ShowExpansionMessagesList => !IsReviewMode || ReviewState.CurrentView == ReviewViewKinds.Chat;
    public bool ShowReapplyModeButton => HasHistory && !IsReviewMode;
    public bool CanOpenReviewSummary => !ReviewState.Issues.Any(i => ReviewIssueStatuses.IsUnresolved(i.Status));
    public bool HasUnresolvedReviewIssues => ReviewState.Issues.Any(i => ReviewIssueStatuses.IsUnresolved(i.Status));
    public int AcceptedReviewCount => ReviewState.Issues.Count(i => i.Status == ReviewIssueStatuses.Accepted);
    public int RejectedReviewCount => ReviewState.Issues.Count(i => i.Status == ReviewIssueStatuses.Rejected);
    public int SkippedReviewCount => ReviewState.Issues.Count(i => i.Status == ReviewIssueStatuses.Skipped);
    public bool HasReviewIssues => ReviewState.Issues.Count > 0;
    public bool ReviewSummaryIsEmpty => ReviewState.Issues.Count == 0;
    public string AcceptedSectionTitle => $"将应用（{AcceptedReviewCount}）";
    public string RejectedSectionTitle => $"不应用（{ReviewRejectedItems.Count}）";
    public string ApplyReviewButtonText => $"应用 {AcceptedReviewCount} 项修改";
    public string ReviewDetailBackButtonText => HasUnresolvedReviewIssues ? "返回对话处理" : "返回汇总";
    public string ReviewInputPlaceholderText => IsReviewMode
        ? "输入审计补充说明、同意/不同意或自定义反馈…"
        : "输入扩写要求或追问内容";
    public string ReviewBannerSummaryText
    {
        get
        {
            if (!IsReviewMode) return string.Empty;
            if (ReviewState.IsEnded) return $"审计已结束 · 已同意 {AcceptedReviewCount} 项 · 不应用 {RejectedReviewCount + SkippedReviewCount} 项";
            if (ReviewState.Issues.Count == 0) return ReviewState.CurrentRound > 0 ? "本轮审计未发现问题" : "AI 审计：逐项确认问题与修改建议";
            return $"审计共 {ReviewState.Issues.Count} 项 · 待处理 {ReviewState.Issues.Count(i => ReviewIssueStatuses.IsUnresolved(i.Status))} 项 · 同意 {AcceptedReviewCount} 项";
        }
    }

    public string DetailQuoteText { get; private set; } = string.Empty;
    public string DetailSectionText { get; private set; } = string.Empty;
    public string DetailProblemText { get; private set; } = string.Empty;
    public string DetailSuggestionText { get; private set; } = string.Empty;
    public string DetailStatusText { get; private set; } = string.Empty;
    public string DetailMetaText { get; private set; } = string.Empty;
    public string DetailSourceSnapshotText => Session.SourceTextSnapshot ?? string.Empty;
    public string ReviewLastApplySummaryText => ReviewState.LastApplySummary;
    public bool HasReviewApplySummary => !string.IsNullOrWhiteSpace(ReviewLastApplySummaryText);
    public bool HasReviewApplyReceipts => ReviewApplyReceipts.Count > 0;
    public bool CanEditDetailDecision => IsReviewMode && !ReviewState.IsEnded && !IsGenerating;
    public bool CanSubmitDetailFeedback => CanEditDetailDecision && !string.IsNullOrWhiteSpace(ReviewDetailDraft);
    public int StagedReviewFeedbackCount => ReviewState.Issues.Count(i => !string.IsNullOrWhiteSpace(i.PendingFeedback) && ReviewIssueStatuses.IsUnresolved(i.Status));
    public bool HasStagedReviewFeedback => StagedReviewFeedbackCount > 0;
    public string SendStagedFeedbackButtonText => $"发送本轮协商（{StagedReviewFeedbackCount} 条反馈）";
    public bool CanEndReview => IsReviewMode && !ReviewState.IsEnded && !IsGenerating;
    public bool CanApplyReview => IsReviewMode
        && !IsGenerating
        && !IsApplyingReview
        && !HasUnresolvedReviewIssues
        && AcceptedReviewCount > 0
        && Session.HasSourceSelection;

    private ReviewIssueRecord? SelectedReviewIssueRecord
        => ReviewState.SelectedIssueId == null
            ? null
            : ReviewState.Issues.FirstOrDefault(i => i.Id == ReviewState.SelectedIssueId);

    partial void OnIsApplyingReviewChanged(bool value) => NotifyReviewUiProperties();

    partial void OnReviewDetailDraftChanged(string value)
    {
        if (_syncingReviewDraft) return;
        if (SelectedReviewIssueRecord is { } issue)
        {
            issue.DetailDraft = value;
        }
        OnPropertyChanged(nameof(CanSubmitDetailFeedback));
        SubmitReviewDetailDraftCommand.NotifyCanExecuteChanged();
        if (IsReviewMode && !LoadingState)
        {
            _ = PersistSessionAsync();
        }
    }

    protected override void OnInputPromptChangedCore(string value)
    {
        if (!IsReviewMode || LoadingState || _syncingReviewDraft) return;
        ReviewState.InputDraft = value;
        _ = PersistSessionAsync();
    }

    private static Task<T> RunReviewOnUiAsync<T>(Func<Task<T>> action)
        => Dispatcher.UIThread.CheckAccess()
            ? action()
            : Dispatcher.UIThread.InvokeAsync(action);

    private static Task RunReviewOnUiAsync(Func<Task> action)
        => Dispatcher.UIThread.CheckAccess()
            ? action()
            : Dispatcher.UIThread.InvokeAsync(action);

    private void SetReviewDetailDraftSilently(string value, string? issueId)
    {
        _loadedDetailDraftIssueId = issueId;
        _syncingReviewDraft = true;
        try
        {
            ReviewDetailDraft = value;
        }
        finally
        {
            _syncingReviewDraft = false;
        }
    }

    private void ResetReviewDraftBindingSilently()
        => SetReviewDetailDraftSilently(string.Empty, null);

    public static bool TryParseReviewDecision(string? text, out bool accepted)
    {
        accepted = false;
        string value = (text ?? string.Empty).Trim();
        if (value.Length == 0) return false;
        if (Regex.IsMatch(value, @"^(全部|所有|全部问题)?\s*(同意|接受|采纳)(了|这个方案|该方案|此方案)?\s*[。！!.,，\s]*$")
            || Regex.IsMatch(value, @"^(就)?按(这个|此|建议)(改|修改)\s*[。！!.,，\s]*$"))
        {
            accepted = true;
            return true;
        }

        if (Regex.IsMatch(value, @"^(全部|所有)?\s*(不同意|不接受|不采纳|拒绝)(了|这个方案|该方案|此方案)?\s*[。！!.,，\s]*$"))
        {
            accepted = false;
            return true;
        }

        return false;
    }

    private void InitializeReviewModeOnUi()
    {
        ReviewState.IsActive = IsReviewMode;
        ReviewState.Normalize();
        SetReviewDetailDraftSilently(SelectedReviewIssueRecord?.DetailDraft ?? string.Empty, ReviewState.SelectedIssueId);
        _syncingReviewDraft = true;
        try
        {
            InputPrompt = IsReviewMode ? ReviewState.InputDraft : InputPrompt;
        }
        finally
        {
            _syncingReviewDraft = false;
        }
    }

    private void RefreshReviewUiOnUi()
    {
        ReviewAcceptedItems.Clear();
        foreach (ReviewIssueRecord issue in ReviewState.Issues.Where(i => i.Status == ReviewIssueStatuses.Accepted))
        {
            ReviewAcceptedItems.Add(new ReviewIssueItemViewModel(issue, issue.CurrentVersion, this, false, true));
        }

        List<ReviewIssueRecord> nonApplied = ReviewState.Issues
            .Where(i => i.Status is ReviewIssueStatuses.Rejected or ReviewIssueStatuses.Skipped)
            .ToList();
        ReviewRejectedItems.Clear();
        foreach (ReviewIssueRecord issue in nonApplied)
        {
            ReviewRejectedItems.Add(new ReviewIssueItemViewModel(issue, issue.CurrentVersion, this, false, true));
        }

        ReviewIssueRecord? detail = SelectedReviewIssueRecord;
        if (detail != null)
        {
            if (!string.Equals(_loadedDetailDraftIssueId, detail.Id, StringComparison.Ordinal))
            {
                SetReviewDetailDraftSilently(detail.DetailDraft, detail.Id);
            }

            ReviewIssueVersion current = detail.CurrentVersion;
            DetailQuoteText = current.Quote;
            DetailSectionText = current.Section ?? string.Empty;
            DetailProblemText = current.Problem;
            DetailSuggestionText = current.Suggestion;
            DetailStatusText = ReviewIssueItemViewModel.StatusLabel(detail.Status);
            DetailMetaText = $"{ReviewIssueItemViewModel.CategoryLabel(current.Category)} · 严重度 {ReviewIssueItemViewModel.SeverityLabel(current.Severity)} · {ReviewIssueItemViewModel.CertaintyLabel(current.Certainty)} · 版本 {current.VersionNumber}（第 {current.Round} 轮）";
            ReviewDetailHistory.Clear();
            foreach (ReviewIssueHistoryEntry entry in detail.History)
            {
                string label = entry.Kind switch
                {
                    "version" => $"AI 意见 v{entry.VersionNumber}",
                    "user_feedback" => "我的回复",
                    "decision" => "我的决定",
                    _ => "记录"
                };
                ReviewDetailHistory.Add($"第 {entry.Round} 轮 · {label}：{entry.Content}");
            }
        }

        ReviewApplyReceipts.Clear();
        foreach (ApplyReceiptViewModel receipt in Messages.SelectMany(m => m.ApplyReceipts))
        {
            ReviewApplyReceipts.Add(receipt);
        }

        NotifyReviewUiProperties();
    }

    private void NotifyReviewUiProperties()
    {
        OnPropertyChanged(nameof(IsReviewMode));
        OnPropertyChanged(nameof(CurrentReviewView));
        OnPropertyChanged(nameof(IsReviewSummaryView));
        OnPropertyChanged(nameof(IsReviewDetailView));
        OnPropertyChanged(nameof(ShowExpansionMessagesList));
        OnPropertyChanged(nameof(ShowReapplyModeButton));
        OnPropertyChanged(nameof(CanSwitchMode));
        OnPropertyChanged(nameof(ShowSendExpansionButton));
        OnPropertyChanged(nameof(CanOpenReviewSummary));
        OnPropertyChanged(nameof(HasUnresolvedReviewIssues));
        OnPropertyChanged(nameof(AcceptedReviewCount));
        OnPropertyChanged(nameof(RejectedReviewCount));
        OnPropertyChanged(nameof(SkippedReviewCount));
        OnPropertyChanged(nameof(HasReviewIssues));
        OnPropertyChanged(nameof(ReviewSummaryIsEmpty));
        OnPropertyChanged(nameof(AcceptedSectionTitle));
        OnPropertyChanged(nameof(RejectedSectionTitle));
        OnPropertyChanged(nameof(ApplyReviewButtonText));
        OnPropertyChanged(nameof(ReviewDetailBackButtonText));
        OnPropertyChanged(nameof(ReviewInputPlaceholderText));
        OnPropertyChanged(nameof(ReviewBannerSummaryText));
        OnPropertyChanged(nameof(DetailQuoteText));
        OnPropertyChanged(nameof(DetailSectionText));
        OnPropertyChanged(nameof(DetailProblemText));
        OnPropertyChanged(nameof(DetailSuggestionText));
        OnPropertyChanged(nameof(DetailStatusText));
        OnPropertyChanged(nameof(DetailMetaText));
        OnPropertyChanged(nameof(DetailSourceSnapshotText));
        OnPropertyChanged(nameof(ReviewLastApplySummaryText));
        OnPropertyChanged(nameof(HasReviewApplySummary));
        OnPropertyChanged(nameof(HasReviewApplyReceipts));
        OnPropertyChanged(nameof(StagedReviewFeedbackCount));
        OnPropertyChanged(nameof(HasStagedReviewFeedback));
        OnPropertyChanged(nameof(SendStagedFeedbackButtonText));
        OnPropertyChanged(nameof(CanEditDetailDecision));
        OnPropertyChanged(nameof(CanSubmitDetailFeedback));
        OnPropertyChanged(nameof(CanEndReview));
        OnPropertyChanged(nameof(CanApplyReview));
        EndReviewCommand.NotifyCanExecuteChanged();
        ApplyAcceptedReviewCommand.NotifyCanExecuteChanged();
        SendStagedReviewFeedbackCommand.NotifyCanExecuteChanged();
        SubmitReviewDetailDraftCommand.NotifyCanExecuteChanged();
        DetailAcceptReviewIssueCommand.NotifyCanExecuteChanged();
        DetailRejectReviewIssueCommand.NotifyCanExecuteChanged();
        foreach (ChatMessageItemViewModel item in Messages)
        {
            item.NotifyActionState();
        }
    }

    public async Task<bool> StartFromEditorAsync(
        string mode,
        string quotedText,
        string? sourceNoteRelativePath,
        int startOffset,
        int endOffset,
        string? prompt = null)
        => await RunReviewOnUiAsync(() => StartFromEditorOnUiAsync(mode, quotedText, sourceNoteRelativePath, startOffset, endOffset, prompt));

    private async Task<bool> StartFromEditorOnUiAsync(
        string mode,
        string quotedText,
        string? sourceNoteRelativePath,
        int startOffset,
        int endOffset,
        string? prompt)
    {
        if (IsGenerating || IsApplyingReview)
        {
            NoticeText = "正在生成回复，请先点击“停止生成”再发起新的 AI 辅助任务。";
            return false;
        }
        if (string.IsNullOrWhiteSpace(quotedText))
        {
            NoticeText = "当前笔记内容为空，无法发起 AI 扩写或 AI 审计。";
            return false;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null) return false;

        string normalized = ExpansionModes.IsReview(mode) ? ExpansionModes.Review : ExpansionModes.Auto;
        bool sessionStarted = false;
        bool gateAcquired = await StartExclusiveTurnAsync(async token =>
        {
            if (!await ArchiveCurrentSessionAsync())
            {
                return;
            }

            LoadingState = true;
            try
            {
                Session = new ChatSessionData
                {
                    SessionId = SessionId,
                    ExpansionMode = normalized,
                    ReferenceNotesEnabled = ReferenceNotesEnabled,
                    SourceNoteRelativePath = sourceNoteRelativePath,
                    SourceStartOffset = startOffset,
                    SourceEndOffset = endOffset,
                    SourceTextSnapshot = quotedText,
                    InitialKnowledgeText = quotedText,
                    ReviewState = new AiReviewState { IsActive = normalized == ExpansionModes.Review }
                };
                ResetReviewDraftBindingSilently();
                ReferenceNotesEnabled = true;
                SyncModeFromSessionOnUi();
                InputPrompt = string.Empty;
                ClearDraftQuoteState();
                ErrorText = string.Empty;
                RerunNoticeText = string.Empty;
                NoticeText = string.Empty;
                _deferredToolResultsByCallId.Clear();

                var first = new ChatMessageData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SessionId = SessionId,
                    Role = ChatRoles.User,
                    QuotedText = quotedText,
                    Content = normalized == ExpansionModes.Review
                        ? (string.IsNullOrWhiteSpace(prompt) ? ChatPromptBuilder.DefaultReviewInstruction : prompt.Trim())
                        : (prompt?.Trim() ?? string.Empty),
                    HasSourceSelection = true,
                    SourceNoteRelativePath = sourceNoteRelativePath,
                    SourceStartOffset = startOffset,
                    SourceEndOffset = endOffset,
                    SourceTextSnapshot = quotedText,
                    Sequence = NextSequence(),
                    CreatedAt = DateTimeOffset.UtcNow
                };
                Session.InitialPrompt = first.Content;
                RebuildMessageItemsOnUi();
                await AddUserMessageOnUiAsync(first);
                LoadingState = false;
                await PersistSessionAsync();
                sessionStarted = true;
            }
            finally
            {
                LoadingState = false;
            }

            if (normalized == ExpansionModes.Review)
            {
                await RunReviewFirstTurnCoreAsync(profile, token);
            }
            else
            {
                await RunExpansionFirstTurnAsync(profile, Session.Messages.First(m => m.IsUser), token);
            }
        });

        return gateAcquired && sessionStarted;
    }

    private async Task SendReviewAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await RunReviewOnUiAsync(SendReviewAsync);
            return;
        }
        if (IsGenerating) return;

        bool hasHistory = Messages.Count > 0 || Session.Messages.Any(m => m.IsUser);
        bool hasCard = HasDraftQuoteCard && !string.IsNullOrWhiteSpace(DraftQuotedText);
        string promptText = InputPrompt ?? string.Empty;
        bool hasPrompt = !string.IsNullOrWhiteSpace(promptText);

        if (!hasHistory && !hasCard && !hasPrompt)
        {
            NoticeText = "请先输入需要审计的内容，或在编辑器右键选择 AI 审计。";
            return;
        }
        if (hasHistory && !hasPrompt)
        {
            NoticeText = "请输入反馈内容，或点击问题卡片上的同意/不同意按钮。";
            return;
        }

        bool isLocalDecision = hasHistory
            && ReviewState.CurrentRound > 0
            && TryParseReviewDecision(promptText, out _);
        ModelProfile? profile = null;
        if (!isLocalDecision)
        {
            profile = GetValidatedActiveProfile();
            if (profile == null) return;
        }

        string? firstDraftQuotedText = DraftQuotedText;
        string? firstDraftSnapshot = DraftSourceTextSnapshot;
        string? firstDraftPath = DraftSourceNoteRelativePath;
        int firstDraftStart = DraftSourceStartOffset;
        int firstDraftEnd = DraftSourceEndOffset;

        bool started = await StartExclusiveTurnAsync(async token =>
        {
            ErrorText = string.Empty;
            NoticeText = string.Empty;
            RerunNoticeText = string.Empty;

            if (!hasHistory)
            {
                var first = new ChatMessageData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SessionId = SessionId,
                    Role = ChatRoles.User,
                    Sequence = NextSequence(),
                    CreatedAt = DateTimeOffset.UtcNow
                };
                ReviewState.IsActive = true;
                ReviewState.CurrentView = ReviewViewKinds.Chat;
                if (hasCard)
                {
                    first.QuotedText = firstDraftQuotedText;
                    first.Content = hasPrompt ? promptText : ChatPromptBuilder.DefaultReviewInstruction;
                    first.HasSourceSelection = true;
                    first.SourceNoteRelativePath = firstDraftPath;
                    first.SourceStartOffset = firstDraftStart;
                    first.SourceEndOffset = firstDraftEnd;
                    first.SourceTextSnapshot = firstDraftSnapshot ?? firstDraftQuotedText;
                    Session.InitialKnowledgeText = firstDraftQuotedText!;
                    Session.InitialPrompt = first.Content;
                    Session.SourceNoteRelativePath = first.SourceNoteRelativePath;
                    Session.SourceStartOffset = first.SourceStartOffset;
                    Session.SourceEndOffset = first.SourceEndOffset;
                    Session.SourceTextSnapshot = first.SourceTextSnapshot;
                }
                else
                {
                    first.Content = promptText;
                    first.QuotedText = null;
                    first.HasSourceSelection = false;
                    Session.InitialKnowledgeText = promptText;
                    Session.InitialPrompt = string.Empty;
                    Session.SourceNoteRelativePath = null;
                    Session.SourceStartOffset = null;
                    Session.SourceEndOffset = null;
                    Session.SourceTextSnapshot = null;
                }

                InputPrompt = string.Empty;
                ClearDraftQuoteState();
                await AddUserMessageOnUiAsync(first);
                await PersistSessionAsync();
                await RunReviewFirstTurnCoreAsync(profile!, token);
                return;
            }

            List<string> currentNegotiatingIds = ReviewState.Issues
                .Where(i => i.Status == ReviewIssueStatuses.Negotiating)
                .Select(i => i.Id)
                .ToList();
            List<string> currentPendingIds = ReviewState.Issues
                .Where(i => i.Status == ReviewIssueStatuses.Pending)
                .Select(i => i.Id)
                .ToList();

            if (isLocalDecision)
            {
                List<string> decisionTargets = currentNegotiatingIds.Count > 0 ? currentNegotiatingIds : currentPendingIds;
                if (decisionTargets.Count == 0)
                {
                    NoticeText = "当前没有待决定的问题，可在详情页查看或调整。";
                    return;
                }
                InputPrompt = string.Empty;
                await ApplyDecisionsCoreAsync(decisionTargets, TryParseReviewDecision(promptText, out bool accept) && accept, promptText.Trim(), false, insideExclusive: true);
                return;
            }

            if (ReviewState.CurrentRound == 0)
            {
                var retryMessage = new ChatMessageData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SessionId = SessionId,
                    Role = ChatRoles.User,
                    Content = promptText,
                    Sequence = NextSequence(),
                    CreatedAt = DateTimeOffset.UtcNow
                };
                InputPrompt = string.Empty;
                await AddUserMessageOnUiAsync(retryMessage);
                ReviewState.CurrentView = ReviewViewKinds.Chat;
                ReviewState.IsActive = true;
                await PersistSessionAsync();
                await RunReviewFirstTurnCoreAsync(profile!, token);
                return;
            }

            List<string> feedbackTargets = currentNegotiatingIds.Count > 0 ? currentNegotiatingIds : currentPendingIds;
            var feedbackMessage = new ChatMessageData
            {
                Id = Guid.NewGuid().ToString("N"),
                SessionId = SessionId,
                Role = ChatRoles.User,
                Content = promptText,
                Sequence = NextSequence(),
                CreatedAt = DateTimeOffset.UtcNow
            };
            InputPrompt = string.Empty;
            await AddUserMessageOnUiAsync(feedbackMessage);

            if (feedbackTargets.Count == 0)
            {
                await PersistSessionAsync();
                await RunReviewFreeTextTurnAsync(profile!, token);
                return;
            }

            foreach (string id in feedbackTargets)
            {
                CommitIssueFeedbackForSendOnUi(id, promptText.Trim());
            }
            ReviewState.CurrentView = ReviewViewKinds.Chat;
            RefreshReviewUiOnUi();
            RebuildMessageItemsOnUi();
            await PersistSessionAsync();
            var feedbackMap = feedbackTargets.ToDictionary(id => id, _ => promptText.Trim(), StringComparer.Ordinal);
            await RunReviewNegotiationCoreAsync(profile!, feedbackTargets, feedbackMap, token, ReviewViewKinds.Chat);
        });

        if (!started)
        {
            NoticeText = "正在处理上一条发送或审计操作，本次重复发送已忽略（输入草稿已保留）。";
        }
    }

    private async Task RunReviewFirstTurnCoreAsync(ModelProfile profile, CancellationToken token)
    {
        Session.OriginalReferences = new List<ReferenceSnapshot>();
        Session.AccumulatedReferences = new List<ReferenceSnapshot>();
        Session.ExpansionSpec = null;
        ReviewState.CurrentView = ReviewViewKinds.Chat;
        RefreshReviewUiOnUi();
        await PersistSessionAsync();
        string systemPrompt = ChatPromptBuilder.BuildReviewSystemPrompt(hasSourceMaterial: Session.HasSourceSelection);
        string firstContext = BuildReviewTurnContextBlock(firstRound: true, Array.Empty<string>(), new Dictionary<string, string>(StringComparer.Ordinal));
        string? firstTrailing = AttachReviewContextToLastUserOrTrail(firstContext);
        await RunAgentLoopAsync(
            profile,
            systemPrompt,
            Array.Empty<ReferenceSnapshot>(),
            token,
            updateWorkflowDraft: false,
            toolsOverride: ExpansionToolSchemas.GetReviewTools(),
            reviewToolHandler: (call, assistantId) => HandleSubmitReviewToolAsync(
                call,
                assistantId,
                Array.Empty<string>(),
                new Dictionary<string, string>(StringComparer.Ordinal),
                firstRound: true,
                returnView: ReviewViewKinds.Chat),
            reviewSessionTurn: true,
            initialTrailingUserMessage: firstTrailing);
    }

    private async Task RunReviewNegotiationCoreAsync(
        ModelProfile profile,
        IReadOnlyCollection<string> targetIds,
        IReadOnlyDictionary<string, string> feedbackByIssueId,
        CancellationToken token,
        string returnView)
    {
        string systemPrompt = ChatPromptBuilder.BuildReviewSystemPrompt(hasSourceMaterial: Session.HasSourceSelection);
        string contextBlock = BuildReviewTurnContextBlock(firstRound: false, targetIds, feedbackByIssueId);
        string? trailing = AttachReviewContextToLastUserOrTrail(contextBlock);
        await RunAgentLoopAsync(
            profile,
            systemPrompt,
            Array.Empty<ReferenceSnapshot>(),
            token,
            updateWorkflowDraft: false,
            toolsOverride: ExpansionToolSchemas.GetReviewTools(),
            reviewToolHandler: (call, assistantId) => HandleSubmitReviewToolAsync(
                call,
                assistantId,
                targetIds,
                feedbackByIssueId,
                firstRound: false,
                returnView: returnView),
            reviewSessionTurn: true,
            initialTrailingUserMessage: trailing);
    }

    private async Task RunReviewFreeTextTurnAsync(ModelProfile profile, CancellationToken token)
    {
        string systemPrompt = ChatPromptBuilder.BuildReviewSystemPrompt(hasSourceMaterial: Session.HasSourceSelection);
        string contextBlock = BuildReviewFreeTextContextBlock();
        string? trailing = AttachReviewContextToLastUserOrTrail(contextBlock);
        await RunAgentLoopAsync(
            profile,
            systemPrompt,
            Array.Empty<ReferenceSnapshot>(),
            token,
            updateWorkflowDraft: false,
            toolsOverride: ExpansionToolSchemas.GetReviewTools(),
            reviewToolHandler: null,
            reviewSessionTurn: true,
            initialTrailingUserMessage: trailing);
    }

    private string? AttachReviewContextToLastUserOrTrail(string contextBlock)
    {
        ChatMessageData? lastBySequence = Session.Messages
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefault();
        if (lastBySequence != null && lastBySequence.IsUser)
        {
            lastBySequence.ModelContextText = contextBlock;
            return null;
        }

        return contextBlock;
    }

    private string BuildReviewFreeTextContextBlock()
    {
        var sb = new System.Text.StringBuilder("【当前审计状态（客户端权威状态）】");
        sb.Append("\n本轮是对已有审计结果的一般纯文本追问：请用普通文本回复，不调用 submit_review 或 apply_edit，也不要改写问题状态。");
        AppendReviewStateSnapshot(sb);
        return sb.ToString();
    }

    private string BuildReviewTurnContextBlock(
        bool firstRound,
        IReadOnlyCollection<string> targetIds,
        IReadOnlyDictionary<string, string> feedbackByIssueId)
    {
        var sb = new System.Text.StringBuilder("【当前审计状态（客户端权威状态）】");
        if (firstRound)
        {
            sb.Append("\n当前还没有已接受的审计轮次：请结合上述待审计原文/材料与用户最新要求执行首轮全量审计，把问题放入 issues 提交；未发现问题可提交 issues=[]。问题 id 使用简短稳定且互不相同的字符串（如 issue-1）。");
        }
        else
        {
            sb.Append("\n本轮只允许重新协商以下 negotiating 问题 ID：")
                .Append(JsonSerializer.Serialize(targetIds, ToolJsonOptions))
                .Append("\n本轮用户对这些问题的回复：")
                .Append(JsonSerializer.Serialize(feedbackByIssueId, ToolJsonOptions))
                .Append("\nsubmit_review 的 issues 只能包含上述目标 ID 的新版本，每项 id 必须原样一致，且至少提交一个有效目标 ID 的新版本；只有多目标协商时才可省略部分无需修改的 ID。不要提交非目标、已决定或 skipped ID，不要新增无关问题。");
        }

        AppendReviewStateSnapshot(sb);
        return sb.ToString();
    }

    private void AppendReviewStateSnapshot(System.Text.StringBuilder sb)
    {
        var snapshot = ReviewState.Issues.Select(i => new
        {
            id = i.Id,
            status = i.Status,
            current = new
            {
                category = i.CurrentVersion.Category,
                severity = i.CurrentVersion.Severity,
                certainty = i.CurrentVersion.Certainty,
                section = i.CurrentVersion.Section,
                quote = i.CurrentVersion.Quote,
                problem = i.CurrentVersion.Problem,
                suggestion = i.CurrentVersion.Suggestion
            },
            userHistory = i.History
                .Where(h => h.Kind is "user_feedback" or "decision")
                .Select(h => new { kind = h.Kind, round = h.Round, content = h.Content })
                .ToList()
        }).ToList();
        sb.Append("\n全部问题的当前状态与已发送历史用户意见（已决定项对模型锁定，仅供保持上下文）：\n")
            .Append(JsonSerializer.Serialize(snapshot, ToolJsonOptions));
    }

    private sealed record ReviewSubmitHandleResult(string Content, bool RoundAccepted);

    private async Task<ReviewSubmitHandleResult> HandleSubmitReviewToolAsync(
        ToolCallInfo call,
        string assistantMessageId,
        IReadOnlyCollection<string> targetIds,
        IReadOnlyDictionary<string, string> feedbackByIssueId,
        bool firstRound,
        string returnView)
    {
        string content = string.Empty;
        bool accepted = false;
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            var (toolContent, ok) = ApplySubmitReviewArgumentsOnUi(call, assistantMessageId, targetIds, feedbackByIssueId, firstRound, returnView);
            content = toolContent;
            accepted = ok;
        });
        return new ReviewSubmitHandleResult(content, accepted);
    }

    private (string Content, bool Accepted) ApplySubmitReviewArgumentsOnUi(
        ToolCallInfo call,
        string assistantMessageId,
        IReadOnlyCollection<string> targetIds,
        IReadOnlyDictionary<string, string> feedbackByIssueId,
        bool firstRound,
        string returnView)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(call.Function.Arguments ?? string.Empty) as JsonObject;
        }
        catch (JsonException ex)
        {
            return (BuildLocalToolErrorJson("INVALID_JSON", "submit_review 参数不是有效 JSON：" + ex.Message), false);
        }
        if (root?["issues"] is not JsonArray array)
        {
            return (BuildLocalToolErrorJson("INVALID_ARGUMENTS", "submit_review 必须包含 issues 数组（首轮可以为空数组）。"), false);
        }

        var parsed = new List<ParsedReviewIssue>();
        var parseErrors = new List<string>();
        for (int i = 0; i < array.Count; i++)
        {
            if (array[i] is not JsonObject obj)
            {
                parseErrors.Add($"issues[{i}] 不是对象");
                continue;
            }
            string? id = ReadReviewString(obj["id"])?.Trim();
            string? problem = ReadReviewString(obj["problem"]);
            string? suggestion = ReadReviewString(obj["suggestion"]);
            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(problem) || suggestion == null)
            {
                parseErrors.Add($"issues[{i}] 缺少非空 id/problem 或缺少 suggestion");
                continue;
            }
            string category = ReadReviewString(obj["category"]) ?? string.Empty;
            string severity = ReadReviewString(obj["severity"]) ?? string.Empty;
            string certainty = ReadReviewString(obj["certainty"]) ?? string.Empty;
            parsed.Add(new ParsedReviewIssue(
                id,
                category is "logic" or "fact" or "structure" ? category : "logic",
                severity is "high" or "medium" or "low" ? severity : "medium",
                certainty is "confirmed" or "needs_verification" ? certainty : "needs_verification",
                ReadReviewString(obj["section"]),
                ReadReviewString(obj["quote"]) ?? string.Empty,
                problem,
                suggestion));
        }

        if (array.Count > 0 && parsed.Count == 0)
        {
            return (BuildLocalToolErrorJson("INVALID_ISSUES", "submit_review 中没有有效问题项：" + string.Join("；", parseErrors)), false);
        }

        var ignoredIds = new List<string>();
        var roundIssueIds = new List<string>();
        int nextRound = ReviewState.CurrentRound + 1;
        var targetSet = new HashSet<string>(targetIds, StringComparer.Ordinal);
        var usedIds = ReviewState.Issues.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);

        if (firstRound && ReviewState.CurrentRound == 0 && ReviewState.Issues.Count == 0)
        {
            foreach (ParsedReviewIssue item in parsed)
            {
                string rootId = item.Id;
                int suffix = 2;
                while (!usedIds.Add(rootId))
                {
                    rootId = item.Id + "-" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    suffix++;
                }

                var version = new ReviewIssueVersion
                {
                    VersionNumber = 1,
                    Round = nextRound,
                    ToolCallId = call.Id,
                    Category = item.Category,
                    Severity = item.Severity,
                    Certainty = item.Certainty,
                    Section = item.Section,
                    Quote = item.Quote,
                    Problem = item.Problem,
                    Suggestion = item.Suggestion,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                var issue = new ReviewIssueRecord
                {
                    Id = rootId,
                    Status = ReviewIssueStatuses.Pending,
                    OriginalQuote = item.Quote,
                    Versions = new List<ReviewIssueVersion> { version },
                    History = new List<ReviewIssueHistoryEntry>
                    {
                        new()
                        {
                            Kind = "version",
                            Round = nextRound,
                            VersionNumber = 1,
                            Status = ReviewIssueStatuses.Pending,
                            Content = FormatVersionSummary(version),
                            CreatedAt = version.CreatedAt
                        }
                    }
                };
                ReviewState.Issues.Add(issue);
                roundIssueIds.Add(rootId);
            }
        }
        else
        {
            var updatedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (ParsedReviewIssue item in parsed)
            {
                ReviewIssueRecord? existing = ReviewState.Issues.FirstOrDefault(i => i.Id == item.Id);
                if (existing == null || !targetSet.Contains(item.Id) || existing.Status != ReviewIssueStatuses.Negotiating || !updatedIds.Add(item.Id))
                {
                    ignoredIds.Add(item.Id);
                    continue;
                }

                string feedback = feedbackByIssueId.TryGetValue(item.Id, out string? specific) ? specific : string.Empty;
                var version = new ReviewIssueVersion
                {
                    VersionNumber = existing.Versions.Count + 1,
                    Round = nextRound,
                    ToolCallId = call.Id,
                    Category = item.Category,
                    Severity = item.Severity,
                    Certainty = item.Certainty,
                    Section = item.Section,
                    Quote = item.Quote,
                    Problem = item.Problem,
                    Suggestion = item.Suggestion,
                    UserFeedback = feedback,
                    CreatedAt = DateTimeOffset.UtcNow
                };
                existing.Versions.Add(version);
                existing.History.Add(new ReviewIssueHistoryEntry
                {
                    Kind = "version",
                    Round = nextRound,
                    VersionNumber = version.VersionNumber,
                    Status = existing.Status,
                    Content = FormatVersionSummary(version) + (string.IsNullOrWhiteSpace(feedback) ? string.Empty : $"（回应反馈：{feedback}）"),
                    CreatedAt = version.CreatedAt
                });
                roundIssueIds.Add(existing.Id);
            }

            if (roundIssueIds.Count == 0)
            {
                string errorJson = JsonSerializer.Serialize(new
                {
                    success = false,
                    error_code = "NO_UPDATABLE_REVIEW_ITEMS",
                    message = "本次 submit_review 没有包含任何仍处于 negotiating 的可更新目标 ID，客户端未生成新轮次。请只使用本轮指定的 negotiating ID 重新提交有效新版本。",
                    expected_target_ids = targetIds,
                    ignored_issue_ids = ignoredIds
                }, ToolJsonOptions);
                return (errorJson, false);
            }
        }

        ReviewState.CurrentRound = nextRound;
        ReviewState.Rounds.Add(new ReviewRoundRecord
        {
            Round = nextRound,
            ToolCallId = call.Id,
            AssistantMessageId = assistantMessageId,
            IssueIds = roundIssueIds,
            CreatedAt = DateTimeOffset.UtcNow
        });

        bool noIssuesAtAll = ReviewState.Issues.Count == 0;
        ReviewState.CurrentView = noIssuesAtAll ? ReviewViewKinds.Summary : returnView;
        if (noIssuesAtAll)
        {
            ReviewState.IsActive = true;
        }
        RefreshReviewUiOnUi();

        string resultJson = JsonSerializer.Serialize(new
        {
            success = true,
            round = nextRound,
            issue_count = roundIssueIds.Count,
            ignored_issue_ids = ignoredIds,
            warnings = parseErrors,
            awaiting_user_decision = !noIssuesAtAll,
            message = noIssuesAtAll ? "本轮未发现问题。" : "本轮意见已展示，等待用户决定或继续反馈。"
        }, ToolJsonOptions);
        return (resultJson, true);
    }

    private sealed record ParsedReviewIssue(
        string Id,
        string Category,
        string Severity,
        string Certainty,
        string? Section,
        string Quote,
        string Problem,
        string Suggestion);

    private static string? ReadReviewString(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out string? s) ? s : null;

    private static string FormatVersionSummary(ReviewIssueVersion version)
        => $"[{version.Category}/{version.Severity}/{version.Certainty}] {version.Problem} → 建议：{version.Suggestion}";

    private void CommitIssueFeedbackForSendOnUi(string issueId, string feedback)
    {
        ReviewIssueRecord? issue = ReviewState.Issues.FirstOrDefault(i => i.Id == issueId);
        if (issue == null) return;
        issue.Status = ReviewIssueStatuses.Negotiating;
        issue.PendingFeedback = string.Empty;
        issue.History.Add(new ReviewIssueHistoryEntry
        {
            Kind = "user_feedback",
            Round = Math.Max(1, ReviewState.CurrentRound),
            VersionNumber = issue.CurrentVersion.VersionNumber,
            Status = issue.Status,
            Content = feedback,
            CreatedAt = DateTimeOffset.UtcNow
        });
    }

    public void StageReviewIssueFeedback(string issueId, string feedback)
    {
        if (IsGenerating || ReviewState.IsEnded || string.IsNullOrWhiteSpace(feedback)) return;
        ReviewIssueRecord? issue = ReviewState.Issues.FirstOrDefault(i => i.Id == issueId);
        if (issue == null || !ReviewIssueStatuses.IsUnresolved(issue.Status)) return;
        string trimmed = feedback.Trim();
        if (TryParseReviewDecision(trimmed, out _))
        {
            NoticeText = "这是明确决定，请直接点击同意/不同意按钮，或使用立即协商发送文字。";
            return;
        }

        issue.Status = ReviewIssueStatuses.Negotiating;
        issue.PendingFeedback = trimmed;
        RebuildMessageItemsOnUi();
        NotifyPanelSpecificState();
        _ = PersistSessionAsync();
    }

    public async Task<bool> SubmitReviewFeedbackBatchAsync(IReadOnlyDictionary<string, string> feedbacks)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await RunReviewOnUiAsync(() => SubmitReviewFeedbackBatchAsync(feedbacks));
        }
        ArgumentNullException.ThrowIfNull(feedbacks);
        var valid = feedbacks
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value.Trim(), StringComparer.Ordinal);
        if (valid.Count == 0)
        {
            NoticeText = "请先填写至少一条反馈内容。";
            return false;
        }
        return await SendNegotiationBatchAsync(valid);
    }

    [RelayCommand(CanExecute = nameof(HasStagedReviewFeedback))]
    public async Task SendStagedReviewFeedbackAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await RunReviewOnUiAsync(SendStagedReviewFeedbackAsync);
            return;
        }
        var map = ReviewState.Issues
            .Where(i => !string.IsNullOrWhiteSpace(i.PendingFeedback) && ReviewIssueStatuses.IsUnresolved(i.Status))
            .ToDictionary(i => i.Id, i => i.PendingFeedback, StringComparer.Ordinal);
        if (map.Count == 0) return;
        await SendNegotiationBatchAsync(map);
    }

    private async Task<bool> SendNegotiationBatchAsync(Dictionary<string, string> feedbackMap)
    {
        if (!IsReviewMode || IsGenerating) return false;
        if (ReviewState.IsEnded)
        {
            NoticeText = "本次审计已结束，未决项已跳过；如需继续请新建审计会话。";
            return false;
        }

        var allowedIds = feedbackMap.Keys
            .Where(id => ReviewState.Issues.FirstOrDefault(i => i.Id == id) is { } issue && ReviewIssueStatuses.IsUnresolved(issue.Status))
            .ToList();
        if (allowedIds.Count == 0)
        {
            NoticeText = "没有仍处于待决定/协商中的目标问题。";
            return false;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null) return false;

        bool started = await StartExclusiveTurnAsync(async token =>
        {
            foreach (string id in allowedIds)
            {
                CommitIssueFeedbackForSendOnUi(id, feedbackMap[id]);
            }
            ReviewState.CurrentView = ReviewViewKinds.Chat;
            RefreshReviewUiOnUi();
            RebuildMessageItemsOnUi();
            await PersistSessionAsync();
            await RunReviewNegotiationCoreAsync(profile, allowedIds, feedbackMap, token, ReviewViewKinds.Chat);
        });

        if (!started)
        {
            NoticeText = "正在生成回复，本次批量协商未重复启动；输入草稿已保留。";
        }
        return started;
    }

    public async Task<bool> SubmitReviewIssueFeedbackAsync(string issueId, string? feedback, bool reopenDecided = false)
        => await SubmitReviewIssueFeedbackCoreAsync(issueId, feedback, reopenDecided, clearDetailDraft: false);

    private async Task<bool> SubmitReviewIssueFeedbackCoreAsync(string issueId, string? feedback, bool reopenDecided, bool clearDetailDraft)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            return await RunReviewOnUiAsync(() => SubmitReviewIssueFeedbackCoreAsync(issueId, feedback, reopenDecided, clearDetailDraft));
        }
        if (!IsReviewMode || IsGenerating) return false;
        if (string.IsNullOrWhiteSpace(feedback))
        {
            NoticeText = "反馈内容不能为空。";
            return false;
        }
        if (ReviewState.IsEnded)
        {
            NoticeText = "本次审计已结束，未决项已跳过；如需继续请新建审计会话。";
            return false;
        }

        ReviewIssueRecord? issue = ReviewState.Issues.FirstOrDefault(i => i.Id == issueId);
        if (issue == null)
        {
            NoticeText = "未找到对应审计问题。";
            return false;
        }
        if (ReviewIssueStatuses.IsTerminal(issue.Status) && !reopenDecided)
        {
            NoticeText = "该问题已决定并锁定，模型不能自行重开；如需调整请在详情页操作。";
            return false;
        }

        string trimmed = feedback.Trim();
        bool isDecision = TryParseReviewDecision(trimmed, out bool naturalDecision);
        ModelProfile? profile = null;
        if (!isDecision)
        {
            profile = GetValidatedActiveProfile();
            if (profile == null) return false;
        }

        string returnView = ReviewState.CurrentView;
        bool completed = false;
        bool gateAcquired = await StartExclusiveTurnAsync(async token =>
        {
            ReviewIssueRecord? liveIssue = ReviewState.Issues.FirstOrDefault(i => i.Id == issueId);
            if (liveIssue == null || ReviewState.IsEnded || (ReviewIssueStatuses.IsTerminal(liveIssue.Status) && !reopenDecided))
            {
                return;
            }

            if (isDecision)
            {
                if (clearDetailDraft)
                {
                    liveIssue.DetailDraft = string.Empty;
                    if (ReviewState.SelectedIssueId == issueId) SetReviewDetailDraftSilently(string.Empty, issueId);
                }
                await ApplyDecisionsCoreAsync(new[] { issueId }, naturalDecision, trimmed, IsReviewDetailView, insideExclusive: true);
                completed = true;
                return;
            }

            string returnTarget = returnView;
            CommitIssueFeedbackForSendOnUi(issueId, trimmed);
            if (clearDetailDraft)
            {
                liveIssue.DetailDraft = string.Empty;
                if (ReviewState.SelectedIssueId == issueId) SetReviewDetailDraftSilently(string.Empty, issueId);
            }
            RefreshReviewUiOnUi();
            RebuildMessageItemsOnUi();
            await PersistSessionAsync();
            completed = true;

            var feedbackMap = new Dictionary<string, string>(StringComparer.Ordinal) { [issueId] = trimmed };
            await RunReviewNegotiationCoreAsync(profile!, new[] { issueId }, feedbackMap, token, returnTarget);
        });

        if (!gateAcquired)
        {
            return false;
        }
        return completed;
    }

    [RelayCommand(CanExecute = nameof(CanSubmitDetailFeedback))]
    public async Task SubmitReviewDetailDraftAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await RunReviewOnUiAsync(SubmitReviewDetailDraftAsync);
            return;
        }
        if (string.IsNullOrWhiteSpace(ReviewDetailDraft))
        {
            NoticeText = "请先输入自定义回复内容。";
            return;
        }
        string issueId = ReviewState.SelectedIssueId ?? string.Empty;
        await SubmitReviewIssueFeedbackCoreAsync(issueId, ReviewDetailDraft, reopenDecided: true, clearDetailDraft: true);
    }

    public async Task DecideReviewIssueAsync(string issueId, bool accepted)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await RunReviewOnUiAsync(() => DecideReviewIssueAsync(issueId, accepted));
            return;
        }
        if (IsGenerating) return;
        await StartExclusiveTurnAsync(_ =>
            ApplyDecisionsCoreAsync(new[] { issueId }, accepted, accepted ? "同意" : "不同意", stayInCurrentView: false, insideExclusive: true));
    }

    private async Task DecideReviewIssueDetailAsync(string issueId, bool accepted)
    {
        if (IsGenerating) return;
        await StartExclusiveTurnAsync(_ =>
            ApplyDecisionsCoreAsync(new[] { issueId }, accepted, accepted ? "同意" : "不同意", stayInCurrentView: true, insideExclusive: true));
    }

    private async Task ApplyDecisionsCoreAsync(
        IReadOnlyCollection<string> issueIds,
        bool accepted,
        string decisionText,
        bool stayInCurrentView,
        bool insideExclusive = false)
    {
        if (IsGenerating && !insideExclusive) return;
        string status = accepted ? ReviewIssueStatuses.Accepted : ReviewIssueStatuses.Rejected;
        bool changed = false;
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            foreach (string id in issueIds)
            {
                ReviewIssueRecord? issue = ReviewState.Issues.FirstOrDefault(i => i.Id == id);
                if (issue == null || issue.Status == ReviewIssueStatuses.Skipped || issue.Status == status) continue;
                issue.Status = status;
                issue.PendingFeedback = string.Empty;
                issue.CurrentVersion.Decision = status;
                issue.History.Add(new ReviewIssueHistoryEntry
                {
                    Kind = "decision",
                    Round = Math.Max(1, issue.CurrentVersion.Round),
                    VersionNumber = issue.CurrentVersion.VersionNumber,
                    Status = status,
                    Content = decisionText,
                    CreatedAt = DateTimeOffset.UtcNow
                });
                changed = true;
            }

            if (changed && !stayInCurrentView && CanOpenReviewSummary)
            {
                ReviewState.CurrentView = ReviewViewKinds.Summary;
            }
            ErrorText = string.Empty;
            RefreshReviewUiOnUi();
            RebuildMessageItemsOnUi();
        });

        if (changed)
        {
            await PersistSessionAsync();
        }
        NotifyPanelSpecificState();
    }

    [RelayCommand(CanExecute = nameof(CanEditDetailDecision))]
    private async Task DetailAcceptReviewIssueAsync()
    {
        if (ReviewState.SelectedIssueId != null)
        {
            await DecideReviewIssueDetailAsync(ReviewState.SelectedIssueId, true);
        }
    }

    [RelayCommand(CanExecute = nameof(CanEditDetailDecision))]
    private async Task DetailRejectReviewIssueAsync()
    {
        if (ReviewState.SelectedIssueId != null)
        {
            await DecideReviewIssueDetailAsync(ReviewState.SelectedIssueId, false);
        }
    }

    public void OpenReviewIssueDetail(string issueId)
    {
        if (!IsReviewMode || IsGenerating) return;
        ReviewIssueRecord? issue = ReviewState.Issues.FirstOrDefault(i => i.Id == issueId);
        if (issue == null) return;
        if (SelectedReviewIssueRecord is { } previousIssue)
        {
            previousIssue.DetailDraft = ReviewDetailDraft;
        }
        ReviewState.SelectedIssueId = issue.Id;
        ReviewState.CurrentView = ReviewViewKinds.Detail;
        SetReviewDetailDraftSilently(issue.DetailDraft, issue.Id);
        RefreshReviewUiOnUi();
        _ = PersistSessionAsync();
    }

    [RelayCommand]
    private void OpenReviewSummary()
    {
        if (HasUnresolvedReviewIssues)
        {
            NoticeText = "仍有待决定或协商中的问题，请全部确认同意/不同意后再进入汇总页。";
            return;
        }
        ReviewState.CurrentView = ReviewViewKinds.Summary;
        RefreshReviewUiOnUi();
        _ = PersistSessionAsync();
    }

    [RelayCommand]
    public void BackToReviewSummary()
    {
        if (SelectedReviewIssueRecord is { } issue)
        {
            issue.DetailDraft = ReviewDetailDraft;
        }
        ReviewState.CurrentView = HasUnresolvedReviewIssues ? ReviewViewKinds.Chat : ReviewViewKinds.Summary;
        RefreshReviewUiOnUi();
        _ = PersistSessionAsync();
    }

    [RelayCommand]
    private void ShowReviewChat()
    {
        ReviewState.CurrentView = ReviewViewKinds.Chat;
        RefreshReviewUiOnUi();
        _ = PersistSessionAsync();
    }

    [RelayCommand(CanExecute = nameof(CanEndReview))]
    public async Task EndReviewAsync()
    {
        if (!IsReviewMode || ReviewState.IsEnded) return;
        if (IsGenerating)
        {
            NoticeText = "正在生成回复。结束审计不会代替停止生成，请先停止生成。";
            return;
        }

        bool started = await StartExclusiveTurnAsync(_ =>
        {
            foreach (ReviewIssueRecord issue in ReviewState.Issues.Where(i => ReviewIssueStatuses.IsUnresolved(i.Status)))
            {
                issue.Status = ReviewIssueStatuses.Skipped;
                issue.History.Add(new ReviewIssueHistoryEntry
                {
                    Kind = "decision",
                    Round = Math.Max(1, issue.CurrentVersion.Round),
                    VersionNumber = issue.CurrentVersion.VersionNumber,
                    Status = ReviewIssueStatuses.Skipped,
                    Content = "结束审计：该项未解决，标记为跳过，不应用。",
                    CreatedAt = DateTimeOffset.UtcNow
                });
            }
            ReviewState.IsEnded = true;
            ReviewState.CurrentView = ReviewViewKinds.Summary;
            RefreshReviewUiOnUi();
            RebuildMessageItemsOnUi();
            NoticeText = "审计已结束：未解决项已标为跳过，未自动回写笔记。";
            return PersistSessionAsync();
        });
        _ = started;
    }

    [RelayCommand(CanExecute = nameof(CanApplyReview))]
    public async Task ApplyAcceptedReviewAsync()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await RunReviewOnUiAsync(ApplyAcceptedReviewAsync);
            return;
        }
        if (IsGenerating || IsApplyingReview || !CanApplyReview)
        {
            if (IsGenerating || IsApplyingReview)
            {
                return;
            }
            NoticeText = HasUnresolvedReviewIssues
                ? "仍有未解决问题，禁止最终回写；请先完成所有问题的同意/不同意决定。"
                : "当前没有可应用的已同意修改项，或未绑定源笔记。";
            return;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null) return;

        await StartExclusiveTurnAsync(token => ApplyAcceptedReviewCoreAsync(profile, token));
    }

    private async Task ApplyAcceptedReviewCoreAsync(ModelProfile profile, CancellationToken token)
    {
        IsApplyingReview = true;
        try
        {
            if (!IsReviewMode || ReviewState.Issues.Count == 0
                || ReviewState.Issues.Any(i => ReviewIssueStatuses.IsUnresolved(i.Status))
                || AcceptedReviewCount == 0
                || !Session.HasSourceSelection)
            {
                NoticeText = "审计状态已变化（仍有未决定项或没有可应用项），未执行回写。";
                return;
            }

            string fullPath = NotePathUtility.ResolveFromNotesRelativePath(Paths?.NotesDirectory ?? string.Empty, Session.SourceNoteRelativePath!);
            EditorTabViewModel? tab = await WorkspaceViewModel.RunOnUiAsync(() =>
                Workspace.Tabs.FirstOrDefault(t => NotePathUtility.IsPathEqual(t.FilePath, fullPath)));
            if (tab == null && File.Exists(fullPath))
            {
                tab = await Workspace.OpenNoteAsync(fullPath, ensureEditMode: false, cancellationToken: token);
            }

            string latestBuffer;
            if (tab != null)
            {
                latestBuffer = await WorkspaceViewModel.RunOnUiAsync(() => tab.Document.Text);
            }
            else if (File.Exists(fullPath))
            {
                latestBuffer = await File.ReadAllTextAsync(fullPath, token);
            }
            else
            {
                ErrorText = "源笔记文件不存在，未执行回写。";
                return;
            }

            var acceptedItems = ReviewState.Issues
                .Where(i => i.Status == ReviewIssueStatuses.Accepted)
                .Select(i => new
                {
                    id = i.Id,
                    category = i.CurrentVersion.Category,
                    severity = i.CurrentVersion.Severity,
                    certainty = i.CurrentVersion.Certainty,
                    section = i.CurrentVersion.Section,
                    quote = i.CurrentVersion.Quote,
                    problem = i.CurrentVersion.Problem,
                    suggestion = i.CurrentVersion.Suggestion
                })
                .ToList();

            int receiptsBefore = Session.Messages.Count(m => m.ToolReceiptJson != null);
            string systemPrompt = ChatPromptBuilder.BuildReviewApplySystemPrompt();
            string applyContext = ChatPromptBuilder.BuildReviewApplyContextBlock(
                Session.SourceNoteRelativePath!,
                latestBuffer,
                JsonSerializer.Serialize(acceptedItems, ToolJsonOptions));
            AgentLoopRunResult? loopResult = null;
            try
            {
                loopResult = await RunAgentLoopAsync(
                    profile,
                    systemPrompt,
                    Array.Empty<ReferenceSnapshot>(),
                    token,
                    updateWorkflowDraft: false,
                    toolsOverride: ExpansionToolSchemas.GetReviewApplyTools(),
                    reviewToolHandler: null,
                    reviewSessionTurn: true,
                    allowReviewApplyEdit: true,
                    initialTrailingUserMessage: applyContext);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
            }

            bool stoppedOrAborted = loopResult == null || loopResult.Aborted || token.IsCancellationRequested;
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                List<ChatMessageData> receipts = Session.Messages
                    .Where(m => m.ToolReceiptJson != null)
                    .Skip(receiptsBefore)
                    .ToList();
                int succeededItems = 0;
                foreach (ChatMessageData receipt in receipts)
                {
                    try
                    {
                        ApplyEditReceiptData? data = JsonSerializer.Deserialize<ApplyEditReceiptData>(receipt.ToolReceiptJson!, ToolJsonOptions);
                        succeededItems += data?.Items.Count(i => i.Success) ?? 0;
                    }
                    catch (JsonException)
                    {
                    }
                }

                if (stoppedOrAborted)
                {
                    string prefix = token.IsCancellationRequested ? "已停止生成" : "回写未完成（已中止）";
                    ReviewState.LastApplySummary = succeededItems > 0
                        ? $"{prefix}；本次已部分写入 {succeededItems} 处缓冲区修改（可在回执中撤销，未自动保存 .md）。"
                        : $"{prefix}；本次未写入新的缓冲区修改。";
                    NoticeText = ReviewState.LastApplySummary;
                }
                else
                {
                    ReviewState.ApplyCount++;
                    ReviewState.LastApplySummary = succeededItems > 0
                        ? $"已通过 apply_edit 写入 {succeededItems} 处缓冲区修改（对应已同意意见 {acceptedItems.Count} 项，未自动保存 .md）。"
                        : "apply_edit 未写入任何修改，请查看回执或模型说明。";
                    NoticeText = ReviewState.LastApplySummary;
                }
                RefreshReviewUiOnUi();
            });
            await PersistSessionAsync();
        }
        catch (Exception ex) when (ex is NoteOperationException or ArgumentException)
        {
            ErrorText = "源笔记路径无效：" + ex.Message;
        }
        finally
        {
            IsApplyingReview = false;
            NotifyPanelSpecificState();
        }
    }
}
