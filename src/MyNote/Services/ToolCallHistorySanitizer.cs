using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MyNote.Models;

namespace MyNote.Services;

public static class ToolCallHistorySanitizer
{
    public const string CancelledToolResultJson = "{\"status\":\"cancelled\"}";

    public static List<ToolCallInfo> EnsureToolCallIds(IEnumerable<ToolCallInfo> toolCalls)
    {
        var result = new List<ToolCallInfo>();
        var used = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;
        foreach (ToolCallInfo source in toolCalls)
        {
            ToolCallInfo item = source.Clone();
            item.Type = string.IsNullOrWhiteSpace(item.Type) ? "function" : item.Type;
            item.Function ??= new ToolCallFunction();
            item.Function.Name ??= string.Empty;
            item.Function.Arguments ??= string.Empty;
            if (string.IsNullOrWhiteSpace(item.Id) || !used.Add(item.Id))
            {
                string baseId = MakeDeterministicId(item.Function.Name, item.Function.Arguments, index);
                string candidate = baseId;
                int suffix = 1;
                while (!used.Add(candidate))
                {
                    candidate = baseId + "_" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    suffix++;
                }
                item.Id = candidate;
            }

            result.Add(item);
            index++;
        }

        return result;
    }

    public static List<ChatMessage> Sanitize(IEnumerable<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        List<ChatMessage> input = messages.ToList();
        var output = new List<ChatMessage>(input.Count);
        var globalIds = new HashSet<string>(StringComparer.Ordinal);

        int i = 0;
        while (i < input.Count)
        {
            ChatMessage current = input[i];
            if (current.Role == ChatRoles.Tool)
            {
                i++;
                continue;
            }

            if (current.Role == ChatRoles.Assistant && current.ToolCalls is { Count: > 0 })
            {
                List<ToolCallInfo> originalCalls = current.ToolCalls.ToList();
                List<ToolCallInfo> normalizedCalls = EnsureToolCallIds(originalCalls);
                for (int k = 0; k < normalizedCalls.Count; k++)
                {
                    if (!globalIds.Add(normalizedCalls[k].Id))
                    {
                        string candidate = normalizedCalls[k].Id;
                        int suffix = 1;
                        while (!globalIds.Add(candidate))
                        {
                            candidate = normalizedCalls[k].Id + "_" + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                            suffix++;
                        }
                        normalizedCalls[k].Id = candidate;
                    }
                }
                var normalized = new ChatMessage(current.Role, current.Content ?? string.Empty, normalizedCalls, current.ToolCallId);
                output.Add(normalized);

                var pool = new List<ChatMessage>();
                int j = i + 1;
                while (j < input.Count && input[j].Role == ChatRoles.Tool)
                {
                    pool.Add(input[j]);
                    j++;
                }

                var consumed = new bool[pool.Count];
                for (int k = 0; k < normalizedCalls.Count; k++)
                {
                    string originalId = originalCalls[k].Id;
                    string newId = normalizedCalls[k].Id;
                    int matchIndex = -1;
                    for (int p = 0; p < pool.Count; p++)
                    {
                        if (!consumed[p] && !string.IsNullOrEmpty(pool[p].ToolCallId)
                            && (pool[p].ToolCallId == originalId || pool[p].ToolCallId == newId))
                        {
                            matchIndex = p;
                            break;
                        }
                    }

                    if (matchIndex >= 0)
                    {
                        consumed[matchIndex] = true;
                        ChatMessage matched = pool[matchIndex];
                        output.Add(new ChatMessage(ChatRoles.Tool, matched.Content ?? string.Empty, ToolCallId: newId));
                    }
                    else
                    {
                        output.Add(new ChatMessage(ChatRoles.Tool, CancelledToolResultJson, ToolCallId: newId));
                    }
                }

                i = j;
                continue;
            }

            output.Add(current with { ToolCalls = current.ToolCalls, Content = current.Content ?? string.Empty });
            i++;
        }

        return output;
    }

    public static List<ChatMessageData> TruncateSessionAfterSequencePreservingPairs(
        IEnumerable<ChatMessageData> source,
        long keepThroughSequence)
    {
        var kept = source
            .Where(m => m.Sequence <= keepThroughSequence)
            .OrderBy(m => m.Sequence)
            .ToList();

        while (kept.Count > 0)
        {
            ChatMessageData tail = kept[^1];
            if (!tail.IsAssistant || tail.ToolCalls.Count == 0)
            {
                break;
            }

            var tailIds = tail.ToolCalls.Select(t => t.Id).ToHashSet(StringComparer.Ordinal);
            var answered = kept
                .Where(m => m.Sequence > tail.Sequence && m.Role == ChatRoles.Tool && m.ToolCallId != null)
                .Select(m => m.ToolCallId!)
                .ToHashSet(StringComparer.Ordinal);
            if (tailIds.All(answered.Contains))
            {
                break;
            }

            long removeFrom = tail.Sequence;
            kept.RemoveAll(m => m.Sequence >= removeFrom);
        }

        return kept;
    }

    public static string BuildSkippedToolResultJson()
        => JsonSerializer.Serialize(new { status = "skipped", reason = "user_replied_directly" });

    private static string MakeDeterministicId(string name, string arguments, int index)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(name + "\n" + arguments + "\n" + index.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        return "call_" + Convert.ToHexString(hash).ToLowerInvariant()[..20];
    }
}
