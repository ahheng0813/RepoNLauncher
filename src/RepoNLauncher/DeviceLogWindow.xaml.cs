using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using RepoNLauncher.ViewModels;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace RepoNLauncher;

/// <summary>
/// A device's own log, live, in a window of its own: what every app on it writes and Android's own lines, whether or not
/// the dashboard runs an app there. The Phone screen's Console opens it when the dashboard hasn't run anything on the
/// device. One window per device; it reads the log while it's open.
/// </summary>
public partial class DeviceLogWindow : Window
{
    private static readonly Dictionary<string, DeviceLogWindow> OpenWindows = new();

    // Where each device's window was when it closed, so opening it again puts it back there (until the app closes).
    private static readonly Dictionary<string, (Rect Bounds, bool Maximized)> LastPlaces = new();

    private readonly DeviceLogViewModel _viewModel;
    private bool _maximizeOnceMade;

    private DeviceLogWindow(DeviceLogViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        Title = $"{viewModel.Title} - Repo'N'Launcher";

        SourceInitialized += (_, _) =>
        {
            NativeMethods.UseThemedTitleBar(new WindowInteropHelper(this).Handle);
            if (_maximizeOnceMade) WindowState = WindowState.Maximized;
        };
        Loaded += (_, _) =>
        {
            NextScreenButton.Visibility = Screen.AllScreens.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
            viewModel.Start();
        };
        Closing += (_, _) => LastPlaces[viewModel.Device.Serial] = (
            WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds,
            WindowState == WindowState.Maximized);
        Closed += (_, _) =>
        {
            OpenWindows.Remove(viewModel.Device.Serial);
            viewModel.Close();
            DataContext = null;
        };
    }

    /// <summary>Brings the device's log window to the front, opening one if it has none.</summary>
    public static void ShowFor(string serial, Func<DeviceLogViewModel?> create)
    {
        if (OpenWindows.TryGetValue(serial, out var open))
        {
            NativeMethods.BringToFront(open);
            return;
        }
        if (create() is not { } viewModel) return;

        var window = new DeviceLogWindow(viewModel);
        OpenWindows[serial] = window;
        window.PlaceFirst(serial);
        window.Show();
    }

    /// <summary>Closes every log window; they aren't the dashboard's own, so they'd keep the app open.</summary>
    public static void CloseAll()
    {
        foreach (var window in OpenWindows.Values.ToList()) window.Close();
    }

    // Where it was last time, while that's still on a screen. Otherwise on a screen other than the dashboard's, beside it,
    // as the console windows open; with one screen, on the dashboard's.
    private void PlaceFirst(string serial)
    {
        if (LastPlaces.TryGetValue(serial, out var last) && RunConsoleWindow.IsOnAScreen(last.Bounds))
        {
            Left = last.Bounds.Left;
            Top = last.Bounds.Top;
            Width = last.Bounds.Width;
            Height = last.Bounds.Height;
            _maximizeOnceMade = last.Maximized;
            return;
        }

        var dashboard = RunConsoleWindow.DashboardScreen();
        var screen = Screen.AllScreens.FirstOrDefault(s => s.DeviceName != dashboard.DeviceName) ?? dashboard;
        var area = RunConsoleWindow.WorkingArea(screen);
        Width = Math.Min(Width, area.Width * 0.9);
        Height = Math.Min(Height, area.Height * 0.9);
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
    }

    private void NextScreen_Click(object sender, RoutedEventArgs e) => RunConsoleWindow.MoveToNextScreen(this);

    // Ctrl+F searches the log wherever the focus is in the window; Esc in the filter empties it.
    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            LogOutput.FocusSearch();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && FilterBox.IsKeyboardFocusWithin && FilterBox.Text.Length > 0)
        {
            _viewModel.Filter = string.Empty;
            e.Handled = true;
        }
    }
}
