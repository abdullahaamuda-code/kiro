using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Inline = System.Windows.Documents.Inline;
using Orientation = System.Windows.Controls.Orientation;
using Panel = System.Windows.Controls.Panel;
using Table = Markdig.Extensions.Tables.Table;
using TableCell = Markdig.Extensions.Tables.TableCell;
using TableRow = Markdig.Extensions.Tables.TableRow;
using TextBox = System.Windows.Controls.TextBox;

namespace PersonalPcAgent.Desktop.Controls.Markdown;

/// <summary>
/// Modular Markdig AST renderer converting CommonMark + GFM tables, lists, links,
/// headings, blockquotes, and copyable code blocks into native themed WPF controls.
/// </summary>
public sealed class MarkdownMessageRenderer
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UsePipeTables()
        .UseAutoLinks()
        .UseEmphasisExtras()
        .UseTaskLists()
        .Build();

    private readonly FrameworkElement _resourceScope;
    private readonly FontFamily _appFont;
    private readonly FontFamily _monoFont;
    private readonly Brush _textPrimary;
    private readonly Brush _textSecondary;
    private readonly Brush _textMuted;
    private readonly Brush _accent;
    private readonly Brush _accentSoft;
    private readonly Brush _cardElevated;
    private readonly Brush _inputSurface;
    private readonly Brush _subtleBorder;

    public MarkdownMessageRenderer(FrameworkElement resourceScope)
    {
        _resourceScope = resourceScope;
        _appFont = (FontFamily)resourceScope.FindResource("AppFontFamily");
        _monoFont = (FontFamily)resourceScope.FindResource("MonoFontFamily");
        _textPrimary = (Brush)resourceScope.FindResource("TextPrimaryBrush");
        _textSecondary = (Brush)resourceScope.FindResource("TextSecondaryBrush");
        _textMuted = (Brush)resourceScope.FindResource("TextMutedBrush");
        _accent = (Brush)resourceScope.FindResource("AccentBrush");
        _accentSoft = (Brush)resourceScope.FindResource("AccentSoftBrush");
        _cardElevated = (Brush)resourceScope.FindResource("CardElevatedBrush");
        _inputSurface = (Brush)resourceScope.FindResource("InputSurfaceBrush");
        _subtleBorder = (Brush)resourceScope.FindResource("SubtleBorderBrush");
    }

    public void RenderInto(Panel host, string? markdown)
    {
        host.Children.Clear();
        var doc = Markdig.Markdown.Parse(markdown ?? string.Empty, Pipeline);
        RenderBlocks(doc, host, indentLevel: 0);

        if (host.Children.Count > 0 && host.Children[^1] is FrameworkElement last)
        {
            last.Margin = new Thickness(last.Margin.Left, last.Margin.Top, last.Margin.Right, 0);
        }
    }

    private void RenderBlocks(ContainerBlock container, Panel host, int indentLevel)
    {
        foreach (var block in container)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    host.Children.Add(RenderHeading(heading));
                    break;
                case ParagraphBlock paragraph:
                    host.Children.Add(RenderParagraph(paragraph, marginBottom: 6));
                    break;
                case ListBlock list:
                    host.Children.Add(RenderList(list, indentLevel));
                    break;
                case Table table:
                    host.Children.Add(RenderTable(table));
                    break;
                case FencedCodeBlock fenced:
                    host.Children.Add(RenderCodeBlock(fenced.Info, ExtractLeafLines(fenced)));
                    break;
                case CodeBlock code:
                    host.Children.Add(RenderCodeBlock(null, ExtractLeafLines(code)));
                    break;
                case QuoteBlock quote:
                    host.Children.Add(RenderQuote(quote, indentLevel));
                    break;
                case ThematicBreakBlock:
                    host.Children.Add(new Border
                    {
                        Height = 1,
                        Background = _subtleBorder,
                        Margin = new Thickness(0, 6, 0, 8)
                    });
                    break;
            }
        }
    }

    private TextBlock RenderHeading(HeadingBlock heading)
    {
        var size = heading.Level switch
        {
            1 => 15.5,
            2 => 14.0,
            3 => 13.0,
            _ => 12.5
        };

        var tb = new TextBlock
        {
            FontFamily = _appFont,
            FontSize = size,
            FontWeight = FontWeights.SemiBold,
            LineHeight = size + 6,
            Foreground = _textPrimary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 5)
        };
        AppendInlines(tb.Inlines, heading.Inline);
        return tb;
    }

    private TextBlock RenderParagraph(ParagraphBlock paragraph, double marginBottom, double fontSize = 12.5)
    {
        var tb = new TextBlock
        {
            FontFamily = _appFont,
            FontSize = fontSize,
            LineHeight = fontSize + 6,
            Foreground = _textPrimary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, marginBottom)
        };
        AppendInlines(tb.Inlines, paragraph.Inline);
        return tb;
    }

    private UIElement RenderList(ListBlock list, int indentLevel)
    {
        var stack = new StackPanel
        {
            Margin = new Thickness(indentLevel > 0 ? 12 : 0, 0, 0, 6),
            Background = System.Windows.Media.Brushes.Transparent
        };

        var ordinal = 1;
        if (list.IsOrdered && int.TryParse(list.OrderedStart, out var parsedStart))
        {
            ordinal = parsedStart;
        }

        foreach (var itemObj in list)
        {
            if (itemObj is not ListItemBlock item)
            {
                continue;
            }

            var row = new Grid { Margin = new Thickness(0, 0, 0, 4), Background = System.Windows.Media.Brushes.Transparent };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(list.IsOrdered ? 22 : 16) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var marker = new TextBlock
            {
                Text = list.IsOrdered ? $"{ordinal}." : "•",
                FontFamily = _appFont,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = _accent,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(2, 0, 0, 0)
            };
            Grid.SetColumn(marker, 0);
            row.Children.Add(marker);

            var bodyPanel = new StackPanel { Background = System.Windows.Media.Brushes.Transparent };
            foreach (var sub in item)
            {
                switch (sub)
                {
                    case ParagraphBlock p:
                        bodyPanel.Children.Add(RenderParagraph(p, marginBottom: 2));
                        break;
                    case ListBlock nestedList:
                        bodyPanel.Children.Add(RenderList(nestedList, indentLevel + 1));
                        break;
                    case FencedCodeBlock fenced:
                        bodyPanel.Children.Add(RenderCodeBlock(fenced.Info, ExtractLeafLines(fenced)));
                        break;
                    case CodeBlock code:
                        bodyPanel.Children.Add(RenderCodeBlock(null, ExtractLeafLines(code)));
                        break;
                    case QuoteBlock quote:
                        bodyPanel.Children.Add(RenderQuote(quote, indentLevel + 1));
                        break;
                    case Table nestedTable:
                        bodyPanel.Children.Add(RenderTable(nestedTable));
                        break;
                }
            }

            Grid.SetColumn(bodyPanel, 1);
            row.Children.Add(bodyPanel);
            stack.Children.Add(row);
            ordinal++;
        }

        return stack;
    }

    private UIElement RenderTable(Table table)
    {
        var grid = new Grid { Background = System.Windows.Media.Brushes.Transparent };

        var maxCols = 0;
        foreach (var rowObj in table)
        {
            if (rowObj is TableRow tr)
            {
                maxCols = Math.Max(maxCols, tr.Count);
            }
        }

        if (maxCols == 0)
        {
            return new Border();
        }

        for (var c = 0; c < maxCols; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 76 });
        }

        var rowIdx = 0;
        foreach (var rowObj in table)
        {
            if (rowObj is not TableRow tr)
            {
                continue;
            }

            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var isHeader = tr.IsHeader;
            var rowBg = isHeader
                ? _cardElevated
                : (rowIdx % 2 == 0 ? new SolidColorBrush(Color.FromArgb(0x0D, 0xFF, 0xFF, 0xFF)) : System.Windows.Media.Brushes.Transparent);

            for (var c = 0; c < maxCols; c++)
            {
                var cellContainer = new Border
                {
                    Background = rowBg,
                    BorderBrush = _subtleBorder,
                    BorderThickness = new Thickness(0, isHeader ? 0 : 1, c < maxCols - 1 ? 1 : 0, 0),
                    Padding = new Thickness(9, 6, 9, 6)
                };

                if (c < tr.Count && tr[c] is TableCell tc)
                {
                    var alignment = HorizontalAlignment.Left;
                    if (c < table.ColumnDefinitions.Count && table.ColumnDefinitions[c].Alignment is TableColumnAlign align)
                    {
                        alignment = align switch
                        {
                            TableColumnAlign.Center => HorizontalAlignment.Center,
                            TableColumnAlign.Right => HorizontalAlignment.Right,
                            _ => HorizontalAlignment.Left
                        };
                    }

                    var tb = new TextBlock
                    {
                        FontFamily = _appFont,
                        FontSize = 11.8,
                        FontWeight = isHeader ? FontWeights.SemiBold : FontWeights.Normal,
                        Foreground = isHeader ? _textPrimary : _textSecondary,
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 220,
                        HorizontalAlignment = alignment
                    };

                    foreach (var sub in tc)
                    {
                        if (sub is ParagraphBlock p)
                        {
                            AppendInlines(tb.Inlines, p.Inline);
                        }
                    }

                    cellContainer.Child = tb;
                }

                Grid.SetRow(cellContainer, rowIdx);
                Grid.SetColumn(cellContainer, c);
                grid.Children.Add(cellContainer);
            }

            rowIdx++;
        }

        return new Border
        {
            Background = _inputSurface,
            BorderBrush = _subtleBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(0, 2, 0, 8),
            ClipToBounds = true,
            Child = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Background = System.Windows.Media.Brushes.Transparent,
                Content = grid
            }
        };
    }

    private UIElement RenderCodeBlock(string? language, string code)
    {
        var trimmed = code.TrimEnd('\r', '\n');
        var copyBtn = new Button
        {
            Content = "Copy",
            Style = (Style)_resourceScope.FindResource("ModernButton"),
            Padding = new Thickness(8, 2, 8, 2),
            FontSize = 10.5
        };
        copyBtn.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(trimmed);
                copyBtn.Content = "Copied";
            }
            catch
            {
                // Ignore clipboard lock errors gracefully.
            }
        };

        var header = new Grid { Margin = new Thickness(0, 0, 0, 6), Background = System.Windows.Media.Brushes.Transparent };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(language) ? "code" : language.Trim(),
            FontFamily = _monoFont,
            FontSize = 10.5,
            Foreground = _textMuted,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(copyBtn, 1);
        header.Children.Add(copyBtn);

        var body = new TextBox
        {
            Text = trimmed,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            Foreground = _textPrimary,
            FontFamily = _monoFont,
            FontSize = 11.5,
            TextWrapping = TextWrapping.NoWrap,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
        };

        var container = new StackPanel { Background = System.Windows.Media.Brushes.Transparent };
        container.Children.Add(header);
        container.Children.Add(body);

        return new Border
        {
            Background = _inputSurface,
            BorderBrush = _subtleBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(9),
            Padding = new Thickness(10, 7, 10, 8),
            Margin = new Thickness(0, 2, 0, 8),
            Child = container
        };
    }

    private UIElement RenderQuote(QuoteBlock quote, int indentLevel)
    {
        var inner = new StackPanel { Background = System.Windows.Media.Brushes.Transparent };
        RenderBlocks(quote, inner, indentLevel);

        return new Border
        {
            Background = _accentSoft,
            BorderBrush = _accent,
            BorderThickness = new Thickness(3, 0, 0, 0),
            CornerRadius = new CornerRadius(0, 8, 8, 0),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 2, 0, 8),
            Child = inner
        };
    }

    private void AppendInlines(InlineCollection target, ContainerInline? container)
    {
        if (container is null)
        {
            return;
        }

        foreach (var inline in container)
        {
            switch (inline)
            {
                case LiteralInline lit:
                    target.Add(new Run(lit.Content.ToString()));
                    break;
                case LineBreakInline lb:
                    target.Add(lb.IsHard ? new LineBreak() : new Run(" "));
                    break;
                case CodeInline code:
                    target.Add(new Run(code.Content)
                    {
                        FontFamily = _monoFont,
                        FontSize = 11.5,
                        Foreground = _accent,
                        Background = _inputSurface
                    });
                    break;
                case EmphasisInline emp:
                    var span = new Span();
                    if (emp.DelimiterChar == '~' && emp.DelimiterCount == 2)
                    {
                        span.TextDecorations = TextDecorations.Strikethrough;
                    }
                    else if (emp.DelimiterCount >= 2)
                    {
                        span.FontWeight = FontWeights.SemiBold;
                    }
                    else
                    {
                        span.FontStyle = FontStyles.Italic;
                        span.Foreground = _textSecondary;
                    }
                    AppendInlines(span.Inlines, emp);
                    target.Add(span);
                    break;
                case LinkInline link:
                    AddLinkInline(target, link);
                    break;
                case AutolinkInline autoLink:
                    AddUrlHyperlink(target, autoLink.Url, autoLink.Url);
                    break;
                case ContainerInline nested:
                    AppendInlines(target, nested);
                    break;
            }
        }
    }

    private void AddLinkInline(InlineCollection target, LinkInline link)
    {
        var url = link.GetDynamicUrl?.Invoke() ?? link.Url ?? string.Empty;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            var fallback = new Span { Foreground = _textPrimary };
            AppendInlines(fallback.Inlines, link);
            target.Add(fallback);
            return;
        }

        var hyper = new Hyperlink
        {
            NavigateUri = uri,
            Foreground = _accent,
            TextDecorations = null,
            ToolTip = url
        };

        if (link.FirstChild is not null)
        {
            AppendInlines(hyper.Inlines, link);
        }
        else
        {
            hyper.Inlines.Add(new Run(uri.Host));
        }

        hyper.Inlines.Add(new Run(" ↗") { FontSize = 10.5, Foreground = _textMuted });
        hyper.RequestNavigate += (_, e) =>
        {
            OpenUrlSafely(e.Uri);
            e.Handled = true;
        };
        target.Add(hyper);
    }

    private void AddUrlHyperlink(InlineCollection target, string url, string label)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            target.Add(new Run(label));
            return;
        }

        var display = label == url && uri.Host.Length > 0
            ? $"{uri.Host}{(uri.AbsolutePath.Length > 1 ? uri.AbsolutePath.TrimEnd('/') : string.Empty)}"
            : label;
        if (display.Length > 52)
        {
            display = display[..49] + "...";
        }

        var hyper = new Hyperlink(new Run(display))
        {
            NavigateUri = uri,
            Foreground = _accent,
            TextDecorations = null,
            ToolTip = url
        };
        hyper.Inlines.Add(new Run(" ↗") { FontSize = 10.5, Foreground = _textMuted });
        hyper.RequestNavigate += (_, e) =>
        {
            OpenUrlSafely(e.Uri);
            e.Handled = true;
        };
        target.Add(hyper);
    }

    private static string ExtractLeafLines(LeafBlock leaf)
    {
        return leaf.Lines.ToString();
    }

    private static void OpenUrlSafely(Uri uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore browser launch errors gracefully.
        }
    }
}
