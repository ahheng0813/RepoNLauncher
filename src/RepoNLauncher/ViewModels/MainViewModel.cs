using System.Collections.ObjectModel;
using System.Windows.Forms;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RepoNLauncher.Models;
using RepoNLauncher.Services;

namespace RepoNLauncher.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly IDashboardConfigService _configService;
    private readonly IProjectScanner _scanner;
    private readonly IGitService _git;
    private readonly IFlutterService _flutter;
    private readonly IDotNetService _dotNet;
    private readonly IEnvironmentParser _envParser;
    private readonly IProcessRunner _processRunner;
    private readonly IPortService _ports;
    private readonly IIdeService _ides;
    private readonly IEmulatorService _emulators;

    private DashboardConfig _config;

    public ObservableCollection<ProjectViewModel> Projects { get; } = new();

    /// <summary>What the project list shows: <see cref="Projects"/> arranged into folder sections by <see cref="ProjectTreeBuilder"/>.</summary>
    public ObservableCollection<object> ProjectTree { get; } = new();

    /// <summary>User-added programs for the OPEN IN row, shared by every project.</summary>
    public ObservableCollection<OpenWithApp> OpenWithApps { get; } = new();

    public PhoneScreenViewModel PhoneScreen { get; }

    public GitHubAccountViewModel GitHub { get; }

    public PcReposViewModel PcRepos { get; }

    public CloneReposViewModel CloneRepos { get; }

    public AiUsageViewModel AiUsage { get; }

    public AgentChatViewModel AgentChat { get; }

    public UpdateViewModel Updates { get; }

    public EmulatorsViewModel Emulators { get; }

    /// <summary>Where the Run tab opens the site a project serves, for every project.</summary>
    public SiteBrowserViewModel SiteBrowser { get; }

    /// <summary>The Settings window: the date and time format, the app's other settings, its version and where it's from.</summary>
    public SettingsViewModel Settings { get; }

    [ObservableProperty] private ProjectViewModel? _selectedProject;
    [ObservableProperty] private bool _isFetchingAll;
    [ObservableProperty] private string _globalStatus = string.Empty;

    /// <summary>What's typed in the project list's search box; see <see cref="ProjectListView"/> for what it finds.</summary>
    [ObservableProperty] private string _projectSearch = string.Empty;

    /// <summary>The project list's order, picked above it and kept in the config.</summary>
    [ObservableProperty] private ProjectSort _projectSort;

    public IReadOnlyList<ProjectSortOption> ProjectSortOptions => ProjectSortOption.All;

    /// <summary>Under the search box: how many projects there are, or how many of them the search found.</summary>
    [ObservableProperty] private string _projectCountText = string.Empty;

    [ObservableProperty] private bool _hasNoSearchMatches;

    // Coalesces the commit dates coming in (all of them when Last commit is picked, one after a commit) into one re-sort.
    private readonly System.Windows.Threading.DispatcherTimer _resortTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };

    partial void OnProjectSearchChanged(string value) => RebuildProjectTree();

    partial void OnProjectSortChanged(ProjectSort value)
    {
        if (_config.ProjectSort != value)
        {
            _config.ProjectSort = value;
            PersistConfig();
        }
        RebuildProjectTree();
    }

    [RelayCommand]
    private void ClearProjectSearch() => ProjectSearch = string.Empty;

    /// <summary>Enter in the search box: shows the first project the list shows.</summary>
    [RelayCommand]
    private void OpenFirstSearchMatch()
    {
        if (FirstProject(ProjectTree) is { } project) SelectedProject = project;
    }

    private static ProjectViewModel? FirstProject(IEnumerable<object> items)
    {
        foreach (var item in items)
        {
            if (item is ProjectViewModel project) return project;
            if (item is ProjectGroupViewModel group && FirstProject(group.Children) is { } inGroup) return inGroup;
        }
        return null;
    }

    partial void OnSelectedProjectChanged(ProjectViewModel? oldValue, ProjectViewModel? newValue)
    {
        if (oldValue != null) oldValue.IsSelected = false;
        if (newValue == null) return;

        newValue.IsSelected = true;
        _ = newValue.RefreshStatusAsync();
        _ = newValue.LoadCommitsAsync();
        _ = newValue.LoadChangesAsync();
        _ = newValue.LoadEnvironmentAsync();
        if (newValue.Kind == ProjectKind.Flutter) _ = newValue.LoadDevicesAsync();
    }

    public MainViewModel(
        IDashboardConfigService configService,
        IProjectScanner scanner,
        IGitService git,
        IFlutterService flutter,
        IDotNetService dotNet,
        IEnvironmentParser envParser,
        IProcessRunner processRunner,
        IPortService ports,
        IIdeService ides,
        IScrcpyService scrcpy,
        IGitHubService gitHub,
        AiUsageViewModel aiUsage,
        UpdateViewModel updates,
        IEmulatorService emulators)
    {
        _configService = configService;
        _scanner = scanner;
        _git = git;
        _flutter = flutter;
        _dotNet = dotNet;
        _envParser = envParser;
        _processRunner = processRunner;
        _ports = ports;
        _ides = ides;
        _emulators = emulators;
        Emulators = new EmulatorsViewModel(emulators);
        Emulators.Changed += OnEmulatorsChanged;
        PhoneScreen = new PhoneScreenViewModel(scrcpy, new DeviceToolsService(scrcpy), emulators, Emulators)
        {
            FindRunOn = device => FindProjectRunningOn(device.Serial),
        };
        GitHub = new GitHubAccountViewModel(gitHub);
        PcRepos = new PcReposViewModel(GitHub, IsOnDashboard, paths => AddProjectsFrom("Repos on this PC", paths));
        AiUsage = aiUsage;
        Updates = updates;
        AgentChat = new AgentChatViewModel(() => Projects.Select(p => new ProjectOption(p.Name, p.Path)), () => SelectedProject?.Path);

        _config = _configService.Load();
        // Before any window opens, so none starts in the other palette
        ThemeService.Apply(_config.Theme);
        _config.DateTimeFormat ??= new DateTimeFormatSettings();
        DateTimeDisplay.Apply(_config.DateTimeFormat);
        _config.SavedSites ??= new List<SavedSite>();
        SiteBrowser = new SiteBrowserViewModel(_config.SiteScreen, _config.OpenSitesInDefaultBrowser, _config.SavedSites,
            SaveSiteTarget, SaveSavedSites, _config.BrowserIncognito, incognito =>
            {
                _config.BrowserIncognito = incognito;
                PersistConfig();
            })
        {
            SearchEngine = Enum.IsDefined(_config.BrowserSearchEngine) ? _config.BrowserSearchEngine : SearchEngine.Google,
            SaveSearchEngine = engine =>
            {
                _config.BrowserSearchEngine = engine;
                PersistConfig();
            },
            AdBlocker = new AdBlockerViewModel(_config.AdBlockEnabled, _config.AdBlockLevel, (enabled, level) =>
            {
                _config.AdBlockEnabled = enabled;
                _config.AdBlockLevel = level;
                PersistConfig();
            }),
        };
        Settings = new SettingsViewModel(_config.DateTimeFormat, SaveDateTimeFormat, Updates, GitHub, OpenWithApps, Emulators, SiteBrowser,
            ThemeService.Choice, SaveTheme);
        CloneRepos = new CloneReposViewModel(GitHub, git, IsOnDashboard, paths => AddProjectsFrom("Clone from GitHub", paths),
            () => _config.Projects.Select(p => p.Path), DefaultCloneFolder(), SaveCloneFolder);
        _resortTimer.Tick += (_, _) =>
        {
            _resortTimer.Stop();
            RebuildProjectTree();
        };
        LoadProjectsFromConfig();
        // After the projects are in, so picking Last commit reads their dates; Name, the default, changes nothing.
        ProjectSort = Enum.IsDefined(_config.ProjectSort) ? _config.ProjectSort : ProjectSort.Name;
        foreach (var app in _config.OpenWithApps) OpenWithApps.Add(app);

        _ = gitHub.VerifySavedSignInAsync();
    }

    /// <summary>
    /// The project whose app runs on the device (Flutter's id for an Android device is its adb serial), with that run's
    /// tab picked: one still running there first, then the selected project's, then the latest. Null when none has run there.
    /// </summary>
    private ProjectViewModel? FindProjectRunningOn(string deviceId)
    {
        var found = Projects
            .SelectMany(project => project.Runs.Where(run => run.Device?.Id == deviceId).Select(run => (Project: project, Run: run)))
            .OrderByDescending(x => x.Run.IsRunning)
            .ThenByDescending(x => x.Project == SelectedProject)
            .ThenByDescending(x => x.Run.StartedAt)
            .FirstOrDefault();
        if (found.Project == null) return null;
        found.Project.SelectedRun = found.Run;
        return found.Project;
    }

    // A started emulator is a new device: the phone screen can mirror it, and a Flutter project can run on it. One shut
    // down, made, renamed or deleted changes the lists too: the phone screen's has the emulators that aren't running.
    private void OnEmulatorsChanged()
    {
        _ = PhoneScreen.RefreshDevicesAsync();
        if (SelectedProject?.Kind == ProjectKind.Flutter) _ = SelectedProject.LoadDevicesAsync();
    }

    /// <summary>
    /// The first start of an installed copy, for this Windows user: the installers only add a Start menu icon, so the
    /// dashboard asks once whether to add a desktop one. A copy that has one already, from an earlier version that
    /// added it, isn't asked, now or after the icon is deleted.
    /// </summary>
    public bool ShouldAskAboutDesktopIcon()
    {
        if (!Updates.IsInstalledBySetup || _config.DesktopIconAsked) return false;
        if (!DesktopIcon.Exists) return true;
        DesktopIconAsked();
        return false;
    }

    public void DesktopIconAsked()
    {
        _config.DesktopIconAsked = true;
        PersistConfig();
    }

    public void SaveOpenWithApps(IReadOnlyList<OpenWithApp> apps)
    {
        _config.OpenWithApps = apps.ToList();
        OpenWithApps.Clear();
        foreach (var app in apps) OpenWithApps.Add(app);
        PersistConfig();
    }

    private void LoadProjectsFromConfig()
    {
        RedetectUnknownKinds();

        Projects.Clear();
        foreach (var info in _config.Projects.OrderBy(p => p.Name))
        {
            Projects.Add(CreateProjectViewModel(info));
        }

        RebuildProjectTree();
    }

    // Called after any change to the project or scan-folder lists, the search or the order. Project view models are
    // reused, so a project's state (selection, running app, status) carries over; sections keep their collapsed state
    // via the config.
    private void RebuildProjectTree()
    {
        _resortTimer.Stop();
        var addedIndex = _config.Projects.Select((info, i) => (info, i)).ToDictionary(x => x.info, x => x.i);
        var view = new ProjectListView(ProjectSort, ProjectSearch, p => addedIndex.GetValueOrDefault(p.Info, -1));
        var collapsed = new HashSet<string>(_config.CollapsedGroups, StringComparer.OrdinalIgnoreCase);
        // A search opens every section, so nothing it finds is hidden in a closed one; opening or closing them then
        // isn't saved, and they're back as they were once the search is cleared.
        Func<string, bool> isExpanded = view.IsSearching ? _ => true : path => !collapsed.Contains(path);
        Action<ProjectGroupViewModel> expandedChanged = view.IsSearching ? _ => { } : OnGroupExpandedChanged;

        ProjectTree.Clear();
        foreach (var item in ProjectTreeBuilder.Build(Projects, _config.ScanFolders, isExpanded, expandedChanged, view))
            ProjectTree.Add(item);

        var shown = ProjectTree.Sum(item => item is ProjectGroupViewModel group ? group.RepoCount : 1);
        ProjectCountText = view.IsSearching
            ? $"{shown} of {Projects.Count}"
            : Projects.Count == 1 ? "1 project" : $"{Projects.Count} projects";
        HasNoSearchMatches = view.IsSearching && shown == 0;

        if (ProjectSort != ProjectSort.LastCommit) return;
        foreach (var project in Projects)
        {
            _ = project.EnsureLastCommitDateAsync();
            project.RefreshLastCommitAge();
        }
    }

    private void OnGroupExpandedChanged(ProjectGroupViewModel group)
    {
        _config.CollapsedGroups.RemoveAll(p => string.Equals(p, group.Path, StringComparison.OrdinalIgnoreCase));
        if (!group.IsExpanded) _config.CollapsedGroups.Add(group.Path);
        PersistConfig();
    }

    // Projects saved before a DetectKind improvement (e.g. recognizing .slnx solutions) are stuck
    // with a stale ProjectKind.Unknown forever unless re-checked, since Kind is only set once on add.
    // Node ones too: a Laravel project was Node (it has a package.json) until PHP came before it.
    // A kind the user picked is kept apart in KindOverride, so this only moves what detection found.
    private void RedetectUnknownKinds()
    {
        var changed = false;
        foreach (var info in _config.Projects.Where(p => p.Kind is ProjectKind.Unknown or ProjectKind.Node))
        {
            var kind = _scanner.DetectKind(info.Path);
            if (kind != ProjectKind.Unknown && kind != info.Kind)
            {
                info.Kind = kind;
                changed = true;
            }
        }

        if (changed) PersistConfig();
    }

    private ProjectViewModel CreateProjectViewModel(ProjectInfo info)
    {
        var project = new ProjectViewModel(info, _git, _flutter, _dotNet, _envParser, _processRunner, _ports, _ides, _emulators);
        project.RunStartedOnDevice += device => _ = PhoneScreen.ShowRunDeviceAsync(device);
        project.AllProjects = () => Projects;
        project.SiteOpenRequested += (run, url, activate, inDefaultBrowser) =>
            SiteBrowser.Open(project.Path, project.Name, run?.SiteTab, url, activate, inDefaultBrowser);
        project.DebuggerRequested += (run, url) =>
            SiteBrowser.OpenDebugger(project.Path, project.Name, run.Device?.Id ?? run.Title, run.Title, url);
        project.BrowserRequested += () => SiteBrowser.OpenWindow(project.Path, project.Name);
        project.SettingsChanged += PersistConfig; // the project edits its ProjectInfo, which is part of _config
        project.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ProjectViewModel.IsChecked)) RefreshSectionCheckboxes(ProjectTree);
            else if (e.PropertyName == nameof(ProjectViewModel.LastCommitDate) && ProjectSort == ProjectSort.LastCommit)
            {
                _resortTimer.Stop();
                _resortTimer.Start();
            }
        };
        return project;
    }

    // A section's checkbox reflects its repos' ticks, so any tick change can flip the sections above it.
    private static void RefreshSectionCheckboxes(IEnumerable<object> items)
    {
        foreach (var group in items.OfType<ProjectGroupViewModel>())
        {
            group.RefreshIsChecked();
            RefreshSectionCheckboxes(group.Children);
        }
    }

    private void PersistConfig() => _configService.Save(_config);

    private void SaveDateTimeFormat(DateTimeFormatSettings format)
    {
        _config.DateTimeFormat = format;
        PersistConfig();
    }

    /// <summary>For a new Virtual Bluetooth devices window, with the devices that are saved.</summary>
    public VirtualBleViewModel CreateVirtualBle() => new(_emulators, _config.VirtualBleDevices, profiles =>
    {
        _config.VirtualBleDevices = profiles;
        PersistConfig();
    });

    private void SaveTheme(AppTheme theme)
    {
        _config.Theme = theme;
        PersistConfig();
    }

    private void SaveSiteTarget(string? screen, bool inDefaultBrowser)
    {
        _config.SiteScreen = screen;
        _config.OpenSitesInDefaultBrowser = inDefaultBrowser;
        PersistConfig();
    }

    private void SaveSavedSites(IReadOnlyList<SavedSite> sites)
    {
        _config.SavedSites = sites.ToList();
        PersistConfig();
    }

    [RelayCommand]
    public async Task FetchAllAsync()
    {
        if (IsFetchingAll) return;

        IsFetchingAll = true;
        GlobalStatus = "Fetching all repositories...";
        try
        {
            var tasks = Projects
                .Where(p => _git.IsGitRepo(p.Path))
                .Select(p => p.FetchLatestAndRefreshCommitsAsync());

            await Task.WhenAll(tasks);
            GlobalStatus = $"Done. {Projects.Count} project(s) checked.";
        }
        finally
        {
            IsFetchingAll = false;
        }
    }

    [RelayCommand]
    public async Task FetchSelectedAsync()
    {
        if (IsFetchingAll) return;

        var selected = Projects.Where(p => p.IsChecked && _git.IsGitRepo(p.Path)).ToList();
        if (selected.Count == 0)
        {
            GlobalStatus = "No projects checked.";
            return;
        }

        IsFetchingAll = true;
        GlobalStatus = $"Fetching {selected.Count} selected repo(s)...";
        try
        {
            await Task.WhenAll(selected.Select(p => p.FetchLatestAndRefreshCommitsAsync()));
            GlobalStatus = $"Done. {selected.Count} selected repo(s) checked.";
        }
        finally
        {
            IsFetchingAll = false;
        }
    }

    [RelayCommand]
    public void AddProjectFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Select a project folder" };
        if (dialog.ShowDialog() != DialogResult.OK) return;

        if (AddProjectIfNew(dialog.SelectedPath, isAutoDiscovered: false))
            RebuildProjectTree();
    }

    [RelayCommand]
    public void ScanFolder()
    {
        using var dialog = new FolderBrowserDialog { Description = "Select a root folder to scan for git repos" };
        if (dialog.ShowDialog() != DialogResult.OK) return;

        if (!_config.ScanFolders.Contains(dialog.SelectedPath, StringComparer.OrdinalIgnoreCase))
            _config.ScanFolders.Add(dialog.SelectedPath);

        var discovered = _scanner.Scan(dialog.SelectedPath);
        var addedCount = 0;
        foreach (var info in discovered)
        {
            if (AddProjectIfNew(info.Path, isAutoDiscovered: true)) addedCount++;
        }

        // Saved even when nothing new was added: a new scan folder alone can regroup projects already in the list.
        PersistConfig();
        RebuildProjectTree();
        GlobalStatus = $"Scan found {discovered.Count} repo(s), added {addedCount} new project(s).";
    }

    private int AddProjectsFrom(string source, IReadOnlyList<string> paths)
    {
        var added = paths.Count(path => AddProjectIfNew(path, isAutoDiscovered: false));
        if (added > 0) RebuildProjectTree();
        GlobalStatus = $"Added {added} repo(s) from {source}.";
        return added;
    }

    // The folder used last time; at first the first scanned folder, so clones land in a section of the project list.
    private string DefaultCloneFolder() =>
        _config.CloneFolder ?? _config.ScanFolders.FirstOrDefault() ??
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "source", "repos");

    private void SaveCloneFolder(string folder)
    {
        if (string.Equals(_config.CloneFolder, folder, StringComparison.OrdinalIgnoreCase)) return;
        _config.CloneFolder = folder;
        PersistConfig();
    }

    private bool IsOnDashboard(string path) =>
        _config.Projects.Any(p => string.Equals(p.Path, path, StringComparison.OrdinalIgnoreCase));

    private bool AddProjectIfNew(string path, bool isAutoDiscovered)
    {
        if (IsOnDashboard(path))
            return false;

        var info = new ProjectInfo
        {
            Path = path,
            Name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/')),
            Kind = _scanner.DetectKind(path),
            IsAutoDiscovered = isAutoDiscovered,
        };

        _config.Projects.Add(info);
        PersistConfig();

        var vm = CreateProjectViewModel(info);
        Projects.Add(vm);
        _ = vm.RefreshStatusAsync();
        return true;
    }

    [RelayCommand]
    public void RemoveProject(ProjectViewModel? project)
    {
        project ??= SelectedProject;
        if (project == null) return;

        project.StopAll();
        _config.Projects.RemoveAll(p => string.Equals(p.Path, project.Path, StringComparison.OrdinalIgnoreCase));
        PersistConfig();
        Projects.Remove(project);
        RebuildProjectTree();

        if (SelectedProject == project) SelectedProject = Projects.FirstOrDefault();
    }

    [RelayCommand]
    public async Task RescanAllFoldersAsync()
    {
        var addedCount = 0;
        foreach (var folder in _config.ScanFolders.ToList())
        {
            var discovered = _scanner.Scan(folder);
            foreach (var info in discovered)
            {
                if (AddProjectIfNew(info.Path, isAutoDiscovered: true)) addedCount++;
            }
        }

        RebuildProjectTree();
        GlobalStatus = $"Rescan added {addedCount} new project(s).";
        await Task.CompletedTask;
    }
}
