using MyNote.Models;

namespace MyNote.Services;

public static class ChatPromptBuilder
{
    public const int RecentTurnsForRetrieval = 2;
    public const int MaxAccumulatedReferences = 20;
    public const string DefaultExpansionInstruction = "请直接对以上知识点进行扩写。";
    public const string NoAboveThresholdReferenceText = "本轮未检索到达到阈值的本地参考";
    public const string ContextFullMessage = "当前会话上下文已满，请新建会话或精简提问/参考内容";
    public const string TimeoutMessage = "请求超时无响应";

    public const string QaRoleInstruction =
        "你是 MyNote 的 AI 问答助手。请结合用户的问题与下方提供的可选本地笔记参考准确作答；若本地参考与问题无关或不足，可结合你自己的知识回答，不要编造来源。";

    public const string ExpansionRoleInstruction =
        "你是 MyNote 的上下文扩写助手。请根据用户给出的知识点原文与扩写要求协助扩写、补充或修改内容，直接输出可用的扩写正文。";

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

    public static string BuildSystemPrompt(bool isExpansion, IReadOnlyList<ReferenceSnapshot> effectiveReferences)
    {
        effectiveReferences ??= Array.Empty<ReferenceSnapshot>();
        var sb = new System.Text.StringBuilder();
        sb.Append(isExpansion ? ExpansionRoleInstruction : QaRoleInstruction);
        sb.Append("\n\n【本轮本地参考上下文】");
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

    public static List<ChatMessage> BuildChatMessages(
        ChatSessionData session,
        IReadOnlyList<ReferenceSnapshot> currentReferences,
        string systemPrompt)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(systemPrompt);

        var result = new List<ChatMessage>(session.Messages.Count + 1)
        {
            new ChatMessage("system", systemPrompt)
        };

        foreach (ChatMessageData m in session.Messages.OrderBy(m => m.Sequence))
        {
            if (m.IsUser && !string.IsNullOrEmpty(m.QuotedText))
            {
                string requirement = string.IsNullOrEmpty(m.Content) ? DefaultExpansionInstruction : m.Content;
                string content = $"【知识点原文】\n{m.QuotedText}\n\n【扩写要求】\n{requirement}";
                result.Add(new ChatMessage("user", content));
            }
            else
            {
                result.Add(new ChatMessage(m.Role, m.Content));
            }
        }

        return result;
    }

    public static List<ChatMessage> BuildChatMessages(
        ChatSessionData session,
        IReadOnlyList<ReferenceSnapshot> currentReferences,
        bool isExpansion)
        => BuildChatMessages(session, currentReferences, BuildSystemPrompt(isExpansion, currentReferences));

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
