using MyNote.Models;

namespace MyNote.Services;

public static class ChatPromptBuilder
{
    public const int RecentTurnsForRetrieval = 2;
    public const int MaxAccumulatedReferences = 20;
    public const string DefaultExpansionInstruction =
        "请先判断这段内容的类型（摘录知识点 / 个人感悟 / 未验证方法论 / 实践步骤），再按对应类型的原则扩写。";
    public const string NoAboveThresholdReferenceText = "本轮未检索到达到阈值的本地参考";
    public const string ContextFullMessage = "当前会话上下文已满，请新建会话或精简提问/参考内容";
    public const string TimeoutMessage = "请求超时无响应";

    public const string QaRoleInstruction =
        "你是 MyNote 的 AI 问答助手。请结合用户的问题与下方提供的可选本地笔记参考准确作答；若本地参考与问题无关或不足，可结合你自己的知识回答，不要编造来源。";

    public const string ExpansionRoleInstruction =
        "你是 MyNote 的上下文扩写助手。请根据用户给出的原文与扩写要求协助扩写、补充、讨论或修改内容。修改笔记通过 apply_edit 工具完成，需要用户选择方向或补充信息时通过 ask_user 工具完成；只有纯讨论、开放回答或汇报结果时才直接输出普通文本正文。通用底线：1）不编造书籍原文、作者观点或引用出处；2）区分原文内容、本地参考内容和你自己的推演，凡属你的推测或延伸建议须明确标注（如“推测（待验证）”）；3）尊重原文的真实性来源，摘录不写成用户亲身经验，假设不写成已证实结论，个人感悟不写成客观说教。生成用于笔记的正文内容本身保持干净，不加“AI 扩写”标签或分隔包装。";

    private const string ExcerptModeInstruction = """
        【本轮扩写模式：摘录消化】这段原文是从外部摘录的二手知识点，目标是帮用户消化成自己能调用的理解。
        1. 先解释核心要义与关键概念，补充必要的背景语境、适用条件与边界。
        2. 给出 1～2 个具体、贴切的例子；如有容易混淆或误用的情形，给出一个反例或边界说明。
        3. 结合本地参考说明与已有笔记的呼应、补充或冲突；有冲突如实指出，不强行调和。
        4. 原文没交代清楚、需要回查原书或原文才能确认的地方，单列「待核实问题」清单，严禁编造原作者观点或出处。
        5. 参考结构（按需取舍，没有内容的小节省略）：一句话核心要义 → 概念与背景 → 适用条件与边界 → 例子 → 与已有笔记的关联 → 待核实问题。
        """;

    private const string InsightModeInstruction = """
        【本轮扩写模式：感悟深化】这段原文是用户自己的感悟、直觉或随笔，目标是帮用户把模糊的想法想透、说具体，同时保留用户本人的声音。
        1. 使用第一人称“我”，沿用原文的语气与表达习惯，像用户自己接着往下写；严禁改成客观教材腔或旁观者说教。
        2. 严禁总结升华、喊口号、灌鸡汤，禁用“这告诉我们”“在生活中我们要”等套话，不堆砌排比与空洞形容词。
        3. 把原文中含混或跳跃的地方展开：补充触发这个感悟的具体场景、细节、对比或背后的机制解释。
        4. 若本地参考中有与这段感悟呼应或矛盾的旧笔记，自然地联系起来并注明笔记文件名。
        5. 结尾留 1～2 个值得继续往下想的开放问题，不替用户给定论。若用户扩写要求明确提出反驳、挑刺或压力测试，则重点分析这个想法在什么条件下会失效及反例，保持平等对话口吻。
        """;

    private const string HypothesisModeInstruction = """
        【本轮扩写模式：假设验证】这段原文是一套尚未验证的方法论、猜想或因果假设，目标是拆解逻辑、暴露风险并设计验证方案，而不是替它辩护。
        1. 全程保持“未验证假设”的定位，严禁把推测润色成普遍规律或已被证实的结论。
        2. 用一句话拆出核心主张（通过什么手段、在什么条件下、导致什么结果），列出支撑它的隐含假设，并指出逻辑链条中最脆弱的 1～2 环。
        3. 主动找反例与失效场景：什么人、什么阶段、什么环境条件下这个方法会失效甚至起反作用。
        4. 设计最小验证实验：具体怎么试、试多久或多少次、记录什么可观察的指标、什么结果算支持、什么结果算证伪（需要放弃或修改哪条假设）。
        5. 你额外补充的任何方法、指标或建议都属于推测，标注「推测建议」；本地参考若提供支持或反对证据需分别指出。
        6. 参考结构（可按需调整）：核心主张 → 隐含假设 → 最脆弱的环节与反例 → 最小验证方案 → 证伪标准与调整条件。
        """;

