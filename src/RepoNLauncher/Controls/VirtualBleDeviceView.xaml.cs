using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RepoNLauncher.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using UserControl = System.Windows.Controls.UserControl;

namespace RepoNLauncher.Controls;

/// <summary>One virtual Bluetooth device. Each has a view of its own, so its log stays where it was read.</summary>
public partial class VirtualBleDeviceView : UserControl
{
    // How long after the wheel or a key the log's moving is its doing.
    private const int UserScrollMs = 300;

    private ScrollViewer? _scroller;
    private bool _following = true;
    private long _userScrolledAt = -UserScrollMs;

    public VirtualBleDeviceView() => InitializeComponent();

    private bool UserScrolling =>
        Environment.TickCount64 - _userScrolledAt < UserScrollMs
        || (LogList.IsMouseOver && Mouse.LeftButton == MouseButtonState.Pressed);

    private void SetFollowing(bool following)
    {
        _following = following;
        JumpToPresentButton.Visibility = following ? Visibility.Collapsed : Visibility.Visible;
    }

    private void JumpToPresent_Click(object sender, RoutedEventArgs e)
    {
        SetFollowing(true);
        _scroller?.ScrollToEnd();
    }

    // Lines come, wrap anew or the window changes size: whatever moved, it decides from where the view is now and whether
    // it's following. While another device is shown nothing moves, and it catches up when it's back.
    private void Log_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // The column headers have a scroller of their own.
        if (e.OriginalSource is not ScrollViewer viewer || !ReferenceEquals(viewer.TemplatedParent, LogList)) return;
        _scroller = viewer;

        // At the bottom, however it got there: following.
        if (viewer.VerticalOffset >= viewer.ScrollableHeight - 1) SetFollowing(true);
        else if (!_following) return;
        // Moved up by the user, or with nothing else changing: reading, so it stays there. Lines that come into view can
        // turn out taller than expected, so the log's height may change with the user's scroll as well.
        else if (e.VerticalChange < 0 && (UserScrolling || (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0))) SetFollowing(false);
        // More lines, or a resize. Those measured on the way down can bring another change here, until it rests at the bottom.
        else viewer.ScrollToEnd();
    }

    private void Log_PreviewMouseWheel(object sender, MouseWheelEventArgs e) => _userScrolledAt = Environment.TickCount64;

    // The bytes and what they mean share the room the other columns leave, so they're read without scrolling sideways. In
    // a narrow window that takes the last column's too, which is scrolled to.
    private void Log_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        var room = e.NewSize.Width - SystemParameters.VerticalScrollBarWidth - 12
            - ((GridView)LogList.View).Columns.Where(c => c != BytesColumn && c != MeaningColumn).Sum(c => c.ActualWidth > 0 ? c.ActualWidth : c.Width);
        if (room < 500) room += WithColumn.ActualWidth > 0 ? WithColumn.ActualWidth : WithColumn.Width;
        BytesColumn.Width = Math.Max(180, room * 0.35);
        MeaningColumn.Width = Math.Max(200, room - BytesColumn.Width);
    }

    private void Log_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _userScrolledAt = Environment.TickCount64;
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control || LogList.SelectedItems.Count == 0) return;
        var rows = LogList.SelectedItems.Cast<BleLogRow>().OrderBy(r => r.Entry.Time).ToList();
        (DataContext as VirtualBleDeviceViewModel)?.Copy(string.Join(Environment.NewLine, rows), rows.Count == 1 ? "Copied the line." : $"Copied {rows.Count} lines.");
        e.Handled = true;
    }
}
