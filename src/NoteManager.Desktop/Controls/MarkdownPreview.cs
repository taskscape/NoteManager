using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Inline = Avalonia.Controls.Documents.Inline;
using MarkdownParser = Markdig.Markdown;

namespace NoteManager.Desktop.Controls;

public sealed class MarkdownPreview : Border
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownPreview, string?>(nameof(Markdown));

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseYamlFrontMatter()
        .UsePipeTables()
        .UseTaskLists()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .DisableHtml()
        .Build();

    private static readonly FontFamily CodeFont = new("Cascadia Mono, Menlo, Consolas, monospace");

    private string? _renderedMarkdown;

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if ((change.Property == MarkdownProperty || change.Property == IsVisibleProperty)
            && IsVisible
            && !string.Equals(_renderedMarkdown, Markdown, StringComparison.Ordinal))
        {
            _renderedMarkdown = Markdown;
            Child = string.IsNullOrEmpty(_renderedMarkdown)
                ? null
                : RenderBlocks(MarkdownParser.Parse(_renderedMarkdown, Pipeline));
        }
    }

    private static StackPanel RenderBlocks(ContainerBlock blocks, double spacing = 8)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var block in blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var headingText = RenderText(heading.Inline);
                    headingText.FontSize = Math.Max(14, 26 - (heading.Level * 3));
                    headingText.FontWeight = FontWeight.SemiBold;
                    headingText.Margin = new Thickness(0, 4, 0, 0);
                    AutomationProperties.SetHeadingLevel(headingText, heading.Level);
                    panel.Children.Add(headingText);
                    break;
                case ParagraphBlock paragraph:
                    panel.Children.Add(RenderText(paragraph.Inline));
                    break;
                case YamlFrontMatterBlock:
                    break;
                case CodeBlock code:
                    var codeText = new SelectableTextBlock
                    {
                        Text = code.Lines.ToString(),
                        FontFamily = CodeFont,
                        FontSize = 13,
                        TextWrapping = TextWrapping.Wrap
                    };
                    var codePanel = new Border { Child = codeText, Padding = new Thickness(8, 6), CornerRadius = new CornerRadius(4) };
                    codePanel.Bind(BackgroundProperty, codePanel.GetResourceObservable("SubtleSurfaceBrush"));
                    panel.Children.Add(codePanel);
                    break;
                case QuoteBlock quote:
                    var quotePanel = new Border
                    {
                        Child = RenderBlocks(quote),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(8, 0, 0, 0)
                    };
                    quotePanel.Bind(BorderBrushProperty, quotePanel.GetResourceObservable("StrongBorderBrush"));
                    panel.Children.Add(quotePanel);
                    break;
                case ListBlock list:
                    panel.Children.Add(RenderList(list));
                    break;
                case Table table:
                    panel.Children.Add(RenderTable(table));
                    break;
                case ThematicBreakBlock:
                    var rule = new Border { Height = 1, Margin = new Thickness(0, 3) };
                    rule.Bind(BackgroundProperty, rule.GetResourceObservable("BorderBrush"));
                    panel.Children.Add(rule);
                    break;
            }
        }

        return panel;
    }

    private static StackPanel RenderList(ListBlock list)
    {
        var panel = new StackPanel { Spacing = list.IsLoose ? 6 : 2 };
        long number = long.TryParse(list.OrderedStart, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var marker = new TextBlock
            {
                Text = list.IsOrdered ? number.ToString(CultureInfo.InvariantCulture) + "." : "•",
                FontSize = 14
            };
            var content = RenderBlocks(item);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 7 };
            Grid.SetColumn(content, 1);
            row.Children.Add(marker);
            row.Children.Add(content);
            panel.Children.Add(row);
            number++;
        }

        return panel;
    }

    private static Grid RenderTable(Table table)
    {
        var grid = new Grid();
        var rows = table.OfType<TableRow>().ToArray();
        var columnCount = Math.Max(table.ColumnDefinitions.Count, rows.Select(row => row.Count).DefaultIfEmpty().Max());
        for (var columnIndex = 0; columnIndex < columnCount; columnIndex++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
        }

        foreach (var row in rows)
        {
            var rowIndex = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var columnIndex = 0; columnIndex < row.Count; columnIndex++)
            {
                var cell = (TableCell)row[columnIndex];
                var content = RenderBlocks(cell, spacing: 4);
                foreach (var text in content.Children.OfType<TextBlock>())
                {
                    if (row.IsHeader)
                    {
                        text.FontWeight = FontWeight.SemiBold;
                    }

                    var alignment = columnIndex < table.ColumnDefinitions.Count
                        ? table.ColumnDefinitions[columnIndex].Alignment
                        : null;
                    text.TextAlignment = alignment switch
                    {
                        TableColumnAlign.Center => TextAlignment.Center,
                        TableColumnAlign.Right => TextAlignment.Right,
                        _ => TextAlignment.Left
                    };
                }

                var border = new Border
                {
                    Child = content,
                    Padding = new Thickness(7, 5),
                    BorderThickness = new Thickness(columnIndex == 0 ? 1 : 0, rowIndex == 0 ? 1 : 0, 1, 1)
                };
                border.Bind(BorderBrushProperty, border.GetResourceObservable("BorderBrush"));
                if (row.IsHeader)
                {
                    border.Bind(BackgroundProperty, border.GetResourceObservable("SubtleSurfaceBrush"));
                }

                Grid.SetRow(border, rowIndex);
                Grid.SetColumn(border, columnIndex);
                grid.Children.Add(border);
            }
        }

        return grid;
    }

    private static SelectableTextBlock RenderText(ContainerInline? source)
    {
        var text = new SelectableTextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap };
        if (source is not null)
        {
            var inlines = text.Inlines!;
            AppendInlines(inlines, source);
            AutomationProperties.SetName(text, inlines.Text);
        }

        return text;
    }

    private static void AppendInlines(InlineCollection target, ContainerInline source)
    {
        foreach (var inline in source)
        {
            Inline? rendered = inline switch
            {
                LiteralInline literal => new Run(literal.Content.ToString()),
                CodeInline code => new Run(code.Content) { FontFamily = CodeFont },
                LineBreakInline { IsHard: true } => new LineBreak(),
                LineBreakInline => new Run(" "),
                HtmlEntityInline entity => new Run(entity.Transcoded.ToString()),
                AutolinkInline autoLink => RenderLink(autoLink.Url, autoLink.Url),
                LinkInline link => RenderLink(link),
                TaskList task => new Run(task.Checked ? "☑ " : "☐ "),
                EmphasisInline emphasis => RenderEmphasis(emphasis),
                ContainerInline container => RenderSpan(container, new Span()),
                _ => null
            };

            if (rendered is not null)
            {
                target.Add(rendered);
            }
        }
    }

    private static Span RenderEmphasis(EmphasisInline emphasis)
    {
        Span span = emphasis switch
        {
            { DelimiterChar: '~' } => new Span { TextDecorations = TextDecorations.Strikethrough },
            { DelimiterCount: 2 } => new Bold(),
            _ => new Italic()
        };
        return RenderSpan(emphasis, span);
    }

    private static Span RenderSpan(ContainerInline source, Span span)
    {
        AppendInlines(span.Inlines, source);
        return span;
    }

    private static Inline RenderLink(LinkInline link)
    {
        // The note's attachment stream displays local images and other documents.
        var label = new Span();
        AppendInlines(label.Inlines, link);
        return link.IsImage ? label : RenderLink(label.Inlines.Text, link.Url, label);
    }

    private static Inline RenderLink(string? text, string? url, Span? label = null)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
        {
            return new InlineUIContainer
            {
                Child = new HyperlinkButton
                {
                    Content = string.IsNullOrEmpty(text) ? url : text,
                    NavigateUri = uri,
                    FontSize = 14,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    VerticalContentAlignment = VerticalAlignment.Center
                }
            };
        }

        return label ?? (Inline)new Run(text);
    }
}
