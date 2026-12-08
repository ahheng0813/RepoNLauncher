using System.Windows;
using System.Windows.Interop;
using RepoNLauncher.Services;
using RepoNLauncher.ViewModels;

namespace RepoNLauncher;

/// <summary>Puts a project on GitHub in a new repo. DialogResult is true once the repo is made.</summary>
public partial class CreateGitHubRepoWindow : Window
{
    public CreateGitHubRepoWindow(CreateGitHubRepoViewModel viewModel, IGitHubService gitHub)
    {
        InitializeComponent();
        ViewModel = viewModel;
        DataContext = viewModel;

        viewModel.SignIn = () => new GitHubSignInWindow(gitHub) { Owner = this }.ShowDialog() == true;
        viewModel.Finished += () => DialogResult = true;

        SourceInitialized += (_, _) => NativeMethods.UseThemedTitleBar(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) => _ = viewModel.LoadAsync();
        // Closing part way through would leave the repo half made with nobody told: it stays open until the step ends.
        Closing += (_, e) => e.Cancel = viewModel.IsCreating && DialogResult != true;
    }

    public CreateGitHubRepoViewModel ViewModel { get; }
}
