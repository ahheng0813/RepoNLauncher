using System.Collections.ObjectModel;
using System.IO;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RepoNLauncher.Models;
using RepoNLauncher.Services;

namespace RepoNLauncher.ViewModels;

/// <summary>Who a new repo can belong to: the signed-in account, or one of its organizations.</summary>
public sealed class RepoOwnerOption(string login, bool isOrganization)
{
    public string Login { get; } = login;
    public bool IsOrganization { get; } = isOrganization;
    public string Note => IsOrganization ? "  organization" : "  your account";
    public override string ToString() => Login;
}

/// <summary>
/// The Create GitHub repo dialog, for a project that isn't on GitHub yet. Whatever the project lacks is done first:
/// a folder that isn't a git repo is made one, and one with nothing committed gets a first commit (with a .gitignore,
/// when it has none and that's ticked). Then the repo is made on GitHub, added as a remote, and the branch pushed to it.
/// </summary>
public partial class CreateGitHubRepoViewModel : ObservableObject
{
    private const string InitialCommitMessage = "Initial commit";
    private const string GitIgnoreFile = ".gitignore";
    private const int MaxNameLength = 100;

    // GitHub keeps letters, digits, - _ and . in a repo's name and makes any other run of characters a dash.
    private static readonly Regex NotAllowedInName = new(@"[^A-Za-z0-9._-]+", RegexOptions.Compiled);

    private readonly string _path;
    private readonly ProjectKind _kind;
    private readonly IGitService _git;
    private readonly IGitHubService _gitHub;

    private bool _hasGit;
    private bool _hasCommits;
    private string? _branch;
    private Dictionary<string, string> _remotes = [];

    public CreateGitHubRepoViewModel(string path, string projectName, ProjectKind kind, IGitService git, IGitHubService gitHub)
    {
        _path = path;
        _kind = kind;
        _git = git;
        _gitHub = gitHub;
        Name = projectName;
        GitIgnoreNote = $"The project has none. This one keeps {GitIgnoreTemplates.Summary(kind)} out of the commit.";
    }

    public string ProjectPath => _path;

    /// <summary>The account first, then its organizations.</summary>
    public ObservableCollection<RepoOwnerOption> Owners { get; } = new();

