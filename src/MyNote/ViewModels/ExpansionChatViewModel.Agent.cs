using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using MyNote.Infrastructure;
using MyNote.Models;
using MyNote.Services;

namespace MyNote.ViewModels;

public partial class ExpansionChatViewModel
{
    protected override ChatMessageItemViewModel CreateMessageItem(ChatMessageData msg)
    {
        var item = new ChatMessageItemViewModel(msg, this);
        PopulatePersistedToolCards(item, msg);
        return item;
    }

    private void PopulatePersistedToolCards(ChatMessageItemViewModel item, ChatMessageData msg)
    {
        item.AskUserCard = null;
        item.ReviewRoundCard = null;
        item.ApplyReceipts.Clear();
        if (!msg.IsAssistant || msg.ToolCalls.Count == 0)
        {
            return;
        }

        ToolCallInfo? reviewCall = msg.ToolCalls.FirstOrDefault(c => c.Function.Name == ExpansionToolSchemas.SubmitReviewToolName);
        if (reviewCall != null && IsReviewMode)
        {
            ReviewRoundRecord? round = ReviewState.Rounds.FirstOrDefault(r =>
                !string.IsNullOrEmpty(r.AssistantMessageId) && r.AssistantMessageId == msg.Id);
            round ??= ReviewState.Rounds.LastOrDefault(r => r.ToolCallId == reviewCall.Id);
            if (round != null)
            {
                var issueVms = new List<ReviewIssueItemViewModel>();
                foreach (string issueId in round.IssueIds)
                {
                    ReviewIssueRecord? issue = ReviewState.Issues.FirstOrDefault(i => i.Id == issueId);
                    if (issue == null) continue;
                    ReviewIssueVersion version = issue.Versions.LastOrDefault(v => v.Round == round.Round)
                        ?? issue.Versions.LastOrDefault(v => v.ToolCallId == round.ToolCallId)
                        ?? issue.CurrentVersion;
                    issueVms.Add(new ReviewIssueItemViewModel(issue, version, this, true, true));
                }

                item.ReviewRoundCard = new ReviewRoundCardViewModel(round.Round, issueVms, issueVms.Count == 0 && ReviewState.Issues.Count == 0);
            }
        }

        Dictionary<string, ChatMessageData> answeredById = GetFollowingToolMessages(msg)
            .Where(t => t.ToolCallId != null)
            .GroupBy(t => t.ToolCallId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var askCalls = msg.ToolCalls.Where(c => c.Function.Name == ExpansionToolSchemas.AskUserToolName).ToList();
        if (askCalls.Count > 0)
        {
            List<ToolCallInfo> unansweredAsk = askCalls.Where(c => !answeredById.ContainsKey(c.Id)).ToList();
            if (unansweredAsk.Count > 0 && IsPendingAskUserAssistant(msg))
            {
                item.AskUserCard = AskUserCardViewModel.CreatePending(unansweredAsk, () => CanInteract, SubmitAskUserCardAsync);
            }
            else if (unansweredAsk.Count == 0)
            {
                var answeredSubset = askCalls.Where(c => answeredById.ContainsKey(c.Id)).ToList();
                item.AskUserCard = AskUserCardViewModel.CreateCompleted(answeredSubset, answeredById, () => CanInteract, SubmitAskUserCardAsync);
            }
        }

        foreach (ChatMessageData toolMsg in GetFollowingToolMessages(msg))
        {
            if (string.IsNullOrEmpty(toolMsg.ToolReceiptJson)) continue;
            try
            {
                ApplyEditReceiptData? data = JsonSerializer.Deserialize<ApplyEditReceiptData>(toolMsg.ToolReceiptJson, ToolJsonOptions);
                if (data == null) continue;
                string capturedToolMessageId = toolMsg.Id;
                var receiptVm = new ApplyReceiptViewModel(data, _liveUndoableToolMessageIds.Contains(capturedToolMessageId), _ => UndoReceiptByIdAsync(capturedToolMessageId))
                {
                    SourceToolMessageId = capturedToolMessageId
                };
                item.ApplyReceipts.Add(receiptVm);
            }
            catch (JsonException)
            {
            }
        }

        item.NotifyReceiptsChanged();
    }

    private string BuildExpansionSystemPrompt(IReadOnlyList<ReferenceSnapshot> effectiveReferences, string? workflowGuidance = null)
    {
        IReadOnlyList<ReferenceSnapshot> refs = Session.ExpansionSpec?.Assumptions.Any(a => a.Contains("也不注入本地参考", StringComparison.Ordinal)) == true
            ? Array.Empty<ReferenceSnapshot>()
            : effectiveReferences;
        return ChatPromptBuilder.BuildSystemPrompt(
            isExpansion: true,
            refs,
            Session.ExpansionMode,
            Session.HasSourceSelection,
            Session.ExpansionSpec,
            workflowGuidance);
    }

    private sealed record AgentLoopRunResult(
        string FinalText,
        bool PausedForAskUser = false,
        bool Aborted = false,
        bool BudgetStopped = false,
        bool PausedForReview = false);

    private async Task<AgentLoopRunResult> RunAgentLoopAsync(
        ModelProfile profile,
        string systemPrompt,
        IReadOnlyList<ReferenceSnapshot> refsForBubble,
        CancellationToken token,
        bool updateWorkflowDraft = true,
        IReadOnlyList<ChatToolDefinition>? toolsOverride = null,
        Func<ToolCallInfo, string, Task<ReviewSubmitHandleResult>>? reviewToolHandler = null,
        bool reviewSessionTurn = false,
        bool allowReviewApplyEdit = false)
    {
        if (ChatClient == null)
        {
            ErrorText = "聊天客户端未配置，无法发送请求。";
            return new AgentLoopRunResult(string.Empty, Aborted: true);
        }

        string lastAssistantText = string.Empty;

        AppSettings settings = SettingsStore?.Current ?? new AppSettings();
        settings.NormalizeExpansionToolSettings();
        int retryLimit = settings.ExpansionToolFailureRetryLimit;
        int maxSteps = settings.ExpansionToolMaxSteps;
        int tokenBudget = settings.ExpansionTurnOutputTokenBudget;
        IReadOnlyList<ChatToolDefinition> tools = toolsOverride ?? ExpansionToolSchemas.GetTools(Session.HasSourceSelection);
        string initialExpansionMode = ExpansionModes.Normalize(Session.ExpansionMode);

        int steps = 0;
        int consecutiveFailures = 0;
        long outputTokens = 0;
        string? lastFailedSignature = null;

        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!reviewSessionTurn && ExpansionModes.IsReview(Session.ExpansionMode))
            {
                await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = "会话已切换为 AI 审计，已停止原扩写工具循环。");
                return new AgentLoopRunResult(lastAssistantText, Aborted: true);
            }
            var assistant = new ChatMessageData
            {
                Id = Guid.NewGuid().ToString("N"),
                SessionId = SessionId,
                Role = ChatRoles.Assistant,
                Content = string.Empty,
                Sequence = NextSequence(),
                CreatedAt = DateTimeOffset.UtcNow,
                References = refsForBubble.Select(r => r.Clone()).ToList()
            };

