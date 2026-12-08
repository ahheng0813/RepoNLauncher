using RepoNLauncher.Models;

namespace RepoNLauncher.Services;

/// <summary>
/// A starting .gitignore for a project put on GitHub for the first time, so its first commit leaves out what's built,
/// downloaded or secret: build output, dependency folders, and .env files with their passwords and keys.
/// </summary>
public static class GitIgnoreTemplates
{
    private const string Common = """
        # Secrets: keep .env files on this PC. An example file without real values can still be committed.
        .env
        .env.*
        !.env.example

        # Editors and the OS
        .vs/
        .idea/
        *.swp
        .DS_Store
        Thumbs.db
        """;

    public static string For(ProjectKind kind) => (kind switch
    {
        ProjectKind.DotNet => """
            # .NET build output
            bin/
            obj/
            publish/
            TestResults/
            *.user
            *.suo
            """,
        ProjectKind.Flutter => """
            # Flutter and Dart
            .dart_tool/
            .flutter-plugins
            .flutter-plugins-dependencies
            .pub-cache/
            .pub/
            build/

            # Android and iOS
            .gradle/
            local.properties
            *.iml
            Pods/
            """,
        ProjectKind.Node => """
            # Node
            node_modules/
            dist/
            build/
            .next/
            .nuxt/
            coverage/
            npm-debug.log*
            yarn-debug.log*
            yarn-error.log*
            """,
        ProjectKind.Python => """
            # Python
            __pycache__/
            *.py[cod]
            .venv/
            venv/
            *.egg-info/
            dist/
            build/
            .pytest_cache/
            .mypy_cache/
            """,
        ProjectKind.PHP => """
            # PHP and Laravel
            vendor/
            node_modules/
            public/hot
            public/storage
            storage/*.key
            .phpunit.result.cache
            """,
        _ => string.Empty,
    } + "\n\n" + Common).TrimStart() + "\n";

    /// <summary>What the .gitignore leaves out, in a few words, for the checkbox that adds it.</summary>
    public static string Summary(ProjectKind kind) => kind switch
    {
        ProjectKind.DotNet => "bin/, obj/ and .env files",
        ProjectKind.Flutter => "build/, .dart_tool/ and .env files",
        ProjectKind.Node => "node_modules/, build output and .env files",
        ProjectKind.Python => "virtual environments, __pycache__/ and .env files",
        ProjectKind.PHP => "vendor/, node_modules/ and .env files",
        _ => ".env files and editor folders",
    };
}
