using Avalonia.Media;
using AvaloniaEdit;
using AvaloniaEdit.Highlighting;

namespace MyNote.Views;

public static class MarkdownHighlighting
{
    private static readonly Lazy<IHighlightingDefinition?> WarmPaperDefinition = new(CreateWarmPaperDefinition);

    public static void Apply(TextEditor editor)
    {
        IHighlightingDefinition? definition = WarmPaperDefinition.Value;
        if (definition != null)
        {
            editor.SyntaxHighlighting = definition;
        }
    }

    private static IHighlightingDefinition? CreateWarmPaperDefinition()
    {
        IHighlightingDefinition? definition = HighlightingManager.Instance.GetDefinition("MarkDown");
        if (definition == null)
        {
            return null;
        }

        SetColor(definition, "Heading", "#1B6BAB", FontWeight.Bold, FontStyle.Normal);
        SetColor(definition, "StrongEmphasis", "#22323A", FontWeight.Bold, null);
        SetColor(definition, "Emphasis", "#6B5B45", null, FontStyle.Italic);
        SetColor(definition, "Code", "#B34738", null, null);
        SetColor(definition, "BlockQuote", "#5A7A74", null, null);
        SetColor(definition, "Link", "#1F74B8", null, null);
        SetColor(definition, "Image", "#4A7E68", null, null);

        HighlightingColor? lineBreak = definition.GetNamedColor("LineBreak");
        if (lineBreak != null)
        {
            lineBreak.Background = null;
            lineBreak.Foreground = null;
        }

        return definition;
    }

    private static void SetColor(IHighlightingDefinition definition, string name, string foregroundHex, FontWeight? weight, FontStyle? style)
    {
        HighlightingColor? color = definition.GetNamedColor(name);
        if (color == null)
        {
            return;
        }

        color.Foreground = new SimpleHighlightingBrush(Color.Parse(foregroundHex));
        color.Background = null;
        if (weight.HasValue)
        {
            color.FontWeight = weight;
        }

        if (style.HasValue)
        {
            color.FontStyle = style;
        }
    }
}