    [ObservableProperty] private RepoOwnerOption? _selectedOwner;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FinalName), nameof(NameNote))]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private string _name = string.Empty;

    /// <summary>The name as GitHub will make it.</summary>
    public string FinalName => NotAllowedInName.Replace(Name.Trim(), "-");

    public string NameNote => FinalName.Length > MaxNameLength
        ? $"GitHub allows up to {MaxNameLength} characters."
        : FinalName != Name.Trim() && FinalName.Length > 0
            ? $"Made as {FinalName}: GitHub allows only letters, digits, - _ and . in a name."
            : string.Empty;

    [ObservableProperty] private string _description = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPublic), nameof(VisibilityNote))]
    private bool _isPrivate = true;

    /// <summary>The Public choice, beside Private.</summary>
    public bool IsPublic
    {
        get => !IsPrivate;
        set => IsPrivate = !value;
    }

    public string VisibilityNote => IsPrivate
        ? "Only you, and people you invite, can see it."
        : "Anyone on the internet can see it and its code.";

    /// <summary>The first commit is made here, so a .gitignore can still keep things out of it.</summary>
    [ObservableProperty] private bool _showGitIgnoreOption;

    [ObservableProperty] private bool _addGitIgnore = true;

    public string GitIgnoreNote { get; }

    /// <summary>What Create will do, a step a line.</summary>
    [ObservableProperty] private string _planText = string.Empty;

    /// <summary>Something about the project worth knowing first, such as a remote it already has.</summary>
    [ObservableProperty] private string? _warning;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand))]
    private bool _isLoaded;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CreateCommand), nameof(StartSignInCommand))]
    private bool _isBusy;

    /// <summary>Create is part way through, which closing the dialog mustn't cut short.</summary>
    [ObservableProperty] private bool _isCreating;

    [ObservableProperty] private string? _busyText;
    [ObservableProperty] private string? _error;

    public bool IsSignedIn => _gitHub.Login != null;
    public bool IsSignedOut => !IsSignedIn;

    /// <summary>What happened, for the project's status line, once the repo is made.</summary>
    public string? Result { get; private set; }

    /// <summary>Asks the user to sign in to GitHub; true once signed in.</summary>
    public Func<bool>? SignIn { get; set; }

    /// <summary>Raised when the repo is made, even if pushing to it then failed: the dialog's work can't be redone.</summary>
    public event Action? Finished;

    public async Task LoadAsync()
    {
        IsBusy = true;
        BusyText = "Looking at the project…";
        try
        {
            _hasGit = HasOwnGit();
            if (_hasGit)
            {
                _hasCommits = await _git.HasCommitsAsync(_path);
                _branch = await _git.GetBranchNameAsync(_path);
                _remotes = await _git.GetRemotesAsync(_path);
            }

            ShowGitIgnoreOption = !_hasCommits && !File.Exists(System.IO.Path.Combine(_path, GitIgnoreFile));
            PlanText = Plan();
            Warning = await WarningAsync();
            if (_hasGit && _hasCommits && _branch == null)
                Error = "HEAD is detached, so there's no branch to push. Switch to a branch in the Overview first.";

            if (IsSignedIn) await LoadOwnersAsync();
            IsLoaded = true;
        }
        finally
        {
            IsBusy = false;
            BusyText = null;
        }
    }

    // A worktree or submodule has a .git file rather than a folder; either way the folder is a repo of its own.
    private bool HasOwnGit()
    {
        var dotGit = System.IO.Path.Combine(_path, ".git");
        return Directory.Exists(dotGit) || File.Exists(dotGit);
    }

    private string Plan()
    {
        var gitIgnore = ShowGitIgnoreOption ? " (with the .gitignore, when ticked)" : string.Empty;
        if (!_hasGit)
            return "1. Makes this folder a git repo.\n" +
                   $"2. Commits everything in it as \"{InitialCommitMessage}\"{gitIgnore}.\n" +
                   "3. Creates the repo on GitHub and pushes that commit to it.";
        if (!_hasCommits)
            return $"1. Nothing is committed yet, so commits everything in the folder as \"{InitialCommitMessage}\"{gitIgnore}.\n" +
                   $"2. Creates the repo on GitHub and pushes {_branch ?? "the branch"} to it.";
        return $"1. Creates the repo on GitHub and pushes {_branch ?? "the branch"} to it, which makes it the repo's default branch.\n" +
               "2. Uncommitted changes stay on this PC. Other branches can go up later with Publish branch.";
    }

    private async Task<string?> WarningAsync()
    {
        if (!_hasGit)
        {
            // git would otherwise treat the folder as part of the repo around it.
            var root = await _git.GetRepoRootAsync(_path);
            return root == null ? null
                : $"This folder is part of the git repo at {root}. Creating a repo here makes it a separate repo, nested inside that one.";
        }
        if (_remotes.TryGetValue("origin", out var originUrl))
        {
            var remote = RemoteNameFor(_remotes);
            return $"origin already points at {originUrl}, so GitHub is added as a second remote, {remote}, " +
                   $"and {_branch ?? "the branch"} pulls from and pushes to GitHub from then on.";
        }
        return null;
    }

    // origin when it's free; when it's taken by a remote elsewhere, github (or github2, ...).
    private static string RemoteNameFor(Dictionary<string, string> remotes)
    {
        if (!remotes.ContainsKey("origin")) return "origin";
        var name = "github";
        for (var n = 2; remotes.ContainsKey(name); n++) name = $"github{n}";
        return name;
    }

    private async Task LoadOwnersAsync()
    {
        if (_gitHub.Login is not { } login) return;

        Owners.Clear();
        Owners.Add(new RepoOwnerOption(login, isOrganization: false));
        SelectedOwner = Owners[0];
        try
        {
            foreach (var organization in await _gitHub.GetMyOrganizationsAsync(CancellationToken.None))
                Owners.Add(new RepoOwnerOption(organization, isOrganization: true));
        }
        catch (GitHubException ex)
        {
            // GitHub no longer accepts the sign-in, and it was signed out.
            Owners.Clear();
            SelectedOwner = null;
            Error = ex.Message;
        }
        NotifySignInChanged();
    }

    private void NotifySignInChanged()
    {
        OnPropertyChanged(nameof(IsSignedIn));
        OnPropertyChanged(nameof(IsSignedOut));
    }

    [RelayCommand(CanExecute = nameof(CanStartSignIn))]
    private async Task StartSignInAsync()
    {
        if (SignIn?.Invoke() != true) return;
        Error = null;
        await LoadOwnersAsync();
    }

    private bool CanStartSignIn() => !IsBusy;

    private bool CanCreate() =>
        IsLoaded && !IsBusy && FinalName.Length is > 0 and <= MaxNameLength && FinalName is not ("." or "..") &&
        !(_hasGit && _hasCommits && _branch == null);

    [RelayCommand(CanExecute = nameof(CanCreate))]
    private async Task CreateAsync()
    {
        Error = null;
        if (!IsSignedIn)
        {
            if (SignIn?.Invoke() != true) return;
            await LoadOwnersAsync();
        }
        if (SelectedOwner is not { } owner) return;

        var name = FinalName;
        IsBusy = IsCreating = true;
        try
        {
            // What's done on this PC comes first, so a project that can't be committed leaves no empty repo on GitHub.
            // Each step checks again rather than trusting what was found on opening: a try that failed part way
            // through may have done some of them already.
            if (!HasOwnGit())
            {
                BusyText = "Making the folder a git repo…";
                var init = await _git.InitAsync(_path);
                if (!init.Success)
                {
                    Error = $"Couldn't make the folder a git repo: {init.Output}";
                    return;
                }
            }

            if (!await _git.HasCommitsAsync(_path) && !await CommitEverythingAsync()) return;

            var branch = await _git.GetBranchNameAsync(_path);
            if (branch == null)
            {
                Error = "HEAD is detached, so there's no branch to push. Switch to a branch in the Overview first.";
                return;
            }

            BusyText = $"Creating {owner.Login}/{name} on GitHub…";
            var repo = await _gitHub.CreateRepoAsync(
                owner.IsOrganization ? owner.Login : null, name, Description.Trim(), IsPrivate, CancellationToken.None);

            // The repo is on GitHub now, so from here the dialog closes whatever happens, saying where things stand.
            var remote = RemoteNameFor(await _git.GetRemotesAsync(_path));
            var add = await _git.AddRemoteAsync(_path, remote, repo.CloneUrl);
            if (!add.Success)
            {
                Result = $"Created {repo.FullName} on GitHub, but couldn't add it as a remote: {add.Output}";
                Finished?.Invoke();
                return;
            }

            BusyText = $"Pushing {branch} to GitHub…";
            var push = await _git.PushAsync(_path, remote, branch);
            var visibility = repo.IsPrivate ? "private" : "public";
            Result = push.Success
                ? $"Created {repo.FullName} on GitHub ({visibility}) and pushed {branch} to it."
                : $"Created {repo.FullName} on GitHub ({visibility}), but couldn't push {branch}: {push.Output} " +
                  (remote == "origin" ? "Press Publish branch to try again." : $"Try again with git push -u {remote} {branch}.");
            Finished?.Invoke();
        }
        catch (GitHubException ex)
        {
            Error = ex.Message;
            NotifySignInChanged();
        }
        finally
        {
            IsBusy = IsCreating = false;
            BusyText = null;
        }
    }

    // The first commit: everything in the folder, after the .gitignore when it's wanted.
    private async Task<bool> CommitEverythingAsync()
    {
        var gitIgnorePath = System.IO.Path.Combine(_path, GitIgnoreFile);
        if (ShowGitIgnoreOption && AddGitIgnore && !File.Exists(gitIgnorePath))
        {
            BusyText = "Adding the .gitignore…";
            try
            {
                await File.WriteAllTextAsync(gitIgnorePath, GitIgnoreTemplates.For(_kind).ReplaceLineEndings());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Error = $"Couldn't write the .gitignore: {ex.Message}";
                return false;
            }
        }

        BusyText = $"Committing the project as \"{InitialCommitMessage}\"…";
        var commit = await _git.CommitAllAsync(_path, InitialCommitMessage);
        if (commit.Success) return true;

        Error = commit.Output.Contains("tell me who you are", StringComparison.OrdinalIgnoreCase)
            ? "Git doesn't know your name and email yet, which every commit records. Set them with " +
              "git config --global user.name \"Your Name\" and git config --global user.email you@example.com, then try again."
            : commit.Output.Contains("nothing to commit", StringComparison.OrdinalIgnoreCase)
                ? "The folder has nothing to commit, so there's nothing to put on GitHub yet."
                : $"Couldn't commit the project: {commit.Output}";
        return false;
    }
}