    private const string ProcedureModeInstruction = """
        【本轮扩写模式：步骤固化】这段原文是用户亲身实践后记录的步骤，步骤骨架与顺序来自用户实测，目标是整理成以后照着做就可靠的 SOP。
        1. 原文步骤是唯一的主步骤骨架：不得擅自增删、合并或调换主步骤顺序。可以把含糊表述写清楚，但不要发明原文没有的具体工具命令、参数值或操作。
        2. 每个主步骤尽量补齐：目的（为什么做）/ 具体操作 / 预期现象或验收点 / 常见坑与排查。原文与参考都没有可靠依据的细节，标为「推测（待实践确认）」或「待确认」，不得伪装成用户实测结论。
        3. 单列前置条件（环境、工具版本、权限、输入材料等）与适用范围（什么场景适用、什么场景不适用）。
        4. 你想额外建议的新步骤或避坑点（原文没做过的），必须集中放在末尾「建议补充（未经实践）」小节，绝不混进主 SOP。
        5. 末尾附一份简短的「速查清单」（使用 `- [ ]` 复选框列表）。
        """;

    private const string AutoModeInstruction = """
        【本轮扩写模式：自动判断】先判断【原文】（或用户输入正文）最属于以下哪一类：外部摘录的知识点、个人感悟、未验证的方法论、实践后的操作步骤。判断过程放在内部，不要在正文中输出类型标签或判断理由，直接按对应类型的全部规则输出正文。
        """ + "\n\n" + ExcerptModeInstruction + "\n\n" + InsightModeInstruction + "\n\n" + HypothesisModeInstruction + "\n\n" + ProcedureModeInstruction;

    public static string GetRetrievalUserText(ChatMessageData userMessage)
    {
        ArgumentNullException.ThrowIfNull(userMessage);
        if (!string.IsNullOrEmpty(userMessage.QuotedText))
        {
            return string.IsNullOrEmpty(userMessage.Content)
                ? userMessage.QuotedText
                : userMessage.QuotedText + "\n" + userMessage.Content;
        }

        return userMessage.Content ?? string.Empty;
    }

    public static string BuildRetrievalQuery(IEnumerable<ChatMessageData> messages, ChatMessageData currentUserMessage)
    {
        ArgumentNullException.ThrowIfNull(currentUserMessage);
        List<ChatMessageData> prior = messages
            .Where(m => m.Sequence < currentUserMessage.Sequence)
            .OrderBy(m => m.Sequence)
            .ToList();

        var completePairs = new List<(ChatMessageData User, ChatMessageData Assistant)>();
        for (int i = 0; i + 1 < prior.Count; i++)
        {
            ChatMessageData u = prior[i];
            ChatMessageData next = prior[i + 1];
            if (u.IsUser && next.IsAssistant && !string.IsNullOrEmpty(next.Content))
            {
                completePairs.Add((u, next));
                i++;
            }
        }

        var segments = new List<string>();
        foreach ((ChatMessageData u, ChatMessageData a) in completePairs.Skip(Math.Max(0, completePairs.Count - RecentTurnsForRetrieval)))
        {
            string userText = GetRetrievalUserText(u);
            if (!string.IsNullOrEmpty(userText))
            {
                segments.Add(userText);
            }

            if (!string.IsNullOrEmpty(a.Content))
            {
                segments.Add(a.Content);
            }
        }

        if (!string.IsNullOrEmpty(currentUserMessage.Content))
        {
            segments.Add(currentUserMessage.Content);
        }

        return string.Join("\n", segments);
    }

    public static string GetDefaultExpansionInstruction(string? expansionMode)
        => ExpansionModes.Normalize(expansionMode) switch
        {
            ExpansionModes.Excerpt => "请按摘录消化模式扩写：解释核心概念、适用条件与边界，举例说明，并列出需要回查原文的疑点。",
            ExpansionModes.Insight => "请按感悟深化模式扩写：用我自己的语气把想法写具体，不总结升华，最后留一两个值得继续想的问题。",
            ExpansionModes.Hypothesis => "请按假设验证模式扩写：拆解隐含假设和最脆弱的环节，列出反例，并设计最小验证方案。",
            ExpansionModes.Procedure => "请按步骤固化模式扩写：保持原有步骤骨架与顺序，补全前置条件、每步预期现象和常见坑，整理成 SOP。",
            _ => DefaultExpansionInstruction
        };

    public static string BuildSystemPrompt(
        bool isExpansion,
        IReadOnlyList<ReferenceSnapshot> effectiveReferences,
        string? expansionMode = null,
        bool? expansionHasSourceSelection = null)
    {
        effectiveReferences ??= Array.Empty<ReferenceSnapshot>();
        string normalizedMode = ExpansionModes.Normalize(expansionMode);
        var sb = new System.Text.StringBuilder();
        sb.Append(isExpansion ? ExpansionRoleInstruction : QaRoleInstruction);
        if (isExpansion)
        {
            sb.Append("\n\n").Append(GetModeInstruction(normalizedMode));
            sb.Append(ExpansionToolSchemas.BuildToolPromptInstruction(expansionHasSourceSelection ?? true));
        }

        sb.Append("\n\n【本轮本地参考上下文】");
        if (isExpansion)
        {
            sb.Append("\n参考使用规则：").Append(GetReferenceUsageRule(normalizedMode));
        }

        if (effectiveReferences.Count == 0)
        {
            sb.Append('\n').Append(NoAboveThresholdReferenceText);
            return sb.ToString();
        }

        for (int i = 0; i < effectiveReferences.Count; i++)
        {
            ReferenceSnapshot r = effectiveReferences[i];
            sb.Append("\n--- 参考 ").Append(i + 1).Append(" ---\n");
            sb.Append("来源文件：").Append(r.NoteFileName);
            if (!string.IsNullOrWhiteSpace(r.HeadingPath))
            {
                sb.Append("\n章节：").Append(r.HeadingPath);
            }

            sb.Append("\n原文正文：\n").Append(r.Text);
        }

        return sb.ToString();
    }

