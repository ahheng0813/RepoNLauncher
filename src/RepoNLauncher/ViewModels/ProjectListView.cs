using RepoNLauncher.Models;

namespace RepoNLauncher.ViewModels;

/// <summary>A choice in the project list's Sort picker.</summary>
public sealed record ProjectSortOption(ProjectSort Value, string Label)
{
    public static IReadOnlyList<ProjectSortOption> All { get; } =
    [
        new(ProjectSort.Name, "Name A–Z"),
        new(ProjectSort.NameDescending, "Name Z–A"),
        new(ProjectSort.LastCommit, "Last commit"),
        new(ProjectSort.RecentlyAdded, "Date added"),
        new(ProjectSort.Kind, "Kind"),
    ];

    // What the picker shows, closed and open.
    public override string ToString() => Label;
}

/// <summary>
/// Which projects the project list shows for its search, and in what order, for <see cref="ProjectTreeBuilder"/>.
/// A project shows when every word searched for is in its name, its kind, or the name of a section it's in, ignoring
/// case: "flutter" finds the Flutter projects, and "work api" the projects with api in their name in the work section.
/// Repos are ordered by <see cref="ProjectSort"/> at each level of the list. Sections are by name for the name and kind
/// orders, and by their best repo for the others, so the section with the newest commit comes first.
/// </summary>
public sealed class ProjectListView
{
    public static ProjectListView Default { get; } = new(ProjectSort.Name, string.Empty, _ => 0);

    private readonly ProjectSort _sort;
    private readonly string[] _words;
    private readonly Func<ProjectViewModel, int> _addedIndex;

    /// <param name="addedIndex">Where a project comes in the order they were added to the dashboard, for <see cref="ProjectSort.RecentlyAdded"/>.</param>
    public ProjectListView(ProjectSort sort, string search, Func<ProjectViewModel, int> addedIndex)
    {
        _sort = sort;
        _words = search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        _addedIndex = addedIndex;
    }

    public bool IsSearching => _words.Length > 0;

    /// <param name="sections">The names of the sections the project is in, outermost first.</param>
    public bool Shows(ProjectViewModel project, IReadOnlyList<string> sections) =>
        _words.All(word => Has(project.Name, word) || Has(project.Kind.ToString(), word) || sections.Any(s => Has(s, word)));

    public IEnumerable<ProjectViewModel> Order(IEnumerable<ProjectViewModel> projects) => _sort switch
    {
        ProjectSort.NameDescending => projects.OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase),
        ProjectSort.LastCommit => projects.OrderByDescending(p => p.LastCommitDate).ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
        ProjectSort.RecentlyAdded => projects.OrderByDescending(_addedIndex),
        ProjectSort.Kind => projects
            .OrderBy(p => p.Kind == ProjectKind.Unknown)
            .ThenBy(p => p.Kind.ToString(), StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
        _ => projects.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase),
    };

    public IEnumerable<ProjectGroupViewModel> Order(IEnumerable<ProjectGroupViewModel> sections) => _sort switch
    {
        ProjectSort.NameDescending => sections.OrderByDescending(s => s.Name, StringComparer.OrdinalIgnoreCase),
        // A null date (no commits, or not read yet) comes after every date, as it does for repos.
        ProjectSort.LastCommit => sections
            .OrderByDescending(s => s.Projects.Max(p => p.LastCommitDate))
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        ProjectSort.RecentlyAdded => sections
            .OrderByDescending(s => s.Projects.Count == 0 ? -1 : s.Projects.Max(_addedIndex))
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
        _ => sections.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase),
    };

    private static bool Has(string text, string word) => text.Contains(word, StringComparison.OrdinalIgnoreCase);
}