            ChatMessageItemViewModel? bubble = null;
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                bubble = new ChatMessageItemViewModel(assistant, this);
                Messages.Add(bubble);
            });

            var streamText = new StringBuilder();
            Action<string> onDelta = delta =>
            {
                string snapshot;
                lock (streamText)
                {
                    streamText.Append(delta);
                    snapshot = streamText.ToString();
                }

                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (bubble != null && Messages.Contains(bubble))
                    {
                        assistant.Content = snapshot;
                        bubble.Content = snapshot;
                    }
                }, Avalonia.Threading.DispatcherPriority.Normal);
            };

            ChatResult result;
            try
            {
                List<ChatMessage> requestMessages = ToolCallHistorySanitizer.Sanitize(
                    ChatPromptBuilder.BuildChatMessages(Session, refsForBubble, systemPrompt));
                result = await ChatClient.SendAsync(profile, requestMessages, onDelta, token, tools).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                await FinalizeCancelledToolTurnAssistantAsync(assistant, bubble, ReadLocalStreamText(streamText));
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }
            catch (ChatClientException ex) when (ex.IsToolArgumentOverflow)
            {
                await RemoveTransientBubbleAsync(bubble);
                Logger?.Log(AppLogLevel.Warn, "扩写流式工具参数超阈值或重复循环，已中止：" + ex.Message);
                await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = ToolArgumentOverflowNotice);
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }
            catch (ChatClientException ex) when (ex.Kind == ChatErrorKind.UserCancelled || token.IsCancellationRequested)
            {
                await FinalizeCancelledToolTurnAssistantAsync(assistant, bubble, ReadLocalStreamText(streamText));
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }
            catch (ChatClientException ex)
            {
                await RemoveTransientBubbleAsync(bubble);
                Logger?.Log(AppLogLevel.Warn, $"扩写 LLM 请求失败（{ex.Kind}）：{ex.Message}");
                await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = MapChatError(ex));
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }
            catch (OperationCanceledException)
            {
                await RemoveTransientBubbleAsync(bubble);
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }
            catch (Exception ex)
            {
                await RemoveTransientBubbleAsync(bubble);
                Logger?.Log(AppLogLevel.Error, "扩写工具循环未预期异常", ex);
                await WorkspaceViewModel.RunOnUiAsync(() => ErrorText = "请求失败：" + ex.Message);
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }

            Logger?.Log(AppLogLevel.Info,
                $"扩写 LLM 响应：stream={result.IsStream}，工具数={result.ToolCalls.Count}，prompt_tokens={result.PromptTokens?.ToString() ?? "n/a"}，completion_tokens={result.CompletionTokens?.ToString() ?? "n/a"}");

            if (result.CompletionState == ChatCompletionState.UserCancelled || token.IsCancellationRequested)
            {
                string partial = !string.IsNullOrEmpty(result.Content) ? result.Content : ReadLocalStreamText(streamText);
                await FinalizeCancelledToolTurnAssistantAsync(assistant, bubble, partial);
                return new AgentLoopRunResult(string.Empty, Aborted: true);
            }

            outputTokens += result.CompletionTokens ?? EstimateOutputTokens(result.Content, result.ToolCalls);

            if (!string.IsNullOrEmpty(result.Content)) lastAssistantText = result.Content;

            if (result.ToolCalls.Count == 0)
            {
                string finalText = !string.IsNullOrEmpty(result.Content) ? result.Content : ReadLocalStreamText(streamText);
                await WorkspaceViewModel.RunOnUiAsync(() =>
                {
                    assistant.Content = finalText;
                    assistant.IsStopped = false;
                    assistant.ToolCalls = new List<ToolCallInfo>();
                    if (!Session.Messages.Contains(assistant))
                    {
                        Session.Messages.Add(assistant);
                    }
                    if (bubble != null)
                    {
                        bubble.Content = finalText;
                        bubble.IsStopped = false;
                    }
                    if (IsReviewMode)
                    {
                        NoticeText = "模型以纯文本回复，已原样展示；审计进度保持不变。";
                    }
                    NotifyPanelSpecificState();
                });
                if (updateWorkflowDraft)
                {
                    Session.ExpansionWorkflow.CurrentDraft = finalText;
                    Session.ExpansionWorkflow.BestDraft = finalText;
                    if (Session.ExpansionSpec != null)
                    {
                        Session.ExpansionReview = ExpansionReviewer.Review(Session.ExpansionSpec, finalText, iteration: 1, maxIterations: 2);
                        Session.ExpansionWorkflow.BestScore = Session.ExpansionReview.Score;
                        Session.ExpansionWorkflow.BestUnresolvedIssues = Session.ExpansionReview.Issues
                            .Where(i => i.Severity != ExpansionReviewSeverities.Minor)
                            .Select(i => i.Description).ToList();
                    }
                }
                RefreshWorkflowSummary();
                await PersistSessionAsync();
                NotifyUnknownFileMentions(finalText, refsForBubble);
                return new AgentLoopRunResult(finalText);
            }

            List<ToolCallInfo> normalizedCalls = ToolCallHistorySanitizer.EnsureToolCallIds(result.ToolCalls);
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                assistant.ToolCalls = normalizedCalls;
                assistant.Content = result.Content ?? string.Empty;
                assistant.IsStopped = false;
                if (!Session.Messages.Contains(assistant))
                {
                    Session.Messages.Add(assistant);
                }
                if (bubble != null)
                {
                    bubble.Content = assistant.Content;
                }
            });
            await PersistSessionAsync();

            var resultsByCallId = new Dictionary<string, ChatMessageData>(StringComparer.Ordinal);
            var pendingAskCalls = new List<ToolCallInfo>();
            bool budgetStopped = false;
            bool batchHadFailure = false;
            string? batchLastFailedSignature = null;
            bool reviewRoundCompleted = false;
            bool modeContextInvalidated = false;

            foreach (ToolCallInfo call in normalizedCalls)
            {
                string name = call.Function.Name ?? string.Empty;
                string arguments = call.Function.Arguments ?? string.Empty;
                string signature = name + "\n" + arguments;

                if (name == ExpansionToolSchemas.AskUserToolName && !budgetStopped
                    && reviewToolHandler == null && !reviewSessionTurn
                    && !IsReviewMode && initialExpansionMode != ExpansionModes.Review)
                {
                    pendingAskCalls.Add(call);
                    continue;
                }

                string content;
                string? receiptJson = null;
                string createdToolMessageId;

                if (budgetStopped || steps >= maxSteps)
                {
                    budgetStopped = true;
                    content = BuildLocalToolErrorJson("BUDGET_STOP", "已达本轮工具步数上限，该工具未继续执行。");
                    batchHadFailure = true;
                }
                else if (name == ExpansionToolSchemas.SubmitReviewToolName && reviewToolHandler != null)
                {
                    steps++;
                    if (reviewRoundCompleted)
                    {
                        content = BuildLocalToolErrorJson("MULTIPLE_SUBMIT_REVIEW", "本轮已接收一次有效 submit_review，额外提交未执行。");
                        batchHadFailure = true;
                    }
                    else
                    {
                        ReviewSubmitHandleResult reviewResult = await reviewToolHandler(call, assistant.Id).ConfigureAwait(false);
                        content = reviewResult.Content;
                        reviewRoundCompleted |= reviewResult.RoundAccepted;
                    }
                }
                else if (name == ExpansionToolSchemas.ApplyEditToolName)
                {
                    steps++;
                    bool reviewWriteForbidden = reviewSessionTurn
                        ? (!allowReviewApplyEdit || tools.All(t => t.Name != ExpansionToolSchemas.ApplyEditToolName))
                        : (IsReviewMode || initialExpansionMode == ExpansionModes.Review);
                    if (reviewWriteForbidden)
                    {
                        content = BuildLocalToolErrorJson("APPLY_EDIT_NOT_ALLOWED_IN_STAGE", "当前阶段禁止修改笔记，apply_edit 未执行。");
                        if (!reviewSessionTurn)
                        {
                            modeContextInvalidated = true;
                        }
                    }
                    else if (string.Equals(lastFailedSignature, signature, StringComparison.Ordinal))
                    {
                        content = BuildLocalToolErrorJson("DUPLICATE_FAILED_CALL", "与刚失败的调用 name 和 arguments 完全重复，本地已短路未重复执行。");
                    }
                    else
                    {
                        long toolStart = Environment.TickCount64;
                        ApplyEditExecutionOutcome outcome = await _editExecutor.ExecuteAsync(
                            arguments,
                            call.Id,
                            Session.SourceNoteRelativePath,
                            Session.HasSourceSelection && (!IsReviewMode || allowReviewApplyEdit),
                            token).ConfigureAwait(false);
                        content = outcome.ResultJson;
                        receiptJson = outcome.Receipt != null
                            ? JsonSerializer.Serialize(outcome.Receipt, ToolJsonOptions)
                            : null;
                        Logger?.Log(AppLogLevel.Info, $"工具 {name} 完成：耗时 {Environment.TickCount64 - toolStart}ms，成功={outcome.AllSucceeded}，参数长度={arguments.Length}");
                    }
                }
                else
                {
                    content = BuildLocalToolErrorJson("UNKNOWN_TOOL", $"不支持的工具名称：{name}");
                }

                bool failed = IsToolFailureResult(content);
                if (failed)
                {
                    batchHadFailure = true;
                    batchLastFailedSignature = signature;
                }

                var toolMsg = new ChatMessageData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SessionId = SessionId,
                    Role = ChatRoles.Tool,
                    Content = content,
                    ToolCallId = call.Id,
                    ToolReceiptJson = receiptJson,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Sequence = 0
                };
                createdToolMessageId = toolMsg.Id;
                resultsByCallId[call.Id] = toolMsg;

                if (receiptJson != null && bubble != null)
                {
                    ApplyEditReceiptData? receiptData = JsonSerializer.Deserialize<ApplyEditReceiptData>(receiptJson, ToolJsonOptions);
                    if (receiptData != null)
                    {
                        _liveUndoableToolMessageIds.Add(createdToolMessageId);
                        string capturedToolMessageId = createdToolMessageId;
                        var receiptVm = new ApplyReceiptViewModel(receiptData, true, _ => UndoReceiptByIdAsync(capturedToolMessageId))
                        {
                            SourceToolMessageId = capturedToolMessageId
                        };
                        await WorkspaceViewModel.RunOnUiAsync(() =>
                        {
                            bubble.ApplyReceipts.Add(receiptVm);
                            bubble.NotifyReceiptsChanged();
                        });
                    }
                }
            }

            if (batchHadFailure)
            {
                consecutiveFailures++;
                lastFailedSignature = batchLastFailedSignature;
            }
            else if (resultsByCallId.Count > 0)
            {
                consecutiveFailures = 0;
                lastFailedSignature = null;
            }

            if (pendingAskCalls.Count > 0 && !budgetStopped)
            {
                _deferredToolResultsByCallId.Clear();
                foreach (KeyValuePair<string, ChatMessageData> pair in resultsByCallId)
                {
                    _deferredToolResultsByCallId[pair.Key] = pair.Value;
                }

                await WorkspaceViewModel.RunOnUiAsync(() =>
                {
                    if (bubble != null)
                    {
                        bubble.AskUserCard = AskUserCardViewModel.CreatePending(pendingAskCalls, () => CanInteract, SubmitAskUserCardAsync);
                    }
                    NoticeText = "等待你的选择";
                    NotifyPanelSpecificState();
                });
                await PersistSessionAsync();
                return new AgentLoopRunResult(string.Empty, PausedForAskUser: true);
            }

            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                InsertToolMessagesAfterAssistantOnUi(assistant, normalizedCalls, resultsByCallId, fillMissingWithSkipped: false);
                if (bubble != null)
                {
                    bubble.NotifyReceiptsChanged();
                }
                NotifyPanelSpecificState();
            });
            _deferredToolResultsByCallId.Clear();
            await PersistSessionAsync();

            if (reviewRoundCompleted)
            {
                await WorkspaceViewModel.RunOnUiAsync(() =>
                {
                    RebuildMessageItemsOnUi();
                    NoticeText = ReviewState.Issues.Count == 0 && ReviewState.CurrentView == ReviewViewKinds.Summary
                        ? ReviewFirstRoundNoIssuesNotice
                        : "本轮审计意见已生成，请逐项选择同意、不同意或填写自定义回复。";
                    RefreshReviewUiOnUi();
                });
                await PersistSessionAsync();
                return new AgentLoopRunResult(lastAssistantText, PausedForReview: true);
            }

            if (modeContextInvalidated || (!reviewSessionTurn && ExpansionModes.IsReview(Session.ExpansionMode)))
            {
                await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = "会话模式上下文已变化，已阻止跨模式写回并停止本次工具循环。");
                await PersistSessionAsync();
                return new AgentLoopRunResult(lastAssistantText, Aborted: true);
            }

            if (budgetStopped || steps >= maxSteps || outputTokens >= tokenBudget || consecutiveFailures > retryLimit)
            {
                await WorkspaceViewModel.RunOnUiAsync(() => NoticeText = BudgetStopNotice);
                RefreshWorkflowSummary();
                await PersistSessionAsync();
                return new AgentLoopRunResult(lastAssistantText, BudgetStopped: true);
            }
        }
    }

    public async Task SubmitAskUserCardAsync(AskUserCardViewModel card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (IsReviewMode)
        {
            NoticeText = "AI 审计会话不使用扩写提问卡，请在审计问题卡片上操作。";
            return;
        }
        if (IsGenerating || card.IsCollapsed || !card.CanSubmit)
        {
            if (!card.CanSubmit && !card.IsCollapsed)
            {
                NoticeText = "请先满足各问题的选择数量要求后再提交。";
            }
            return;
        }

        ModelProfile? profile = GetValidatedActiveProfile();
        if (profile == null) return;

        ChatMessageData? assistant = FindAssistantForAskCard(card.AskToolCalls);
        if (assistant == null)
        {
            NoticeText = "未找到对应的提问消息，可能已被编辑截断。";
            return;
        }

        Dictionary<string, string> answers = card.BuildAnswerJsonByToolCallId();
        var answerMessages = new Dictionary<string, ChatMessageData>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, string> pair in answers)
        {
            answerMessages[pair.Key] = new ChatMessageData
            {
                Id = Guid.NewGuid().ToString("N"),
                SessionId = SessionId,
                Role = ChatRoles.Tool,
                Content = pair.Value,
                ToolCallId = pair.Key,
                CreatedAt = DateTimeOffset.UtcNow
            };
        }

        bool started = await StartExclusiveTurnAsync(async token =>
        {
            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                InsertToolMessagesAfterAssistantOnUi(assistant, assistant.ToolCalls, answerMessages, fillMissingWithSkipped: false, extraFallback: _deferredToolResultsByCallId);
                card.MarkSubmitted();
                ErrorText = string.Empty;
                NoticeText = string.Empty;
                NotifyPanelSpecificState();
            });
            _deferredToolResultsByCallId.Clear();
            await PersistSessionAsync();
            await ContinueAfterAskUserAsync(profile, assistant, token);
        });
        if (!started && !IsReviewMode)
        {
            NoticeText = "当前已有正在执行的生成任务，未重复提交提问卡。";
        }
    }

    private async Task SkipPendingAskUserCardOnUiAsync()
    {
        AskUserCardViewModel? card = PendingAskUserCard;
        if (card == null) return;
        ChatMessageData? assistant = FindAssistantForAskCard(card.AskToolCalls);
        if (assistant != null)
        {
            var skipped = new Dictionary<string, ChatMessageData>(StringComparer.Ordinal);
            foreach (ToolCallInfo call in assistant.ToolCalls)
            {
                if (!_deferredToolResultsByCallId.ContainsKey(call.Id))
                {
                    skipped[call.Id] = new ChatMessageData
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        SessionId = SessionId,
                        Role = ChatRoles.Tool,
                        Content = ToolCallHistorySanitizer.BuildSkippedToolResultJson(),
                        ToolCallId = call.Id,
                        CreatedAt = DateTimeOffset.UtcNow
                    };
                }
            }

            await WorkspaceViewModel.RunOnUiAsync(() =>
            {
                InsertToolMessagesAfterAssistantOnUi(assistant, assistant.ToolCalls, skipped, fillMissingWithSkipped: true, extraFallback: _deferredToolResultsByCallId);
                card.MarkSkipped();
                NotifyPanelSpecificState();
            });
        }

        _deferredToolResultsByCallId.Clear();
        await PersistSessionAsync();
    }

    private ChatMessageData? FindAssistantForAskCard(IReadOnlyList<ToolCallInfo> askCalls)
    {
        var ids = askCalls.Select(c => c.Id).ToHashSet(StringComparer.Ordinal);
        return Session.Messages
            .Where(m => m.IsAssistant && m.ToolCalls.Any(t => ids.Contains(t.Id)))
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefault();
    }

    private void InsertToolMessagesAfterAssistantOnUi(
        ChatMessageData assistant,
        IReadOnlyList<ToolCallInfo> orderedCalls,
        IReadOnlyDictionary<string, ChatMessageData> primaryResults,
        bool fillMissingWithSkipped,
        Dictionary<string, ChatMessageData>? extraFallback = null)
    {
        List<ChatMessageData> existingFollowing = GetFollowingToolMessages(assistant);
        var existingByCallId = existingFollowing
            .Where(m => m.ToolCallId != null)
            .GroupBy(m => m.ToolCallId!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var block = new List<ChatMessageData>();
        foreach (ToolCallInfo call in orderedCalls)
        {
            ChatMessageData? chosen = null;
            if (primaryResults.TryGetValue(call.Id, out ChatMessageData? primary))
            {
                chosen = primary;
            }
            else if (extraFallback != null && extraFallback.TryGetValue(call.Id, out ChatMessageData? deferred))
            {
                chosen = deferred;
            }
            else if (existingByCallId.TryGetValue(call.Id, out ChatMessageData? existing))
            {
                chosen = existing;
            }

            if (chosen == null)
            {
                chosen = new ChatMessageData
                {
                    Id = Guid.NewGuid().ToString("N"),
                    SessionId = SessionId,
                    Role = ChatRoles.Tool,
                    Content = fillMissingWithSkipped ? ToolCallHistorySanitizer.BuildSkippedToolResultJson() : ToolCallHistorySanitizer.CancelledToolResultJson,
                    ToolCallId = call.Id,
                    CreatedAt = DateTimeOffset.UtcNow
                };
            }

            chosen.ToolCallId = call.Id;
            chosen.Role = ChatRoles.Tool;
            chosen.SessionId = SessionId;
            block.Add(chosen);
        }

        foreach (ChatMessageData old in existingFollowing)
        {
            Session.Messages.Remove(old);
        }

        int insertIndex = Session.Messages.IndexOf(assistant);
        if (insertIndex < 0) insertIndex = Math.Max(0, Session.Messages.Count - 1);
        Session.Messages.InsertRange(insertIndex + 1, block);

        var orderedAll = Session.Messages.ToList();
        for (int i = 0; i < orderedAll.Count; i++)
        {
            orderedAll[i].Sequence = i + 1;
        }

        OnPropertyChanged(nameof(PendingAskUserCard));
    }

    private List<ChatMessageData> GetFollowingToolMessages(ChatMessageData assistant)
    {
        var ordered = Session.Messages.OrderBy(m => m.Sequence).ToList();
        int idx = ordered.FindIndex(m => m.Id == assistant.Id);
        var list = new List<ChatMessageData>();
        if (idx < 0) return list;
        for (int i = idx + 1; i < ordered.Count && ordered[i].Role == ChatRoles.Tool; i++)
        {
            list.Add(ordered[i]);
        }
        return list;
    }

    private List<string> GetUnansweredToolCallIds(ChatMessageData assistant)
    {
        var answered = GetFollowingToolMessages(assistant)
            .Where(t => t.ToolCallId != null)
            .Select(t => t.ToolCallId!)
            .ToHashSet(StringComparer.Ordinal);
        return assistant.ToolCalls.Where(c => !answered.Contains(c.Id)).Select(c => c.Id).ToList();
    }

    private bool IsPendingAskUserAssistant(ChatMessageData assistant)
    {
        ChatMessageData? lastIncomplete = Session.Messages
            .Where(m => m.IsAssistant && m.ToolCalls.Count > 0 && GetUnansweredToolCallIds(m).Count > 0)
            .OrderByDescending(m => m.Sequence)
            .FirstOrDefault();
        return lastIncomplete != null && lastIncomplete.Id == assistant.Id;
    }

    private async Task EnsureRestoredToolHistoryCleanAsync()
    {
        bool changed = false;
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            ChatMessageData? lastIncomplete = Session.Messages
                .Where(m => m.IsAssistant && m.ToolCalls.Count > 0 && GetUnansweredToolCallIds(m).Count > 0)
                .OrderByDescending(m => m.Sequence)
                .FirstOrDefault();
            if (lastIncomplete != null)
            {
                var missing = GetUnansweredToolCallIds(lastIncomplete).ToHashSet(StringComparer.Ordinal);
                bool hasMissingAsk = lastIncomplete.ToolCalls.Any(c => missing.Contains(c.Id) && c.Function.Name == ExpansionToolSchemas.AskUserToolName);
                if (!hasMissingAsk)
                {
                    InsertToolMessagesAfterAssistantOnUi(lastIncomplete, lastIncomplete.ToolCalls, new Dictionary<string, ChatMessageData>(), fillMissingWithSkipped: false);
                    changed = true;
                }
            }

            if (changed)
            {
                RebuildMessageItemsOnUi();
            }
        });

        if (changed)
        {
            await PersistSessionAsync();
        }
    }

    private async Task UndoReceiptByIdAsync(string toolMessageId)
    {
        ChatMessageData? toolMsg = Session.Messages.FirstOrDefault(m => m.Id == toolMessageId)
            ?? _deferredToolResultsByCallId.Values.FirstOrDefault(m => m.Id == toolMessageId);
        if (toolMsg?.ToolReceiptJson == null) return;

        ApplyEditReceiptData? data = JsonSerializer.Deserialize<ApplyEditReceiptData>(toolMsg.ToolReceiptJson, ToolJsonOptions);
        if (data == null) return;

        var (success, message) = await _editExecutor.UndoReceiptAsync(data);
        if (success)
        {
            toolMsg.ToolReceiptJson = JsonSerializer.Serialize(data, ToolJsonOptions);
            foreach (ChatMessageItemViewModel item in Messages)
            {
                foreach (ApplyReceiptViewModel rvm in item.ApplyReceipts.Where(r => r.SourceToolMessageId == toolMessageId))
                {
                    rvm.Data.IsUndone = true;
                    rvm.RefreshUndoState();
                }
            }

            NoticeText = message;
            await PersistSessionAsync();
        }
        else
        {
            NoticeText = message;
        }
    }

    private async Task FinalizeCancelledToolTurnAssistantAsync(ChatMessageData assistant, ChatMessageItemViewModel? bubble, string partialText)
    {
        await WorkspaceViewModel.RunOnUiAsync(() =>
        {
            if (!string.IsNullOrEmpty(partialText))
            {
                assistant.Content = partialText;
                assistant.ToolCalls = new List<ToolCallInfo>();
                assistant.IsStopped = true;
                if (!Session.Messages.Contains(assistant))
                {
                    Session.Messages.Add(assistant);
                }
                if (bubble != null)
                {
                    bubble.Content = partialText;
                    bubble.IsStopped = true;
                    bubble.ReloadFromModel();
                }
            }
            else if (bubble != null)
            {
                Messages.Remove(bubble);
                Session.Messages.RemoveAll(m => m.Id == assistant.Id);
            }

            NoticeText = "已停止生成";
            NotifyPanelSpecificState();
        });

        if (!string.IsNullOrEmpty(partialText))
        {
            await PersistSessionAsync();
        }
    }

    private Task RemoveTransientBubbleAsync(ChatMessageItemViewModel? bubble)
        => WorkspaceViewModel.RunOnUiAsync(() =>
        {
            if (bubble != null)
            {
                Messages.Remove(bubble);
                Session.Messages.RemoveAll(m => m.Id == bubble.Id);
            }
        });

    private static string ReadLocalStreamText(StringBuilder builder)
    {
        lock (builder)
        {
            return builder.ToString();
        }
    }

    internal static int EstimateOutputTokens(string? content, IReadOnlyList<ToolCallInfo> toolCalls)
    {
        // 估算规则：中文/CJK 字符按约 1 token/字计，其余拉丁、JSON 标点与空白字符按约每 3 个字符 1 token 计。
        long cjk = 0;
        long other = 0;

        void Count(string? text)
        {
            if (string.IsNullOrEmpty(text)) return;
            foreach (char ch in text)
            {
                if (ch >= '\u2e80' && ch <= '\u9fff') cjk++;
                else other++;
            }
        }

        Count(content);
        foreach (ToolCallInfo call in toolCalls)
        {
            Count(call.Function.Name);
            Count(call.Function.Arguments);
        }

        return (int)Math.Min(int.MaxValue, cjk + (other + 2) / 3);
    }

    private static bool IsToolFailureResult(string content)
    {
        try
        {
            if (JsonNode.Parse(content) is JsonObject obj
                && obj["success"] is JsonValue v
                && v.TryGetValue<bool>(out bool ok))
            {
                return !ok;
            }
        }
        catch (JsonException)
        {
        }

        return false;
    }

    private static string BuildLocalToolErrorJson(string code, string message)
        => JsonSerializer.Serialize(new { success = false, error_code = code, message }, ToolJsonOptions);

    private void NotifyUnknownFileMentions(string assistantText, IReadOnlyList<ReferenceSnapshot> effectiveReferences)
    {
        if (string.IsNullOrWhiteSpace(assistantText) || NoticeText.Length > 0) return;
        var known = effectiveReferences.Select(r => r.NoteFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Session.SourceNoteRelativePath))
        {
            known.Add(Path.GetFileName(Session.SourceNoteRelativePath));
        }

        foreach (Match match in Regex.Matches(assistantText, @"[A-Za-z0-9_\-一-鿿]+\.md"))
        {
            if (!known.Contains(match.Value))
            {
                NoticeText = $"提示：回复中提到的“{match.Value}”不在本轮检索参考文件名中，请核对来源。";
                return;
            }
        }
    }
}
