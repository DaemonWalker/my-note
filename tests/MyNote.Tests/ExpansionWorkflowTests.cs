using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionWorkflowTests
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    [Fact]
    public void IntentAnalyzer_ExplicitInferredAndRoute_UsePurposeAndComplexityWithLengthOnlyAuxiliary()
    {
        var explicitResult = ExpansionIntentAnalyzer.Analyze(
            "缓存击穿是热点 key 失效时大量请求打到数据库。",
            "面向初学者解释概念、补充反例并说明适用边界，用表格对比",
            ExpansionModes.Auto,
            referenceNotesEnabled: true);
        Assert.Equal(ExpansionSpecSources.Explicit, explicitResult.Spec.Source);
        Assert.Equal("初学者", explicitResult.Spec.Audience);
        Assert.Contains(ExpansionFocusKeys.ConceptExplanation, explicitResult.Spec.ContentFocus);
        Assert.Contains(ExpansionFocusKeys.ExampleOrCounterexample, explicitResult.Spec.ContentFocus);
        Assert.Contains(ExpansionFocusKeys.Boundary, explicitResult.Spec.ContentFocus);
        Assert.Equal("comparison_table", explicitResult.Spec.OutputForm);
        Assert.Equal(ExpansionExecutionModes.Lightweight, explicitResult.ExecutionMode);

        var inferred = ExpansionIntentAnalyzer.Analyze(
            "缓存击穿是热点 key 失效时大量请求打到数据库，互斥锁与逻辑过期是常见缓解手段。",
            "",
            ExpansionModes.Auto,
            referenceNotesEnabled: true);
        Assert.Equal(ExpansionSpecSources.Inferred, inferred.Spec.Source);
        Assert.NotEmpty(inferred.Spec.Assumptions);
        Assert.True(inferred.Spec.AllowResearch);
        Assert.False(string.IsNullOrWhiteSpace(inferred.Spec.Purpose));

        string longLowComplexity = new string('长', 1500) + " 一段普通背景材料";
        var longAnalysis = ExpansionIntentAnalyzer.Analyze(longLowComplexity, "请看看", ExpansionModes.Auto);
        Assert.True(longAnalysis.ComplexityScore < 4);
        Assert.Equal(ExpansionExecutionModes.Lightweight, longAnalysis.ExecutionMode);

        var complexAnalysis = ExpansionIntentAnalyzer.Analyze(
            "分布式事务材料",
            "请用完整工作流系统梳理分布式事务，做逻辑推导、方案对比、实践步骤与事实核验",
            ExpansionModes.Auto);
        Assert.Equal(ExpansionExecutionModes.SimplifiedFull, complexAnalysis.ExecutionMode);
        Assert.True(complexAnalysis.ComplexityScore >= 3);

        var perTaskAnalysis = ExpansionIntentAnalyzer.Analyze(
            "分布式事务材料",
            "请用完整工作流逐任务执行系统梳理分布式事务，做逻辑推导、方案对比与实践步骤",
            ExpansionModes.Auto);
        Assert.Equal(ExpansionExecutionModes.Full, perTaskAnalysis.ExecutionMode);

        var noResearch = ExpansionIntentAnalyzer.Analyze("概念原文", "仅凭原文解释，不要参考其他笔记", ExpansionModes.Auto);
        Assert.False(noResearch.Spec.AllowResearch);

        Assert.Empty(ExpansionIntentAnalyzer.FindMaterialAmbiguities("请直接面向初学者解释，不用问，加两个例子"));
        Assert.NotEmpty(ExpansionIntentAnalyzer.FindMaterialAmbiguities("受众不确定，面向初学者还是专家？"));
    }

    [Fact]
    public void PlanRuntime_SupportsDependenciesParallelWavesRetryLimitsAndLocalAdjustmentsPreservingArtifacts()
    {
        var plan = new ExpansionPlan
        {
            Goal = "测试 DAG",
            Tasks = new List<ExpansionPlanTask>
            {
                new() { Id = "a", Objective = "根任务A", MaxRetries = 1, ParallelGroup = "roots" },
                new() { Id = "b", Objective = "根任务B", MaxRetries = 1, ParallelGroup = "roots" },
                new() { Id = "c", Objective = "下游任务C", Dependencies = new List<string> { "a", "b" }, MaxRetries = 0 }
            }
        };
        ExpansionPlanRuntime.RefreshReadiness(plan);
        Assert.Equal(ExpansionPlanStatuses.Ready, plan.FindTask("a")!.Status);
        Assert.Equal(ExpansionPlanStatuses.Ready, plan.FindTask("b")!.Status);
        Assert.Equal(ExpansionPlanStatuses.Pending, plan.FindTask("c")!.Status); // 依赖未完成时保持 pending

        var waveProbe = plan.Clone();
        waveProbe.FindTask("a")!.Status = ExpansionPlanStatuses.Pending;
        waveProbe.FindTask("b")!.Status = ExpansionPlanStatuses.Pending;
        waveProbe.FindTask("c")!.Status = ExpansionPlanStatuses.Pending;
        waveProbe.FindTask("c")!.Dependencies = new List<string> { "a" };
        List<List<ExpansionPlanTask>> initialWaves = ExpansionPlanRuntime.GetParallelWaves(waveProbe);
        Assert.Equal(2, initialWaves.Count);
        Assert.Equal(new[] { "a", "b" }, initialWaves[0].Select(t => t.Id).OrderBy(x => x).ToArray());
        Assert.Equal("c", Assert.Single(initialWaves[1]).Id);

        Assert.True(ExpansionPlanRuntime.TryMarkRunning(plan, "a"));
        ExpansionPlanRuntime.MarkCompleted(plan, "a", new ExpansionTaskArtifact { Content = "产物A", SourceKind = ContentSourceKinds.Original });
        ExpansionPlanRuntime.MarkCompleted(plan, "b", new ExpansionTaskArtifact { Content = "产物B", SourceKind = ContentSourceKinds.Researched, Sources = new List<string> { "ref.md" } });
        Assert.Equal(ExpansionPlanStatuses.Ready, plan.FindTask("c")!.Status);

        List<List<ExpansionPlanTask>> waves = ExpansionPlanRuntime.GetParallelWaves(plan);
        Assert.Single(waves);
        Assert.Single(waves[0]);
        Assert.Equal("c", waves[0][0].Id);

        var retryPlan = new ExpansionPlan
        {
            Tasks = new List<ExpansionPlanTask> { new() { Id = "r", Objective = "重试任务", MaxRetries = 1, Status = ExpansionPlanStatuses.Running } }
        };
        Assert.True(ExpansionPlanRuntime.RecordFailure(retryPlan, "r", "第一次失败"));
        Assert.Equal(ExpansionPlanStatuses.Ready, retryPlan.FindTask("r")!.Status);
        Assert.False(ExpansionPlanRuntime.RecordFailure(retryPlan, "r", "第二次失败"));
        Assert.Equal(ExpansionPlanStatuses.Failed, retryPlan.FindTask("r")!.Status);
        Assert.Equal(2, retryPlan.FindTask("r")!.RetryCount);

        ExpansionPlanRuntime.MarkCompleted(plan, "c", new ExpansionTaskArtifact { Content = "产物C", SourceKind = ContentSourceKinds.Inferred });
        Assert.True(ExpansionPlanRuntime.AddTasks(plan, new[]
        {
            new ExpansionPlanTask { Id = "d", Objective = "新增独立任务D", Dependencies = new List<string> { "a" }, MaxRetries = 1 }
        }));
        Assert.Equal("产物A", plan.FindTask("a")!.Artifact!.Content);
        Assert.Equal("产物C", plan.FindTask("c")!.Artifact!.Content);
        Assert.Equal(ExpansionPlanStatuses.Ready, plan.FindTask("d")!.Status);

        var adjusted = plan.FindTask("b")!.Clone();
        adjusted.Objective = "局部调整后的B目标";
        Assert.True(ExpansionPlanRuntime.AdjustTasks(plan, new[] { adjusted }));
        Assert.Equal("产物A", plan.FindTask("a")!.Artifact!.Content);
        Assert.Equal(ExpansionPlanStatuses.Completed, plan.FindTask("a")!.Status);
        Assert.Equal(ExpansionPlanStatuses.Pending, plan.FindTask("c")!.Status); // 依赖 B，需同步更新
        Assert.Null(plan.FindTask("d")!.Dependencies.FirstOrDefault(x => x == "b"));
        Assert.Equal(ExpansionPlanStatuses.Ready, plan.FindTask("d")!.Status); // 不受 B 调整影响

        ExpansionPlan beforeInvalid = plan.Clone();
        ExpansionPlanTask cyclicA = plan.FindTask("a")!.Clone();
        cyclicA.Dependencies = new List<string> { "d" }; // d 依赖 a，构成环
        Assert.False(ExpansionPlanRuntime.AdjustTasks(plan, new[] { cyclicA }));
        Assert.True(ExpansionPlanRuntime.Validate(plan, out _));
        Assert.Equal(beforeInvalid.Tasks.Select(t => t.Objective), plan.Tasks.Select(t => t.Objective));

        var cyclic = new ExpansionPlan
        {
            Tasks = new List<ExpansionPlanTask>
            {
                new() { Id = "n1", Objective = "1", Dependencies = new List<string> { "n3" } },
                new() { Id = "n2", Objective = "2", Dependencies = new List<string> { "n1" } },
                new() { Id = "n3", Objective = "3", Dependencies = new List<string> { "n2" } }
            }
        };
        ExpansionPlanRuntime.SanitizeDependencies(cyclic);
        Assert.True(ExpansionPlanRuntime.Validate(cyclic, out _));
        Assert.True(cyclic.Tasks.Sum(t => t.Dependencies.Count) >= 2); // 只断必要的一条环边
        Assert.NotEmpty(ExpansionPlanRuntime.GetParallelWaves(cyclic));
    }

    [Fact]
    public void Reviewer_ChecksTenDimensionsProvenanceToneAndLocalIssueSeverity()
    {
        var spec = new ExpansionSpec { ContentFocus = new List<string> { ExpansionFocusKeys.ExampleOrCounterexample } };
        Assert.Equal(10, ExpansionReviewer.Dimensions.Count);
        Assert.Contains("意图符合", ExpansionReviewer.Dimensions);
        Assert.Contains("术语", ExpansionReviewer.Dimensions);
        Assert.Contains("来源", ExpansionReviewer.Dimensions);
        Assert.Contains("口吻", ExpansionReviewer.Dimensions);

        ExpansionReviewState toneReview = ExpansionReviewer.Review(new ExpansionSpec(), "原笔记认为缓存一定一致，参考笔记可知结论成立。", iteration: 1, maxIterations: 1);
        Assert.Contains(toneReview.Issues, i => i.Dimension == "口吻" && i.Severity == ExpansionReviewSeverities.Major);

        ExpansionReviewState review = ExpansionReviewer.Review(spec, "这是一段没有例证的解释性文字，长度足够超过三十个字符以便触发本地检查。", new ExpansionPlan
        {
            Tasks = new List<ExpansionPlanTask> { new() { Id = "s1", Objective = "正文", Kind = "section" } }
        });
        Assert.False(review.Passed);
        Assert.Contains(review.Issues, i => i.Severity == ExpansionReviewSeverities.Major && i.Dimension == "完整");

        ExpansionReviewState webClaim = ExpansionReviewer.Review(spec, "我已完成联网搜索，并查到最新结果。示例：A。", iteration: 2, maxIterations: 2);
        Assert.Contains(webClaim.Issues, i => i.Severity == ExpansionReviewSeverities.Blocker && i.Description.Contains("联网"));

        var artifact = ExpansionWorkflowPlanner.ParseTaskArtifact(
            "{\"content\":\"研究结论\",\"sourceKind\":\"researched\",\"sources\":[\"伪造来源.md\"]}",
            new HashSet<string>(new[] { "真实笔记.md" }, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(ContentSourceKinds.Inferred, artifact.SourceKind);
        Assert.Empty(artifact.Sources);
    }

    [AvaloniaFact]
    public async Task Lightweight_InfersExplicitSpecWithoutPlan_PersistsAndInjectsSpecAndSelfCheckPrompt()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Search.DefaultItems.Add(FakeSemanticSearchService.MakeItem("2026-12/ref.md", "ref", 0, 30, "本地缓存参考原文片段", 0.9));

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "面向初学者解释什么是死锁，补充示例与反例，说明适用边界";
        await vm.SendAsync();

        Assert.Equal(ExpansionExecutionModes.Lightweight, vm.CurrentSessionData.ExecutionMode);
        Assert.Null(vm.CurrentSessionData.ExpansionPlan);
        Assert.Null(vm.CurrentSessionData.ExpansionOutline);
        Assert.NotNull(vm.CurrentSessionData.ExpansionSpec);
        Assert.Equal("初学者", vm.CurrentSessionData.ExpansionSpec!.Audience);
        Assert.Equal(ExpansionSpecSources.Explicit, vm.CurrentSessionData.ExpansionSpec.Source);
        Assert.Contains(ExpansionFocusKeys.ConceptExplanation, vm.CurrentSessionData.ExpansionSpec.ContentFocus);
        Assert.Contains(ExpansionFocusKeys.ExampleOrCounterexample, vm.CurrentSessionData.ExpansionSpec.ContentFocus);
        Assert.Contains(ExpansionFocusKeys.Boundary, vm.CurrentSessionData.ExpansionSpec.ContentFocus);
        Assert.NotEmpty(vm.CurrentSessionData.ExpansionSpec.Assumptions);
        Assert.NotNull(vm.CurrentSessionData.ExpansionReview);
        Assert.Equal(1, ctx.Chat.CallCount);
        Assert.Equal(0, ctx.Search.CallCount); // 纯输入不做全库检索
        string turnUserContent = ctx.Chat.Requests[0].Messages.Last(m => m.Role == "user").Content;
        Assert.Contains("本轮 ExpansionSpec", turnUserContent);
        Assert.Contains("轻量模式", turnUserContent);
        Assert.Contains("original", ctx.Chat.Requests[0].Messages[0].Content);
        Assert.Contains("【笔记正文口吻契约】", ctx.Chat.Requests[0].Messages[0].Content);
        Assert.DoesNotContain("本地缓存参考原文片段", turnUserContent);
        Assert.Contains("轻量自检", vm.WorkflowSummaryText);

        using var ctx2 = await M5TestContext.CreateAsync();
        await ctx2.AddProfileAsync();
        ctx2.Search.DefaultItems.Add(FakeSemanticSearchService.MakeItem("2026-12/ref.md", "ref", 0, 30, "不应注入的参考片段XYZ", 0.9));
        ExpansionChatViewModel vm2 = ctx2.NewExpansionVm();
        await vm2.InitializeAsync();
        vm2.InputPrompt = "只根据原文解释这个概念，不要参考其他笔记";
        await vm2.SendAsync();
        Assert.False(vm2.CurrentSessionData.ExpansionSpec!.AllowResearch);
        Assert.DoesNotContain("不应注入的参考片段XYZ", string.Concat(ctx2.Chat.Requests[0].Messages.Select(m => m.Content)));

        ChatSessionData persisted = await ctx.Store.LoadSessionAsync(ChatSessionIds.Expansion);
        Assert.NotNull(persisted.ExpansionSpec);
        Assert.Equal(ExpansionSpecSources.Explicit, persisted.ExpansionSpec!.Source);
        Assert.Null(persisted.ExpansionPlan);
    }

    [AvaloniaFact]
    public async Task MaterialAmbiguity_UsesNativeAskCard_PausesThenConfirmsAcrossRestart()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ExpansionChatViewModel vm1 = ctx.NewExpansionVm();
        await vm1.InitializeAsync();
        vm1.InputPrompt = "请扩写缓存超时机制，受众不确定：面向初学者还是专家？";
        await vm1.SendAsync();

        Assert.Equal(0, ctx.Chat.CallCount);
        Assert.False(vm1.IsGenerating);
        Assert.Equal("等待你的选择", vm1.NoticeText);
        Assert.Equal(ExpansionChatViewModel.StageSpecClarification, vm1.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.NotNull(vm1.PendingAskUserCard);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        AskUserCardViewModel card = vm2.PendingAskUserCard!;
        Assert.NotNull(card);
        card.Questions[0].Options[1].IsSelected = true;
        await vm2.SubmitAskUserCardAsync(card);

        Assert.Equal(1, ctx.Chat.CallCount);
        Assert.Equal(ExpansionSpecSources.Confirmed, vm2.CurrentSessionData.ExpansionSpec!.Source);
        Assert.Equal("有经验读者", vm2.CurrentSessionData.ExpansionSpec.Audience);
        string resumeUserContent = ctx.Chat.Requests[0].Messages.Last(m => m.Role == "user").Content;
        Assert.Contains("confirmed", resumeUserContent);
        Assert.Contains("有经验读者", resumeUserContent);
        Assert.Null(vm2.PendingAskUserCard);

        List<ChatMessage> built = ChatPromptBuilder.BuildChatMessages(vm2.CurrentSessionData, Array.Empty<ReferenceSnapshot>(), "sys");
        Assert.Equal(built.Count, ToolCallHistorySanitizer.Sanitize(built).Count);
    }

    [AvaloniaFact]
    public async Task FullWorkflow_ExecutesPlanLocalResearchOutlineParallelWaveWritingReviewAndLocalRevision()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Search.DefaultItems.Add(FakeSemanticSearchService.MakeItem(
            "2026-12/缓存资料.md", "缓存资料", 0, 50, "本地缓存一致性资料：写回与失效策略的真实权衡片段", 0.95));

        var executions = new Dictionary<string, int>(StringComparer.Ordinal);
        int outlineCalls = 0;
        int synthesisCalls = 0;
        int reviewCalls = 0;
        string? taskCUpstreamPrompt = null;

        ctx.Chat.Handler = (index, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanPhaseMarker, StringComparison.Ordinal))
            {
                return Task.FromResult(TextResult("""
                    {"goal":"讲清缓存一致性","tasks":[
                      {"id":"t-research","objective":"汇总本地缓存资料","dependencies":[],"inputs":[],"expectedOutput":"资料汇总","completionCriteria":["真实来源"],"boundaries":["不联网"],"maxRetries":0,"role":"researcher","kind":"research"},
                      {"id":"t-a","objective":"解释核心机制","dependencies":["t-research"],"inputs":["原文"],"expectedOutput":"机制正文","completionCriteria":["完整"],"boundaries":[],"maxRetries":1,"role":"writer","kind":"section","parallelGroup":"sections"},
                      {"id":"t-b","objective":"对比两种策略","dependencies":["t-research"],"inputs":["原文"],"expectedOutput":"对比正文","completionCriteria":["准确"],"boundaries":[],"maxRetries":1,"role":"writer","kind":"section","parallelGroup":"sections"},
                      {"id":"t-c","objective":"总结边界","dependencies":["t-a","t-b"],"inputs":["t-a","t-b"],"expectedOutput":"边界正文","completionCriteria":["收束"],"boundaries":[],"maxRetries":1,"role":"writer","kind":"section"}
                    ]}
                    """));
            }
            if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker, StringComparison.Ordinal))
            {
                outlineCalls++;
                return Task.FromResult(TextResult("""
                    {"title":"缓存一致性提纲","items":[
                      {"id":"s1","heading":"机制","purpose":"解释","taskIds":["t-a"],"keyPoints":["核心"],"sourceKinds":["original"]},
                      {"id":"s2","heading":"对比","purpose":"比较","taskIds":["t-b"],"keyPoints":["差异"],"sourceKinds":["inferred"]},
                      {"id":"s3","heading":"边界","purpose":"收束","taskIds":["t-c"],"keyPoints":["条件"],"sourceKinds":["inferred"]}
                    ]}
                    """));
            }
            if (lastUser.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal))
            {
                string id = ExtractTaskId(lastUser);
                executions[id] = executions.TryGetValue(id, out int n) ? n + 1 : 1;
                if (id == "t-c") taskCUpstreamPrompt = lastUser;
                return Task.FromResult(TextResult(JsonSerializer.Serialize(new
                {
                    content = $"产物-{id}-第{executions[id]}版：机制与推导正文完整。",
                    sourceKind = id == "t-a" ? "original" : "inferred",
                    sources = Array.Empty<string>()
                }, JsonOpts)));
            }
            if (lastUser.Contains(ExpansionChatViewModel.SynthesisPhaseMarker, StringComparison.Ordinal))
            {
                synthesisCalls++;
                return Task.FromResult(TextResult($"正文第{synthesisCalls}版：机制说明完整，包含示例与边界条件，逻辑连贯无重复。"));
            }
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal))
            {
                reviewCalls++;
                return Task.FromResult(TextResult(reviewCalls == 1
                    ? """{"passed":false,"score":60,"issues":[{"severity":"major","dimension":"完整","description":"对比论证不充分","taskIds":["t-b"],"action":"local_revision"}]}"""
                    : """{"passed":true,"score":95,"issues":[]}"""));
            }
            return Task.FromResult(TextResult("非预期请求"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用完整工作流逐任务执行系统梳理缓存一致性机制，面向工程师解释并对比方案，补充示例与边界";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(ExpansionExecutionModes.Full, vm.CurrentSessionData.ExecutionMode);
        Assert.Equal(ExpansionSpecSources.Explicit, vm.CurrentSessionData.ExpansionSpec!.Source);
        Assert.NotNull(vm.CurrentSessionData.ExpansionPlan);
        Assert.NotNull(vm.CurrentSessionData.ExpansionOutline);
        Assert.Equal("缓存一致性提纲", vm.CurrentSessionData.ExpansionOutline!.Title);
        Assert.All(vm.CurrentSessionData.ExpansionPlan!.Tasks, t => Assert.Equal(ExpansionPlanStatuses.Completed, t.Status));

        Assert.False(executions.ContainsKey("t-research")); // 研究任务由本地检索产物真实完成，不伪造 LLM 文本
        Assert.Equal(1, executions["t-a"]);       // 未受影响的并行任务产物保留
        Assert.Equal(2, executions["t-b"]);       // Reviewer 指出的目标任务被局部修订
        Assert.Equal(2, executions["t-c"]);       // 依赖 t-b 的下游任务同步刷新
        Assert.NotNull(taskCUpstreamPrompt);
        Assert.Contains("产物-t-a-第1版", taskCUpstreamPrompt);
        Assert.Contains("产物-t-b-第2版", taskCUpstreamPrompt);
        Assert.Equal(2, synthesisCalls);
        Assert.Equal(2, reviewCalls);
        Assert.True(vm.CurrentSessionData.ExpansionReview!.Passed);
        Assert.Equal(2, vm.CurrentSessionData.ExpansionReview.Iteration);
        Assert.Empty(vm.CurrentSessionData.ExpansionReview.UnresolvedIssues);

        Assert.Equal("正文第2版：机制说明完整，包含示例与边界条件，逻辑连贯无重复。", vm.Messages.Last().Content);
        Assert.DoesNotContain("未解决问题", vm.Messages.Last().Content);
        Assert.DoesNotContain("本地缓存一致性资料", ctx.Chat.Requests.First(r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker)).Messages[0].Content);
        Assert.Contains(vm.CurrentSessionData.ExpansionWorkflow.SourceRecords, s => s.SourceKind == ContentSourceKinds.Original);
        Assert.DoesNotContain(vm.CurrentSessionData.ExpansionWorkflow.SourceRecords, s => s.SourceKind == ContentSourceKinds.Researched); // 纯输入无本地参考研究来源

        // 修改 Outline 不强制重做 Plan，也不改变任务状态/产物修订号
        int planRevisionBefore = vm.CurrentSessionData.ExpansionPlan.Revision;
        int artifactRevisionBefore = vm.CurrentSessionData.ExpansionPlan.FindTask("t-a")!.Artifact!.Revision;
        var replacementOutline = vm.CurrentSessionData.ExpansionOutline.Clone();
        replacementOutline.Title = "只调整正文结构的新提纲";
        await vm.ApplyOutlineRevisionAsync(replacementOutline);
        Assert.Equal(planRevisionBefore, vm.CurrentSessionData.ExpansionPlan.Revision);
        Assert.Equal(artifactRevisionBefore, vm.CurrentSessionData.ExpansionPlan.FindTask("t-a")!.Artifact!.Revision);
        Assert.Equal("只调整正文结构的新提纲", vm.CurrentSessionData.ExpansionOutline.Title);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        Assert.Equal(ExpansionExecutionModes.Full, vm2.CurrentSessionData.ExecutionMode);
        Assert.Equal("请用完整工作流逐任务执行系统梳理缓存一致性机制，面向工程师解释并对比方案，补充示例与边界", vm2.CurrentSessionData.ExpansionSpec!.Purpose);
        Assert.Equal(4, vm2.CurrentSessionData.ExpansionPlan!.Tasks.Count);
        Assert.Equal("只调整正文结构的新提纲", vm2.CurrentSessionData.ExpansionOutline!.Title);
        Assert.True(vm2.CurrentSessionData.ExpansionReview!.Passed);
        Assert.Contains("完整流程", vm2.WorkflowSummaryText);
    }

    [AvaloniaFact]
    public async Task FullWorkflow_ReplanAddsTasksWithBoundedTaskRetry_WithoutRedoingUnrelatedCompletedTasks()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();

        int p1Calls = 0;
        int p2Calls = 0;
        int fixCalls = 0;
        int synthesisCalls = 0;
        int reviewCalls = 0;

        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanPhaseMarker)) return Task.FromResult(TextResult("""{"goal":"复杂论证扩写","tasks":[{"id":"p1","objective":"分析核心主张","dependencies":[],"inputs":[],"expectedOutput":"主张正文","completionCriteria":["有逻辑"],"boundaries":[],"maxRetries":1},{"id":"p2","objective":"分析反方条件","dependencies":[],"inputs":[],"expectedOutput":"反方正文","completionCriteria":["有边界"],"boundaries":[],"maxRetries":1}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker)) return Task.FromResult(TextResult("""{"title":"论证提纲","items":[{"id":"o1","heading":"主张","purpose":"","taskIds":["p1"],"keyPoints":[],"sourceKinds":["inferred"]},{"id":"o2","heading":"反方","purpose":"","taskIds":["p2"],"keyPoints":[],"sourceKinds":["inferred"]}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.TaskPhaseMarker))
            {
                if (lastUser.Contains("当前任务 id：p1", StringComparison.Ordinal))
                {
                    p1Calls++;
                    return Task.FromResult(TextResult("""{"content":"主张与推理链条分析正文。","sourceKind":"inferred","sources":[]}"""));
                }
                if (lastUser.Contains("当前任务 id：p2", StringComparison.Ordinal))
                {
                    p2Calls++;
                    return Task.FromResult(TextResult("""{"content":"反方条件与失效边界正文。","sourceKind":"inferred","sources":[]}"""));
                }
                fixCalls++;
                if (fixCalls == 1) return Task.FromResult(TextResult("   ")); // 触发 MaxRetries=1 内重试
                return Task.FromResult(TextResult("""{"content":"补齐缺口的构造示例：假设场景A下机制仍成立，用于说明边界。","sourceKind":"illustrative","sources":[]}"""));
            }
            if (lastUser.Contains(ExpansionChatViewModel.SynthesisPhaseMarker))
            {
                synthesisCalls++;
                return Task.FromResult(TextResult($"整合正文第{synthesisCalls}版：主张清晰、反例明确、示例完整，含实践步骤、前置条件与边界。"));
            }
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker))
            {
                reviewCalls++;
                return Task.FromResult(TextResult(reviewCalls == 1
                    ? """{"passed":false,"score":50,"issues":[{"severity":"blocker","dimension":"范围","description":"缺少独立落地场景模块","taskIds":[],"action":"replan"}]}"""
                    : """{"passed":true,"score":98,"issues":[]}"""));
            }
            return Task.FromResult(TextResult("意外请求"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用完整工作流逐任务执行系统论证这个技术方案的前提、逻辑、对比与实践条件";
        await vm.SendAsync();

        Assert.Empty(vm.ErrorText);
        Assert.Equal(1, p1Calls);
        Assert.Equal(1, p2Calls); // 动态新增任务不重跑无关已完成产物
        Assert.Equal(2, fixCalls); // 首次空产物本地结算失败并按 MaxRetries 自动重试一次
        Assert.Equal(2, reviewCalls);
        Assert.Equal(2, synthesisCalls);
        Assert.Equal(3, vm.CurrentSessionData.ExpansionPlan!.Tasks.Count);
        Assert.Equal(2, vm.CurrentSessionData.ExpansionPlan.Revision);
        Assert.Contains(vm.CurrentSessionData.ExpansionPlan.ChangeLog, s => s.Contains("动态新增任务"));
        ExpansionPlanTask fixTask = vm.CurrentSessionData.ExpansionPlan.Tasks.Single(t => t.Id.StartsWith("task-fix-", StringComparison.Ordinal));
        Assert.Equal(ExpansionPlanStatuses.Completed, fixTask.Status);
        Assert.Equal(1, fixTask.RetryCount);
        Assert.Equal(ContentSourceKinds.Illustrative, fixTask.Artifact!.SourceKind);
        Assert.Contains(vm.CurrentSessionData.ExpansionWorkflow.SourceRecords, s => s.SourceKind == ContentSourceKinds.Illustrative && s.TaskId == fixTask.Id);
        Assert.True(vm.CurrentSessionData.ExpansionReview!.Passed);
    }

    [AvaloniaFact]
    public async Task ReviewRetryCap_ReturnsBestDraftWithUnresolvedIssues_AndOnlyRevisesTargetTask()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();

        int p1Calls = 0;
        int p2Calls = 0;
        int reviewCalls = 0;
        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanPhaseMarker)) return Task.FromResult(TextResult("""{"goal":"概念扩写","tasks":[{"id":"p1","objective":"解释概念","dependencies":[],"inputs":[],"expectedOutput":"概念","completionCriteria":["准确"],"boundaries":[],"maxRetries":0},{"id":"p2","objective":"补充说明","dependencies":[],"inputs":[],"expectedOutput":"补充","completionCriteria":["完整"],"boundaries":[],"maxRetries":0}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker)) return Task.FromResult(TextResult("""{"title":"提纲","items":[{"id":"o1","heading":"概念","purpose":"","taskIds":["p1"],"keyPoints":[],"sourceKinds":["inferred"]},{"id":"o2","heading":"补充","purpose":"","taskIds":["p2"],"keyPoints":[],"sourceKinds":["inferred"]}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.TaskPhaseMarker))
            {
                if (lastUser.Contains("当前任务 id：p1")) { p1Calls++; return Task.FromResult(TextResult($"p1 概念解释第{p1Calls}版")); }
                p2Calls++;
                return Task.FromResult(TextResult("p2 补充说明"));
            }
            if (lastUser.Contains(ExpansionChatViewModel.SynthesisPhaseMarker))
                return Task.FromResult(TextResult(reviewCalls == 0 ? "第一版候选正文，包含示例与边界说明。" : $"第{reviewCalls}轮修订后候选正文，包含示例与边界说明。"));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker))
            {
                reviewCalls++;
                return Task.FromResult(TextResult("""{"passed":false,"score":40,"issues":[{"severity":"major","dimension":"准确","description":"引用数字缺少可靠来源","taskIds":["p1"],"action":"local_revision"}]}"""));
            }
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        vm.InputPrompt = "请用完整工作流逐任务执行解释这个概念并说明适用边界与示例";
        await vm.SendAsync();

        Assert.Equal(2, reviewCalls);
        Assert.Equal(2, p1Calls);
        Assert.Equal(1, p2Calls); // 局部修订上限内也只重跑目标任务
        Assert.False(vm.CurrentSessionData.ExpansionReview!.Passed);
        Assert.Equal(2, vm.CurrentSessionData.ExpansionReview.Iteration);
        Assert.Contains("引用数字缺少可靠来源", vm.CurrentSessionData.ExpansionReview.UnresolvedIssues);
        string finalText = vm.Messages.Last().Content;
        Assert.Contains(vm.CurrentSessionData.ExpansionWorkflow.BestDraft, finalText);
        Assert.Contains("未解决问题", finalText);
        Assert.Contains("引用数字缺少可靠来源", finalText);
        Assert.Contains(ExpansionChatViewModel.ReviewCapNoticePrefix, vm.NoticeText);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ChatSessionData persisted = await store2.LoadSessionAsync(ChatSessionIds.Expansion);
        Assert.False(persisted.ExpansionReview!.Passed);
        Assert.NotEmpty(persisted.ExpansionReview.UnresolvedIssues);
    }

    [AvaloniaFact]
    public async Task LightweightCanUpgradeToFullWorkflow_WhenSelfReviewFindsComplexMultiGoalGap()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        int normalCalls = 0;
        int reviewCalls = 0;

        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (!lastUser.Contains("【工作流阶段：", StringComparison.Ordinal))
            {
                normalCalls++;
                return Task.FromResult(TextResult("只讲了一点点核心概念。"));
            }
            if (lastUser.Contains(ExpansionChatViewModel.PlanPhaseMarker)) return Task.FromResult(TextResult("""{"goal":"升级后的完整计划","tasks":[{"id":"u1","objective":"补齐核心概念与缓存对比","dependencies":[],"inputs":[],"expectedOutput":"正文","completionCriteria":["完整"],"boundaries":[],"maxRetries":0},{"id":"u2","objective":"补齐应用步骤","dependencies":["u1"],"inputs":["u1"],"expectedOutput":"步骤","completionCriteria":["可执行"],"boundaries":[],"maxRetries":0}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker)) return Task.FromResult(TextResult("""{"title":"升级提纲","items":[{"id":"u-o1","heading":"概念与对比","purpose":"","taskIds":["u1"],"keyPoints":[],"sourceKinds":["inferred"]},{"id":"u-o2","heading":"步骤","purpose":"","taskIds":["u2"],"keyPoints":[],"sourceKinds":["inferred"]}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.TaskPhaseMarker))
                return Task.FromResult(TextResult("""{"content":"覆盖对应编号任务的详细正文内容。","sourceKind":"inferred","sources":[]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.SynthesisPhaseMarker))
                return Task.FromResult(TextResult("升级后的完整正文：核心概念、缓存对比、应用步骤均已覆盖，附示例与边界。"));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker))
            {
                reviewCalls++;
                return Task.FromResult(TextResult("""{"passed":true,"score":96,"issues":[]}"""));
            }
            return Task.FromResult(TextResult("意外"));
        };

        ExpansionChatViewModel vm = ctx.NewExpansionVm();
        await vm.InitializeAsync();
        // 首轮源内容 >2000 字（复杂度 <4 先走轻量）时轻量自检升级仍走 Full 逐任务机制
        vm.InputPrompt = string.Concat(Enumerable.Repeat("背景说明文字内容。", 250));
        await vm.SendAsync();

        Assert.Equal(1, normalCalls);
        Assert.Equal(1, reviewCalls);
        Assert.Equal(ExpansionExecutionModes.Full, vm.CurrentSessionData.ExecutionMode);
        Assert.Equal(2, ctx.Chat.Requests.Count(r => r.Messages.Last().Content.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal)));
        Assert.NotNull(vm.CurrentSessionData.ExpansionPlan);
        Assert.True(vm.CurrentSessionData.ExpansionReview!.Passed);
        Assert.Equal(2, vm.Messages.Count); // 被升级的中间轻量草稿已替换，不重复堆叠
        Assert.True(vm.Messages[0].IsUser);
        Assert.Contains("升级后的完整正文", vm.Messages[1].Content);
    }

    [AvaloniaFact]
    public async Task WorkflowPhaseAskUser_RestartResumeAndHistoryArchive_RestoreSpecPlanOutlineReview()
    {
        using var ctx = await M5TestContext.CreateAsync();
        await ctx.AddProfileAsync();
        ctx.Dialogs.DefaultAnswer = true;
        bool outlineAsked = false;

        ctx.Chat.Handler = (_, _, messages, _, _) =>
        {
            string lastUser = messages.Last(m => m.Role == ChatRoles.User).Content;
            if (lastUser.Contains(ExpansionChatViewModel.PlanPhaseMarker))
                return Task.FromResult(TextResult("""{"goal":"完整论证","tasks":[{"id":"a1","objective":"解释机制","dependencies":[],"inputs":[],"expectedOutput":"机制正文","completionCriteria":["完整"],"boundaries":[],"maxRetries":0}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker) && !outlineAsked)
            {
                outlineAsked = true;
                return Task.FromResult(new ChatResult
                {
                    ToolCalls = new List<ToolCallInfo>
                    {
                        new()
                        {
                            Id = "wf_ask_outline",
                            Function = new ToolCallFunction
                            {
                                Name = ExpansionToolSchemas.AskUserToolName,
                                Arguments = """{"questions":[{"id":"focus_pick","question":"优先哪个侧重点？","selectionMode":"single","options":[{"id":"deep","label":"机制深度","recommended":true},{"id":"plain","label":"简洁概括"}]}]}"""
                            }
                        }
                    }
                });
            }
            if (lastUser.Contains(ExpansionChatViewModel.OutlinePhaseMarker))
                return Task.FromResult(TextResult("""{"title":"恢复后的提纲","items":[{"id":"o1","heading":"机制","purpose":"","taskIds":["a1"],"keyPoints":[],"sourceKinds":["inferred"]}]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.TaskPhaseMarker))
                return Task.FromResult(TextResult("""{"content":"恢复后生成的完整机制正文。","sourceKind":"inferred","sources":[]}"""));
            if (lastUser.Contains(ExpansionChatViewModel.SynthesisPhaseMarker))
                return Task.FromResult(TextResult("恢复与审查后的最终扩写正文，含示例与边界。"));
            if (lastUser.Contains(ExpansionChatViewModel.ReviewPhaseMarker))
                return Task.FromResult(TextResult("""{"passed":true,"score":97,"issues":[]}"""));
            return Task.FromResult(TextResult("意外请求"));
        };

        ExpansionChatViewModel vm1 = ctx.NewExpansionVm();
        await vm1.InitializeAsync();
        vm1.SelectedModeIndex = ExpansionModes.GetIndex(ExpansionModes.Auto);
        vm1.InputPrompt = "请用完整工作流逐任务执行梳理论证这个机制的因果与适用条件";
        await vm1.SendAsync();

        Assert.False(vm1.IsGenerating);
        Assert.Equal(ExpansionChatViewModel.StageOutline, vm1.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.NotNull(vm1.PendingAskUserCard);
        Assert.NotNull(vm1.CurrentSessionData.ExpansionPlan);

        using var store2 = new ChatDatabaseStore(ctx.Paths);
        ExpansionChatViewModel vm2 = ctx.NewExpansionVm(store2);
        await vm2.InitializeAsync();
        Assert.Equal(ExpansionChatViewModel.StageOutline, vm2.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.NotNull(vm2.PendingAskUserCard);
        await vm2.PendingAskUserCard!.SubmitCommand.ExecuteAsync(null);

        Assert.Empty(vm2.ErrorText);
        Assert.Null(vm2.PendingAskUserCard);
        Assert.Equal(string.Empty, vm2.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.Equal(ExpansionSpecSources.Confirmed, vm2.CurrentSessionData.ExpansionSpec!.Source);
        Assert.All(vm2.CurrentSessionData.ExpansionPlan!.Tasks, t => Assert.Equal(ExpansionPlanStatuses.Completed, t.Status));
        Assert.Equal("恢复后的提纲", vm2.CurrentSessionData.ExpansionOutline!.Title);
        Assert.True(vm2.CurrentSessionData.ExpansionReview!.Passed);

        string purposeBefore = vm2.CurrentSessionData.ExpansionSpec.Purpose;
        await vm2.NewConversationAsync();
        Assert.Null(vm2.CurrentSessionData.ExpansionPlan);
        await vm2.RefreshHistoryAsync();
        Assert.Single(vm2.HistoryItems);
        await vm2.OpenHistoryItemAsync(vm2.HistoryItems[0]);

        Assert.Equal(ExpansionModes.Auto, vm2.CurrentModeKey);
        Assert.Equal(ExpansionExecutionModes.Full, vm2.CurrentSessionData.ExecutionMode);
        Assert.Equal(purposeBefore, vm2.CurrentSessionData.ExpansionSpec!.Purpose);
        Assert.Equal(ExpansionSpecSources.Confirmed, vm2.CurrentSessionData.ExpansionSpec.Source);
        Assert.NotNull(vm2.CurrentSessionData.ExpansionPlan);
        Assert.All(vm2.CurrentSessionData.ExpansionPlan!.Tasks, t => Assert.Equal(ExpansionPlanStatuses.Completed, t.Status));
        Assert.NotNull(vm2.CurrentSessionData.ExpansionPlan.Tasks[0].Artifact);
        Assert.Equal("恢复后的提纲", vm2.CurrentSessionData.ExpansionOutline!.Title);
        Assert.True(vm2.CurrentSessionData.ExpansionReview!.Passed);

        // 恢复后继续追问（短追问走轻量，不破坏既有可继续会话机制）
        vm2.InputPrompt = "再用一句话总结重点";
        await vm2.SendAsync();
        Assert.Equal(2, vm2.CurrentSessionData.Messages.Count(m => m.IsAssistant && m.ToolCalls.Count == 0));
        Assert.Null(vm2.CurrentSessionData.ExpansionPlan); // 当前轻量追问不创建 Plan
    }

    [AvaloniaFact]
    public async Task FullWorkflowOverRealLoopbackHttp_ToolSchemaAndPairingSurvivePhaseAskPauseAndResume()
    {
        await using var server = new LoopbackChatServer();
        bool outlineAsked = false;
        server.Handler = req =>
        {
            JsonNode body = JsonNode.Parse(req.BodyText)!;
            JsonArray tools = body["tools"]!.AsArray();
            Assert.Equal(new[] { ExpansionToolSchemas.AskUserToolName }, tools.Select(t => t!["function"]!["name"]!.GetValue<string>()).ToArray());
            JsonArray msgs = body["messages"]!.AsArray();
            string lastContent = msgs.Last(m => m!["role"]!.GetValue<string>() == "user")!["content"]!.GetValue<string>();
            string text = lastContent switch
            {
                var s when s.Contains(ExpansionChatViewModel.PlanPhaseMarker, StringComparison.Ordinal) => """{"goal":"回环计划","tasks":[{"id":"w1","objective":"解释核心概念","dependencies":[],"inputs":[],"expectedOutput":"概念正文","completionCriteria":["完整"],"boundaries":[],"maxRetries":0}]}""",
                var s when s.Contains(ExpansionChatViewModel.OutlinePhaseMarker, StringComparison.Ordinal) && outlineAsked => """{"title":"回环提纲","items":[{"id":"o1","heading":"概念","purpose":"","taskIds":["w1"],"keyPoints":[],"sourceKinds":["inferred"]}]}""",
                var s when s.Contains(ExpansionChatViewModel.TaskPhaseMarker, StringComparison.Ordinal) => JsonSerializer.Serialize(new { content = "回环任务产物正文。", sourceKind = "inferred", sources = Array.Empty<string>() }),
                var s when s.Contains(ExpansionChatViewModel.SynthesisPhaseMarker, StringComparison.Ordinal) => "回环 HTTP 整合后的干净正文，含示例与边界条件。",
                var s when s.Contains(ExpansionChatViewModel.ReviewPhaseMarker, StringComparison.Ordinal) => """{"passed":true,"score":96,"issues":[]}""",
                _ => string.Empty
            };

            if (lastContent.Contains(ExpansionChatViewModel.OutlinePhaseMarker, StringComparison.Ordinal) && !outlineAsked)
            {
                outlineAsked = true;
                string askArgs = JsonSerializer.Serialize(new
                {
                    questions = new[]
                    {
                        new
                        {
                            id = "q",
                            question = "选哪种深度？",
                            selectionMode = "single",
                            options = new[] { new { id = "d1", label = "深入", recommended = true } }
                        }
                    }
                }, JsonOpts);
                string toolBody = JsonSerializer.Serialize(new
                {
                    choices = new[]
                    {
                        new
                        {
                            message = new
                            {
                                role = "assistant",
                                content = (string?)null,
                                tool_calls = new[] { new { id = "http_ask_1", type = "function", function = new { name = "ask_user", arguments = askArgs } } }
                            },
                            finish_reason = "tool_calls"
                        }
                    }
                }, JsonOpts);
                return RawHttpResponse.Json(toolBody);
            }
            string outer = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new { message = new { role = "assistant", content = text }, finish_reason = "stop" }
                }
            }, JsonOpts);
            return RawHttpResponse.Json(outer);
        };

        using var ctx = await M5TestContext.CreateAsync();
        using var client = new ChatClient();
        await ctx.AddProfileAsync(server.BaseUrl + "/v1", stream: false);
        ExpansionChatViewModel vm = ctx.NewExpansionVm(chatClient: client);
        await vm.InitializeAsync();
        vm.InputPrompt = "请用完整工作流逐任务执行深入解释缓存穿透机制并给出示例与边界";
        await vm.SendAsync();

        Assert.False(vm.IsGenerating);
        Assert.NotNull(vm.PendingAskUserCard);
        Assert.Equal(ExpansionChatViewModel.StageOutline, vm.CurrentSessionData.ExpansionWorkflow.ActiveStage);
        Assert.Equal(2, server.Requests.Count);

        AskUserCardViewModel submitCard = vm.PendingAskUserCard!;
        await vm.SubmitAskUserCardAsync(submitCard);
        Assert.True(server.Requests.Count >= 3, $"requests={server.Requests.Count} notice={vm.NoticeText} err={vm.ErrorText} cardCollapsed={submitCard.IsCollapsed} canSubmit={submitCard.CanSubmit} active={vm.CurrentSessionData.ExpansionWorkflow.ActiveStage}");
        Assert.Empty(vm.ErrorText);
        Assert.NotNull(vm.CurrentSessionData.ExpansionReview);
        Assert.True(vm.CurrentSessionData.ExpansionReview!.Passed);
        Assert.Equal("回环 HTTP 整合后的干净正文，含示例与边界条件。", vm.Messages.Last().Content);
        Assert.Equal(6, server.Requests.Count); // plan + outline问 + outline答后 + task + synthesis + review

        JsonArray resumedMessages = JsonNode.Parse(server.Requests[2].BodyText)!["messages"]!.AsArray();
        for (int i = 0; i < resumedMessages.Count; i++)
        {
            if (resumedMessages[i]!["role"]!.GetValue<string>() != "assistant") continue;
            JsonArray? calls = resumedMessages[i]!["tool_calls"]?.AsArray();
            if (calls is not { Count: > 0 }) continue;
            Assert.Equal("tool", resumedMessages[i + 1]!["role"]!.GetValue<string>());
            Assert.Equal(calls[0]!["id"]!.GetValue<string>(), resumedMessages[i + 1]!["tool_call_id"]!.GetValue<string>());
        }
    }

    private static string ExtractTaskId(string prompt)
    {
        const string marker = "当前任务 id：";
        int start = prompt.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0);
        string rest = prompt[(start + marker.Length)..];
        int end = rest.IndexOfAny(new[] { '\n', '\r' });
        return (end >= 0 ? rest[..end] : rest).Trim();
    }

    private static ChatResult TextResult(string content) => new()
    {
        Content = content,
        IsStream = true,
        CompletionState = ChatCompletionState.Completed
    };
}

public sealed class ExpansionWorkflowMigrationTests
{
    [Fact]
    public async Task V3ToV4Migration_IsIdempotentNonDestructiveAndRoundTripsWorkflowState_AndToleratesBadSnapshotJson()
    {
        string root = Path.Combine(Path.GetTempPath(), "mynote-v3-v4-mig-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string dbPath = Path.Combine(root, "chat.db");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await conn.OpenAsync();
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    PRAGMA user_version = 3;
                    PRAGMA foreign_keys = ON;
                    CREATE TABLE chat_sessions (
                        id TEXT PRIMARY KEY,
                        updated_at TEXT NOT NULL,
                        reference_notes_enabled INTEGER NOT NULL DEFAULT 1,
                        initial_knowledge_text TEXT NOT NULL DEFAULT '',
                        initial_prompt TEXT NOT NULL DEFAULT '',
                        source_note_relative_path TEXT NULL,
                        source_start_offset INTEGER NULL,
                        source_end_offset INTEGER NULL,
                        source_text_snapshot TEXT NULL,
                        original_references_json TEXT NOT NULL DEFAULT '[]',
                        accumulated_references_json TEXT NOT NULL DEFAULT '[]',
                        expansion_mode TEXT NOT NULL DEFAULT 'auto'
                    );
                    CREATE TABLE chat_messages (
                        id TEXT PRIMARY KEY,
                        session_id TEXT NOT NULL REFERENCES chat_sessions(id) ON DELETE CASCADE,
                        role TEXT NOT NULL CHECK(role IN ('user', 'assistant', 'tool')),
                        content TEXT NOT NULL DEFAULT '',
                        quoted_text TEXT NULL,
                        has_source_selection INTEGER NOT NULL DEFAULT 0,
                        source_note_relative_path TEXT NULL,
                        source_start_offset INTEGER NULL,
                        source_end_offset INTEGER NULL,
                        source_text_snapshot TEXT NULL,
                        sequence INTEGER NOT NULL,
                        created_at TEXT NOT NULL,
                        is_stopped INTEGER NOT NULL DEFAULT 0,
                        references_json TEXT NOT NULL DEFAULT '[]',
                        added_reference_ids_json TEXT NOT NULL DEFAULT '[]',
                        tool_calls_json TEXT NULL,
                        tool_call_id TEXT NULL,
                        tool_receipt_json TEXT NULL,
                        UNIQUE(session_id, sequence)
                    );
                    CREATE INDEX ix_chat_messages_session_sequence ON chat_messages(session_id, sequence);
                    INSERT INTO chat_sessions(id, updated_at, expansion_mode) VALUES
                        ('qa', '2026-12-01T00:00:00Z', 'auto'),
                        ('expansion', '2026-12-01T00:00:00Z', 'excerpt');
                    INSERT INTO chat_messages(id, session_id, role, content, sequence, created_at) VALUES
                        ('q1', 'qa', 'user', '问答保留', 1, '2026-12-01T00:00:00Z'),
                        ('e1', 'expansion', 'user', '旧扩写原文', 1, '2026-12-01T00:00:00Z'),
                        ('e2', 'expansion', 'assistant', '', 2, '2026-12-01T00:00:00Z');
                    UPDATE chat_messages SET tool_calls_json = '[{"Id":"tc1","Function":{"Name":"apply_edit","Arguments":"{}"}}]' WHERE id = 'e2';
                    INSERT INTO chat_messages(id, session_id, role, content, sequence, created_at, tool_call_id, tool_receipt_json) VALUES
                        ('e3', 'expansion', 'tool', '{"success":true}', 3, '2026-12-01T00:00:00Z', 'tc1', '{"Summary":"旧回执"}');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            using (var store1 = new ChatDatabaseStore(dbPath))
            {
                await store1.InitializeAsync();
                ChatSessionData loaded = await store1.LoadSessionAsync("expansion");
                Assert.Equal(3, loaded.Messages.Count);
                Assert.Equal(ExpansionModes.Auto, loaded.ExpansionMode); // 旧方向归一为 AI 扩写
                Assert.Null(loaded.ExpansionSpec);
                Assert.Equal("tc1", loaded.Messages[2].ToolCallId);
                Assert.Contains("旧回执", loaded.Messages[2].ToolReceiptJson!);

                loaded.ExpansionSpec = new ExpansionSpec
                {
                    Purpose = "迁移后持久化目的",
                    ContentFocus = new List<string> { ExpansionFocusKeys.LogicalDerivation },
                    Audience = "开发者",
                    Source = ExpansionSpecSources.Confirmed
                };
                loaded.ExecutionMode = ExpansionExecutionModes.Full;
                loaded.ExpansionPlan = new ExpansionPlan
                {
                    Goal = "计划",
                    Tasks = new List<ExpansionPlanTask>
                    {
                        new() { Id = "done", Objective = "已完成", Status = ExpansionPlanStatuses.Completed, Artifact = new ExpansionTaskArtifact { Content = "保留产物", SourceKind = ContentSourceKinds.Researched } },
                        new() { Id = "todo", Objective = "待办", Status = ExpansionPlanStatuses.Ready, Dependencies = new List<string> { "done" } }
                    }
                };
                loaded.ExpansionOutline = new ExpansionOutline { PlanId = loaded.ExpansionPlan.Id, Title = "迁移提纲", Items = new List<ExpansionOutlineItem> { new() { Heading = "章节", TaskIds = new List<string> { "done" } } } };
                loaded.ExpansionReview = new ExpansionReviewState { Iteration = 1, Passed = true, Score = 95 };
                await store1.SaveSessionAsync(loaded);
            }

            for (int pass = 0; pass < 2; pass++)
            {
                using var reopened = new ChatDatabaseStore(dbPath);
                await reopened.InitializeAsync(); // 多次初始化幂等
                ChatSessionData state = await reopened.LoadSessionAsync("expansion");
                Assert.Equal(ExpansionModes.Auto, state.ExpansionMode);
                Assert.Equal("迁移后持久化目的", state.ExpansionSpec!.Purpose);
                Assert.Equal(ExpansionSpecSources.Confirmed, state.ExpansionSpec.Source);
                Assert.Equal("todo", state.ExpansionPlan!.Tasks[1].Id);
                Assert.Equal(ExpansionPlanStatuses.Ready, state.ExpansionPlan.Tasks[1].Status);
                Assert.Equal("保留产物", state.ExpansionPlan.Tasks[0].Artifact!.Content);
                Assert.Equal("迁移提纲", state.ExpansionOutline!.Title);
                Assert.True(state.ExpansionReview!.Passed);
                Assert.Equal(3, state.Messages.Count);
                Assert.Single((await reopened.LoadSessionAsync("qa")).Messages);
            }

            await using (var verify = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
            {
                await verify.OpenAsync();
                await using (var version = verify.CreateCommand())
                {
                    version.CommandText = "PRAGMA user_version;";
                    Assert.Equal(4L, (long)(await version.ExecuteScalarAsync())!);
                }
                await using (var cols = verify.CreateCommand())
                {
                    cols.CommandText = "SELECT COUNT(*) FROM pragma_table_info('chat_sessions') WHERE name='expansion_workflow_json';";
                    Assert.Equal(1L, (long)(await cols.ExecuteScalarAsync())!);
                }
                await using (var fk = verify.CreateCommand())
                {
                    fk.CommandText = "PRAGMA foreign_key_check;";
                    await using var reader = await fk.ExecuteReaderAsync();
                    Assert.False(await reader.ReadAsync());
                }
                await using (var corrupt = verify.CreateCommand())
                {
                    corrupt.CommandText = "UPDATE chat_sessions SET expansion_workflow_json = '{broken' WHERE id = 'expansion';";
                    await corrupt.ExecuteNonQueryAsync();
                }
            }

            using (var afterCorrupt = new ChatDatabaseStore(dbPath))
            {
                ChatSessionData tolerated = await afterCorrupt.LoadSessionAsync("expansion");
                Assert.Null(tolerated.ExpansionSpec);
                Assert.Equal(3, tolerated.Messages.Count); // 工作流快照损坏不影响聊天消息
            }
        }
        finally
        {
            TestModelPaths.SafeDeleteDir(root);
        }
    }
}
