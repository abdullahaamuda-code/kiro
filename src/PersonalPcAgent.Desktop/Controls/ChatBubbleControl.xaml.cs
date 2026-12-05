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
    private string _rawMarkdown = string.Empty;
    private bool _isSpeaking;

    public event EventHandler<string>? SpeakRequested;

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
        ctrl.SetStatusLabel(statusLabel);
        return ctrl;
    }

    public static ChatBubbleControl CreateAssistantBubble(string markdownText)
    {
        var ctrl = new ChatBubbleControl
        {
            _rawMarkdown = markdownText ?? string.Empty
        };
        ctrl.BubbleBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
        ctrl.BubbleBorder.Background = (Brush)ctrl.FindResource("CardSurfaceBrush");
        ctrl.BubbleBorder.BorderBrush = (Brush)ctrl.FindResource("SubtleBorderBrush");
        ctrl.BubbleBorder.CornerRadius = new CornerRadius(12, 12, 12, 4);

        var renderer = new MarkdownMessageRenderer(ctrl);
        renderer.RenderInto(ctrl.ContentHost, ctrl._rawMarkdown);

        if (!string.IsNullOrWhiteSpace(ctrl._rawMarkdown))
        {
            ctrl.SpeakButton.Visibility = Visibility.Visible;
            ctrl.FooterRow.Visibility = Visibility.Visible;
        }

        return ctrl;
    }

    public void SetSpeakingState(bool isSpeaking)
    {
        _isSpeaking = isSpeaking;
        SpeakButton.Content = isSpeaking ? "\uE71A" : "\uE767";
        SpeakButton.Foreground = (Brush)FindResource(isSpeaking ? "AccentBrush" : "TextSecondaryBrush");
        SpeakButton.Background = isSpeaking ? (Brush)FindResource("AccentSoftBrush") : System.Windows.Media.Brushes.Transparent;
        SpeakButton.ToolTip = isSpeaking ? "Stop reading aloud" : "Read full reply aloud";
    }

    public void SetStatusLabel(string label)
    {
        StatusMetaText.Text = label;
        var hasLabel = !string.IsNullOrWhiteSpace(label);
        StatusMetaText.Visibility = hasLabel ? Visibility.Visible : Visibility.Collapsed;
        FooterRow.Visibility = (hasLabel || SpeakButton.Visibility == Visibility.Visible)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SpeakButton_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_rawMarkdown))
        {
            SpeakRequested?.Invoke(this, _rawMarkdown);
        }
    }
}