    private static string GetModeInstruction(string normalizedMode) => normalizedMode switch
    {
        ExpansionModes.Excerpt => ExcerptModeInstruction,
        ExpansionModes.Insight => InsightModeInstruction,
        ExpansionModes.Hypothesis => HypothesisModeInstruction,
        ExpansionModes.Procedure => ProcedureModeInstruction,
        _ => AutoModeInstruction
    };

    private static string GetReferenceUsageRule(string normalizedMode) => normalizedMode switch
    {
        ExpansionModes.Excerpt =>
            "优先用参考解释概念或提供旁证并注明来源文件名；若参考与原文观点不一致，明确列出双方分歧，不强行调和；无参考时正常用自身知识解释。",
        ExpansionModes.Insight =>
            "优先寻找与这段感悟呼应、形成对照或存在矛盾的本地旧笔记，自然融入第一人称行文并注明篇名；不要把感悟写成文献综述。",
        ExpansionModes.Hypothesis =>
            "明确区分本地参考支持了哪一点、反对了哪一点（注明篇名）；参考未覆盖的因果链一律视为待验证假设。",
        ExpansionModes.Procedure =>
            "参考仅用于解释原理、补充背景或提示风险；严禁把参考中的通用教程步骤并入原文主步骤骨架，额外建议只放「建议补充（未经实践）」。",
        _ =>
            "若判断为摘录，用参考旁证或对照分歧并注明文件名；若判断为感悟，只挑呼应或矛盾的旧笔记自然联系；若判断为未验证方法论，区分参考支持/反对的证据；若判断为实践步骤，严禁把参考教程步骤混入主步骤。"
    };

    public static List<ChatMessage> BuildChatMessages(
        ChatSessionData session,
        IReadOnlyList<ReferenceSnapshot> currentReferences,
        string systemPrompt)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(systemPrompt);

        string expansionMode = ExpansionModes.Normalize(session.ExpansionMode);
        var result = new List<ChatMessage>(session.Messages.Count + 1)
        {
            new ChatMessage("system", systemPrompt)
        };

        foreach (ChatMessageData m in session.Messages.OrderBy(m => m.Sequence))
        {
            if (m.Role == ChatRoles.Tool)
            {
                result.Add(new ChatMessage(ChatRoles.Tool, m.Content ?? string.Empty, ToolCallId: m.ToolCallId));
            }
            else if (m.IsUser && !string.IsNullOrEmpty(m.QuotedText))
            {
                string requirement = string.IsNullOrEmpty(m.Content)
                    ? GetDefaultExpansionInstruction(expansionMode)
                    : m.Content;
                string content = $"【原文】\n{m.QuotedText}\n\n【扩写要求】\n{requirement}";
                result.Add(new ChatMessage("user", content));
            }
            else if (m.IsAssistant && m.ToolCalls.Count > 0)
            {
                result.Add(new ChatMessage(ChatRoles.Assistant, m.Content ?? string.Empty, m.ToolCalls.Select(t => t.Clone()).ToList()));
            }
            else
            {
                result.Add(new ChatMessage(m.Role, m.Content ?? string.Empty));
            }
        }

        return result;
    }

    public static List<ChatMessage> BuildChatMessages(
        ChatSessionData session,
        IReadOnlyList<ReferenceSnapshot> currentReferences,
        bool isExpansion)
        => BuildChatMessages(
            session,
            currentReferences,
            BuildSystemPrompt(isExpansion, currentReferences, isExpansion ? session.ExpansionMode : null));

    public static bool IsDuplicateReference(ReferenceSnapshot existing, ReferenceSnapshot candidate)
    {
        string a = NormalizeRelative(existing.NoteRelativePath);
        string b = NormalizeRelative(candidate.NoteRelativePath);
        if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        bool overlap = existing.StartOffset < candidate.EndOffset && candidate.StartOffset < existing.EndOffset;
        if (overlap)
        {
            return true;
        }

        if (existing.SourceChunkIds.Count > 0 && candidate.SourceChunkIds.Count > 0
            && existing.SourceChunkIds.Intersect(candidate.SourceChunkIds).Any())
        {
            return true;
        }

        return !string.IsNullOrEmpty(existing.ContentHash)
            && string.Equals(existing.ContentHash, candidate.ContentHash, StringComparison.Ordinal);
    }

    private static string NormalizeRelative(string path) => path.Trim().Replace('\\', '/');
}
