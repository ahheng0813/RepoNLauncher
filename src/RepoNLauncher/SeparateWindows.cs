using System.Windows;
using System.Windows.Interop;

namespace RepoNLauncher;

/// <summary>
/// Opens windows centred on the dashboard but not owned by it. Windows keeps an owned window over its owner, brings the
/// owner up with it and minimizes the two together; these come to the front and minimize by themselves.
/// </summary>
public static class SeparateWindows
{
    private static readonly List<Window> OpenWindows = [];

    /// <summary>Shows a new window whose WindowStartupLocation is CenterOwner.</summary>
    public static void Show(Window window, Window dashboard)
    {
        // The dashboard owns it only while it's made, which is when it's placed; it's let go before it shows.
        window.Owner = dashboard;
        new WindowInteropHelper(window).EnsureHandle();
        window.Owner = null;

        OpenWindows.Add(window);
        window.Closed += (_, _) => OpenWindows.Remove(window);
        window.Show();
    }

    /// <summary>Closes every one of them; they aren't the dashboard's own, so they'd keep the app open.</summary>
    public static void CloseAll()
    {
        foreach (var window in OpenWindows.ToList()) window.Close();
    }
}
