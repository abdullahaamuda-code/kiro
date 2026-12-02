using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PersonalPcAgent.Desktop.Controls.Markdown;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using UserControl = System.Windows.Controls.UserControl;

namespace PersonalPcAgent.Desktop.Controls;

/// <summary>
/// Modular chat bubble supporting User ("Sent") messages and full CommonMark + GFM Table/Link/Code
/// Assistant replies via <see cref="MarkdownMessageRenderer"/>.
/// </summary>
public partial class ChatBubbleControl : UserControl
{
    public ChatBubbleControl()
    {
        InitializeComponent();
    }

    public static ChatBubbleControl CreateUserBubble(string text, string statusLabel = "Sent")
    {
        var ctrl = new ChatBubbleControl();
        ctrl.BubbleBorder.HorizontalAlignment = HorizontalAlignment.Right;
        ctrl.BubbleBorder.MaxWidth = 440;
        ctrl.BubbleBorder.Background = (Brush)ctrl.FindResource("AccentSoftBrush");
        ctrl.BubbleBorder.BorderBrush = (Brush)ctrl.FindResource("AccentBrush");
        ctrl.BubbleBorder.CornerRadius = new CornerRadius(12, 12, 4, 12);

        var tb = new TextBlock
        {
            Text = text,
            FontFamily = (System.Windows.Media.FontFamily)ctrl.FindResource("AppFontFamily"),
            FontSize = 12.5,
            LineHeight = 18,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)ctrl.FindResource("TextPrimaryBrush")
        };
        ctrl.ContentHost.Children.Add(tb);
        ctrl.StatusMetaText.Text = statusLabel;
        ctrl.StatusMetaText.Visibility = Visibility.Visible;
        return ctrl;
    }

    public static ChatBubbleControl CreateAssistantBubble(string markdownText)
    {
        var ctrl = new ChatBubbleControl();
        ctrl.BubbleBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
        ctrl.BubbleBorder.Background = (Brush)ctrl.FindResource("CardSurfaceBrush");
        ctrl.BubbleBorder.BorderBrush = (Brush)ctrl.FindResource("SubtleBorderBrush");
        ctrl.BubbleBorder.CornerRadius = new CornerRadius(12, 12, 12, 4);

        var renderer = new MarkdownMessageRenderer(ctrl);
        renderer.RenderInto(ctrl.ContentHost, markdownText);
        return ctrl;
    }

    public void SetStatusLabel(string label)
    {
        StatusMetaText.Text = label;
        StatusMetaText.Visibility = string.IsNullOrWhiteSpace(label) ? Visibility.Collapsed : Visibility.Visible;
    }
}
