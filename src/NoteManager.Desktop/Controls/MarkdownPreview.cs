using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Markdig;
using Markdig.Extensions.EmphasisExtras;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Extensions.Yaml;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using NoteManager.App.Models;
using NoteManager.App.Services;
using Inline = Avalonia.Controls.Documents.Inline;
using MarkdownParser = Markdig.Markdown;

namespace NoteManager.Desktop.Controls;

public sealed class MarkdownPreview : Border
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownPreview, string?>(nameof(Markdown));

    public static readonly StyledProperty<EmbeddedMediaReference[]?> AttachmentsProperty =
        AvaloniaProperty.Register<MarkdownPreview, EmbeddedMediaReference[]?>(nameof(Attachments));

    public static readonly DirectProperty<MarkdownPreview, EmbeddedMediaReference[]> TrailingAttachmentsProperty =
        AvaloniaProperty.RegisterDirect<MarkdownPreview, EmbeddedMediaReference[]>(
            nameof(TrailingAttachments), preview => preview.TrailingAttachments);

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseYamlFrontMatter()
        .UsePipeTables()
        .UseTaskLists()
        .UseEmphasisExtras(EmphasisExtraOptions.Strikethrough)
        .DisableHtml()
        .Build();

    private static readonly FontFamily CodeFont = new("Cascadia Mono, Menlo, Consolas, monospace");

    // Reading typography: body size is unchanged, with roomier leading and a comfortable measure.
    private const double BodyFontSize = 14;
    private const double BodyLineHeight = 22;
    private const double CodeFontSize = 12.5;
    private const double ReadableWidth = 780;
    private const int MaximumSourceLength = 128 * 1024;
    private const int BackgroundParseLength = 8 * 1024;
    private const int MaximumSyntaxNodes = 2_048;
    private const int MaximumTableCells = 512;

    private string? _renderedMarkdown;
    private EmbeddedMediaReference[]? _renderedAttachments;
    private EmbeddedMediaReference[] _trailingAttachments = [];
    private CancellationTokenSource? _previewCancellation;

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    public EmbeddedMediaReference[]? Attachments
    {
        get => GetValue(AttachmentsProperty);
        set => SetValue(AttachmentsProperty, value);
    }

    public EmbeddedMediaReference[] TrailingAttachments
    {
        get => _trailingAttachments;
        private set => SetAndRaise(TrailingAttachmentsProperty, ref _trailingAttachments, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == MarkdownProperty || change.Property == IsVisibleProperty || change.Property == AttachmentsProperty)
        {
            RefreshPreview();
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RefreshPreview();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ClearPreview();
        base.OnDetachedFromVisualTree(e);
    }

    private void RefreshPreview()
    {
        if (!IsVisible)
        {
            ClearPreview();
            TrailingAttachments = Attachments ?? [];
            return;
        }

        var source = Markdown;
        if (string.Equals(_renderedMarkdown, source, StringComparison.Ordinal)
            && ReferenceEquals(_renderedAttachments, Attachments))
        {
            return;
        }

        ClearPreview();
        _renderedMarkdown = source;
        _renderedAttachments = Attachments;
        if (string.IsNullOrEmpty(source))
        {
            TrailingAttachments = Attachments ?? [];
            return;
        }

        if (source.Length > MaximumSourceLength)
        {
            ShowDocument(null);
        }
        else if (source.Length <= BackgroundParseLength)
        {
            try
            {
                ShowDocument(ParseBounded(source, CancellationToken.None));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                new ApplicationActivityLog().TryWriteOperationFailure("Preview Markdown", error);
                ShowDocument(null);
            }
        }
        else
        {
            TrailingAttachments = [];
            var cancellation = new CancellationTokenSource();
            _previewCancellation = cancellation;
            _ = ParsePreviewAsync(source, cancellation);
        }
    }

    private void ClearPreview()
    {
        _previewCancellation?.Cancel();
        _previewCancellation = null;
        _renderedMarkdown = null;
        _renderedAttachments = null;
        Child = null;
    }

    private async Task ParsePreviewAsync(string source, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        try
        {
            var document = await Task.Run(() => ParseBounded(source, token), token).ConfigureAwait(false);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_previewCancellation, cancellation))
                {
                    _previewCancellation = null;
                    ShowDocument(document);
                }
            }, DispatcherPriority.Background, token);
        }
        catch (Exception error) when (token.IsCancellationRequested && error is OperationCanceledException or ObjectDisposedException)
        {
            // A different note or editor mode replaced this preview.
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            new ApplicationActivityLog().TryWriteOperationFailure("Preview Markdown", error);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_previewCancellation, cancellation))
                {
                    _previewCancellation = null;
                    ShowDocument(null);
                }
            });
        }
        finally
        {
            // Keep the token source alive until parsing and dispatch have both finished.
            cancellation.Dispose();
        }
    }

    private sealed record ParsedPreview(MarkdownDocument Document, Dictionary<int, string[]> EmbedBlocks);

    private static ParsedPreview? ParseBounded(string source, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var document = MarkdownParser.Parse(source, Pipeline);
        var nodes = 0;
        var cells = 0;
        foreach (var node in document.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++nodes > MaximumSyntaxNodes || (node is TableCell && ++cells > MaximumTableCells))
            {
                return null;
            }
        }

        // Only replace paragraphs made entirely of active embeds. The metadata parser
        // excludes examples inside code and comments, while preserving escaped filenames.
        var blocks = new Dictionary<int, string[]>();
        var embeds = MarkdownMetadataParser.ParseActiveEmbeds(source).ToDictionary(embed => embed.Start);
        foreach (var paragraph in document.OfType<ParagraphBlock>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var position = paragraph.Span.Start;
            if (!embeds.ContainsKey(position))
            {
                continue;
            }

            var targets = new List<string>();
            while (position <= paragraph.Span.End && embeds.TryGetValue(position, out var embed))
            {
                targets.Add(ObsidianEmbedTarget.GetRawPath(embed.ResolutionTarget));
                position += embed.Length;
                while (position <= paragraph.Span.End && char.IsWhiteSpace(source[position]))
                {
                    position++;
                }
            }

            if (position > paragraph.Span.End)
            {
                blocks.Add(paragraph.Span.Start, targets.ToArray());
            }
        }

        return new ParsedPreview(document, blocks);
    }

    private void ShowDocument(ParsedPreview? document)
    {
        if (document is null)
        {
            TrailingAttachments = Attachments ?? [];
            Child = new TextBlock
            {
                Text = "This note is too large or complex to preview. Select Edit to read the Markdown source.",
                TextWrapping = TextWrapping.Wrap
            };
            return;
        }

        // Use the vault's resolved references only. Never open a path taken directly from Markdown.
        var attachments = Attachments ?? [];
        var byTarget = attachments.ToLookup(media => media.Target, StringComparer.Ordinal);
        var shown = new HashSet<EmbeddedMediaReference>();
        var inline = new Dictionary<int, EmbeddedMediaReference[]>();
        foreach (var (position, targets) in document.EmbedBlocks)
        {
            if (targets.All(byTarget.Contains))
            {
                inline[position] = targets.Select(target => byTarget[target].First()).Where(shown.Add).ToArray();
            }
        }

        TrailingAttachments = attachments.Where(media => !shown.Contains(media)).ToArray();
        var preview = RenderBlocks(document.Document, inline: inline);
        preview.MaxWidth = ReadableWidth;
        preview.HorizontalAlignment = inline.Count == 0 ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        Child = preview;
    }

    private static StackPanel RenderBlocks(ContainerBlock blocks, double spacing = 10,
        Dictionary<int, EmbeddedMediaReference[]>? inline = null)
    {
        var panel = new StackPanel { Spacing = spacing };
        foreach (var block in blocks)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    var headingText = RenderText(heading.Inline);
                    headingText.FontSize = heading.Level switch
                    {
                        1 => 22,
                        2 => 18,
                        3 => 16,
                        _ => BodyFontSize
                    };
                    headingText.LineHeight = double.NaN;
                    headingText.FontWeight = heading.Level == 1 ? FontWeight.Bold : FontWeight.SemiBold;
                    // Space above a heading groups it with the text it introduces.
                    headingText.Margin = new Thickness(0, panel.Children.Count == 0 ? 0 : heading.Level <= 2 ? 10 : 4, 0, 0);
                    AutomationProperties.SetHeadingLevel(headingText, heading.Level);
                    panel.Children.Add(headingText);
                    break;
                case ParagraphBlock paragraph when inline?.TryGetValue(paragraph.Span.Start, out var media) == true:
                    foreach (var attachment in media)
                    {
                        panel.Children.Add(new EmbeddedMediaViewer { Media = attachment });
                    }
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
                        FontSize = CodeFontSize,
                        LineHeight = 19,
                        TextWrapping = TextWrapping.Wrap
                    };
                    var codePanel = new Border { Child = codeText, Padding = new Thickness(12, 9), CornerRadius = new CornerRadius(6) };
                    codePanel.Bind(BackgroundProperty, codePanel.GetResourceObservable("SubtleSurfaceBrush"));
                    panel.Children.Add(codePanel);
                    break;
                case QuoteBlock quote:
                    var quotePanel = new Border
                    {
                        Child = RenderBlocks(quote),
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        Padding = new Thickness(14, 2, 0, 2)
                    };
                    quotePanel.Bind(BorderBrushProperty, quotePanel.GetResourceObservable("StrongBorderBrush"));
                    quotePanel.Bind(TextElement.ForegroundProperty, quotePanel.GetResourceObservable("TextSecondaryBrush"));
                    panel.Children.Add(quotePanel);
                    break;
                case ListBlock list:
                    panel.Children.Add(RenderList(list));
                    break;
                case Table table:
                    panel.Children.Add(RenderTable(table));
                    break;
                case ThematicBreakBlock:
                    var rule = new Border { Height = 1, Margin = new Thickness(0, 6) };
                    rule.Bind(BackgroundProperty, rule.GetResourceObservable("BorderBrush"));
                    panel.Children.Add(rule);
                    break;
            }
        }

        return panel;
    }

    private static StackPanel RenderList(ListBlock list)
    {
        var panel = new StackPanel { Spacing = list.IsLoose ? 8 : 3 };
        long number = long.TryParse(list.OrderedStart, CultureInfo.InvariantCulture, out var start) ? start : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var marker = new TextBlock
            {
                Text = list.IsOrdered ? number.ToString(CultureInfo.InvariantCulture) + "." : "•",
                FontSize = BodyFontSize,
                LineHeight = BodyLineHeight,
                // A fixed marker column keeps "9." and "10." items aligned.
                MinWidth = list.IsOrdered ? 18 : 10,
                TextAlignment = list.IsOrdered ? TextAlignment.Right : TextAlignment.Center
            };
            marker.Bind(TextBlock.ForegroundProperty, marker.GetResourceObservable("TextSecondaryBrush"));
            var content = RenderBlocks(item);
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8, Margin = new Thickness(2, 0, 0, 0) };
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
                    Padding = new Thickness(10, 6),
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
        var text = new SelectableTextBlock { FontSize = BodyFontSize, LineHeight = BodyLineHeight, TextWrapping = TextWrapping.Wrap };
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
                    FontSize = BodyFontSize,
                    MinHeight = 0,
                    Padding = new Thickness(0),
                    VerticalContentAlignment = VerticalAlignment.Center
                }
            };
        }

        return label ?? (Inline)new Run(text);
    }
}
