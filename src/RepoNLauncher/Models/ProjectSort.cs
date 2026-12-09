namespace RepoNLauncher.Models;

/// <summary>
/// The order of the project list, picked above it. Saved to the config as a number, so new orders go at the end.
/// Sections keep their place above or below repos; see <see cref="ViewModels.ProjectListView"/>.
/// </summary>
public enum ProjectSort
{
    /// <summary>By name, A to Z.</summary>
    Name,
    /// <summary>By name, Z to A.</summary>
    NameDescending,
    /// <summary>The checked-out branch's newest commit first; projects without commits last.</summary>
    LastCommit,
    /// <summary>The project added to the dashboard last first.</summary>
    RecentlyAdded,
    /// <summary>By kind ([DotNet], [Flutter]...), then name; projects of no known kind last.</summary>
    Kind,
}
