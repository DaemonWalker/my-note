using System.Text.Json;
using Avalonia.Headless.XUnit;
using MyNote.Models;
using MyNote.Services;
using MyNote.ViewModels;
using Xunit;

namespace MyNote.Tests;

[Collection("AvaloniaUi")]
public sealed class ExpansionEditExecutorTests
{
    private static string Args(object value) => JsonSerializer.Serialize(value);

    [AvaloniaFact]
    public async Task TolerantRouting_SpanAnchorsReplace_FullWidthWhitespaceRescue_AndContextDisambiguation()
    {
        using var ctx = await M5TestContext.CreateAsync();
        string docText = "前文A　段首锚 空格\r\n跨行目标句 。\n\n重复锚点\n\n前文B 段首锚 空格\n换行目标句\n\n重复锚点\n\n结尾。";
        await ctx.WriteNoteOnDiskAsync("目标", docText);
        var exec = new ExpansionEditExecutor(ctx.Workspace, ctx.Paths);
        const string rel = "2026-12/目标.md";

        // 宽容路由：mode 标成 insert_after 但 mode=insert_after 行为按插入处理；anchor 非空 replace_span 替换 anchor 本身
        string routeArgs = Args(new
        {
            summary = "路由",
            edits = new object[]
            {
                new { mode = "replace_span", anchor = "跨行目标句　。", content = "已替换跨行句" },
                new { mode = "weird_mode", start_anchor = "前文B 段首锚", end_anchor = "重复锚点", content = "整段新内容" }
            }
        });
        ApplyEditExecutionOutcome r = await exec.ExecuteAsync(routeArgs, "t1", rel, true);
        Assert.True(r.AllSucceeded, r.ResultJson);
        EditorTabViewModel tab = ctx.Workspace.Tabs.Single(t => t.RelativePath == rel);
        string expected = "前文A　段首锚 空格\r\n已替换跨行句\n\n重复锚点\n\n整段新内容\n\n结尾。";
        Assert.Equal(expected, tab.Document.Text);

        // contextBefore 消歧：只替换前文B 区域之外的“重复锚点”其中指定位置
        string dupOnlyPath = await ctx.WriteNoteOnDiskAsync("纯重复", "前文A\n\n重复锚点\n\n前文B\n\n重复锚点");
        string ctxArgs = Args(new
        {
            summary = "消歧",
            edits = new[] { new { mode = "replace", anchor = "重复锚点", contextBefore = "不匹配的前置", content = "已消歧" } }
        });
        var notMatchedContext = await exec.ExecuteAsync(ctxArgs, "t2", "2026-12/纯重复.md", true);
        Assert.False(notMatchedContext.AllSucceeded);
        Assert.Contains("ANCHOR_NOT_FOUND", notMatchedContext.ResultJson);
        Assert.Equal("前文A\n\n重复锚点\n\n前文B\n\n重复锚点", await File.ReadAllTextAsync(dupOnlyPath));

        string doc2 = "甲：共同锚点\n\n乙：共同锚点\n\n丙：共同锚点";
        await ctx.WriteNoteOnDiskAsync("消歧源", doc2);
        string adjacentArgs = Args(new
        {
            summary = "消歧2",
            edits = new[] { new { mode = "replace", anchor = "共同锚点", contextBefore = "乙：", content = "命中乙" } }
        });
        var disamb = await exec.ExecuteAsync(adjacentArgs, "t3", "2026-12/消歧源.md", true);
        Assert.True(disamb.AllSucceeded, disamb.ResultJson);
        EditorTabViewModel tab2 = ctx.Workspace.Tabs.Single(t => t.RelativePath == "2026-12/消歧源.md");
        Assert.Equal("甲：共同锚点\n\n乙：命中乙\n\n丙：共同锚点", tab2.Document.Text);
    }

    [AvaloniaFact]
    public async Task SpanMaxLength_Overlap_AndMalformedArguments_DoNotPartiallyCorruptOverlappedItems()
    {
        using var ctx = await M5TestContext.CreateAsync();
        string withinLimitBody = "START\n" + new string('字', 4050) + "\nEND";
        await ctx.WriteNoteOnDiskAsync("未超限长文", withinLimitBody);
        var exec = new ExpansionEditExecutor(ctx.Workspace, ctx.Paths);
        string replaceSpan = Args(new
        {
            summary = "区间替换",
            edits = new[] { new { mode = "replace_span", start_anchor = "START", end_anchor = "END", content = "短" } }
        });
        var withinLimit = await exec.ExecuteAsync(replaceSpan, "t0", "2026-12/未超限长文.md", true);
        Assert.True(withinLimit.AllSucceeded, withinLimit.ResultJson);
        Assert.Equal("短", ctx.Workspace.Tabs.Single(t => t.RelativePath == "2026-12/未超限长文.md").Document.Text);

        string longBody = "START\n" + new string('字', 10050) + "\nEND";
        await ctx.WriteNoteOnDiskAsync("长文", longBody);

        string spanTooLarge = Args(new
        {
            summary = "超长",
            edits = new[] { new { mode = "replace_span", start_anchor = "START", end_anchor = "END", content = "短" } }
        });
        var r1 = await exec.ExecuteAsync(spanTooLarge, "t1", "2026-12/长文.md", true);
        Assert.Contains("SPAN_TOO_LARGE", r1.ResultJson);
        Assert.Equal(longBody, ctx.Workspace.Tabs.Single(t => t.RelativePath == "2026-12/长文.md").Document.Text);

        await ctx.WriteNoteOnDiskAsync("重叠", "共同片段在这里，后面还有内容。");
        string overlap = Args(new
        {
            summary = "重叠",
            edits = new[]
            {
                new { mode = "replace", anchor = "共同片段", content = "A" },
                new { mode = "replace", anchor = "共同片段在这里", content = "B" }
            }
        });
        var r2 = await exec.ExecuteAsync(overlap, "t2", "2026-12/重叠.md", true);
        Assert.False(r2.AllSucceeded);
        Assert.Equal(2, r2.ResultJson.Split("OVERLAPPING_EDITS").Length - 1);
        Assert.Equal("共同片段在这里，后面还有内容。", ctx.Workspace.Tabs.Single(t => t.RelativePath == "2026-12/重叠.md").Document.Text);

        var invalid = await exec.ExecuteAsync("{\"summary\":\"残缺\",", "t3", "2026-12/重叠.md", true);
        Assert.Contains("INVALID_ARGUMENTS", invalid.ResultJson);
        Assert.Contains("received_keys", invalid.ResultJson);
        Assert.DoesNotContain("共同片段在这里", invalid.ResultJson);

        var missingContent = await exec.ExecuteAsync("{\"summary\":\"s\",\"edits\":[{\"mode\":\"replace\",\"anchor\":\"共同片段\"}]}", "t4", "2026-12/重叠.md", true);
        Assert.Contains("INVALID_ARGUMENTS", missingContent.ResultJson);
        Assert.Contains("content", missingContent.ResultJson);

        var traversal = await exec.ExecuteAsync(overlap, "t5", "../outside.md", true);
        Assert.Contains("INVALID_PATH", traversal.ResultJson);
    }
}
