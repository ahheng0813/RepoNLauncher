using System.Windows;
using System.Windows.Interop;
using RepoNLauncher.ViewModels;

namespace RepoNLauncher;

/// <summary>
/// Bluetooth Low Energy devices that aren't there, for apps on emulators and phones to connect to, with everything they
/// send them. Closing the window stops them.
/// </summary>
public partial class VirtualBleWindow : Window
{
    public VirtualBleWindow(VirtualBleViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        SourceInitialized += (_, _) => NativeMethods.UseThemedTitleBar(new WindowInteropHelper(this).Handle);
        // What was typed is kept even if the dashboard doesn't get to close by itself.
        Deactivated += (_, _) => viewModel.Save();
        Closed += (_, _) => viewModel.Close();
    }
}
