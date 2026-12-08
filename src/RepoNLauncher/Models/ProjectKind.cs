namespace RepoNLauncher.Models;

public enum ProjectKind
{
    Unknown,
    DotNet,
    Flutter,
    Node,
    // Saved to the config as a number, so new kinds go at the end.
    Python,
    // Named in capitals because the name is what the project list's tag and the Kind picker show.
    PHP
}
