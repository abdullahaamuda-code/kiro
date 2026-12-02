using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Kiro.Interop;
using Point = System.Windows.Point;

namespace Kiro.Controls;

/// <summary>One line in the picker: a section header or a selectable target.</summary>
public sealed class PickerRow
{
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public ScreenTarget? Target { get; init; }
    public bool IsHeader { get; init; }
    public bool IsSelected { get; init; }

    public Visibility HeaderVisibility => IsHeader ? Visibility.Visible : Visibility.Collapsed;
    public Visibility RowVisibility => IsHeader ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CheckVisibility => IsSelected ? Visibility.Visible : Visibility.Hidden;
}

public partial class TargetPickerWindow : Window
{
    public event EventHandler<ScreenTarget>? Picked;
    bool _closing;

    public TargetPickerWindow(IReadOnlyList<ScreenTarget> targets, ScreenTarget? current)
    {
        InitializeComponent();

        var rows = new List<PickerRow>();
        void Section(string header, IEnumerable<ScreenTarget> items)
        {
            var list = items.ToList();
            if (list.Count == 0) return;
            rows.Add(new PickerRow { Title = header, IsHeader = true });
            foreach (var t in list)
                rows.Add(new PickerRow
                {
                    Title = t.Title,
                    Subtitle = t.Subtitle,
                    Target = t,
                    IsSelected = current is not null && current.Kind == t.Kind && current.Handle == t.Handle
                });
        }
        Section("Displays", targets.Where(t => t.Kind == ScreenTargetKind.Monitor));
        Section("Windows", targets.Where(t => t.Kind == ScreenTargetKind.Window));
        Rows.ItemsSource = rows;

        SourceInitialized += (_, _) => Native.ExcludeFromCapture(new WindowInteropHelper(this).Handle);
        Closing += (_, _) => _closing = true;
        Deactivated += (_, _) => SafeClose();             // click anywhere else → dismiss
        KeyDown += (_, e) => { if (e.Key == Key.Escape) SafeClose(); };
    }

    void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        try { Close(); } catch (InvalidOperationException) { }
    }

    /// <summary>Centre under <paramref name="anchor"/> and clamp cleanly inside its monitor bounds across DPI setups.</summary>
    public void ShowBelow(FrameworkElement anchor)
    {
        var dpi = VisualTreeHelper.GetDpi(anchor);
        var px = anchor.PointToScreen(new Point(anchor.ActualWidth / 2, anchor.ActualHeight));
        var monitorPx = ScreenTargets.MonitorContaining(new System.Drawing.Rectangle((int)px.X, (int)px.Y, 1, 1)).Bounds;

        var monLeft = monitorPx.Left / dpi.DpiScaleX;
        var monRight = monitorPx.Right / dpi.DpiScaleX;
        var monTop = monitorPx.Top / dpi.DpiScaleY;
        var monBottom = monitorPx.Bottom / dpi.DpiScaleY;

        var desiredLeft = px.X / dpi.DpiScaleX - Width / 2;
        var desiredTop = px.Y / dpi.DpiScaleY - 8;

        Left = Math.Clamp(desiredLeft, monLeft + 4, Math.Max(monLeft + 4, monRight - Width - 4));
        Top = Math.Clamp(desiredTop, monTop + 4, Math.Max(monTop + 4, monBottom - 160));
        Show();
        Topmost = false;
        Topmost = true;
        Activate();
    }

    void Row_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is PickerRow { Target: { } target })
        {
            Picked?.Invoke(this, target);
            SafeClose();
        }
    }
}
