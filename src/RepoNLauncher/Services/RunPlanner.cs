using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RepoNLauncher.Services;

/// <summary>How a start command runs: what cmd.exe runs, in which folder, with which variables.</summary>
/// <param name="Command">The command cmd.exe runs.</param>
/// <param name="WorkingDirectory">The folder it runs in.</param>
/// <param name="Environment">Variables it gets on top of the app's own.</param>
/// <param name="Notes">What was changed and why, for the console. Empty when the command runs as typed.</param>
/// <param name="StandsAlone">Whether the command alone, typed in a terminal in the project folder, runs the same way.</param>
public sealed record RunPlan(
    string Command,
    string WorkingDirectory,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyList<string> Notes,
    bool StandsAlone);

/// <summary>
/// A file is often one part of something bigger: a module in a Python package, one file of a Go package, a script in a
/// Node app that has its own package.json in a subfolder. Run on its own from the project folder it fails ("attempted
/// relative import with no known parent package", "undefined: helper", a missing .env), so a command that runs such a
/// file runs it the way its language runs that bigger whole: as a module, as the whole package, or from the folder of
/// its own manifest. A command that needs none of this, or that isn't a plain "runner file args" (one with &amp;&amp;, a
/// pipe or %VARIABLES%), runs as typed.
/// </summary>
public static class RunPlanner
{
    private static readonly IReadOnlyDictionary<string, string> NoVariables = new Dictionary<string, string>();

    public static RunPlan Plan(string projectPath, string command)
    {
        var asTyped = new RunPlan(command, projectPath, NoVariables, [], StandsAlone: true);
        try
        {
            if (Tokenize(command) is not { Count: > 0 } tokens || Parse(tokens) is not { } call) return asTyped;
            var project = Normalize(projectPath);
            var file = Normalize(Path.Combine(project, tokens[call.Target].Text));
            if (!File.Exists(file)) return asTyped;

            var draft = new Draft(projectPath, project, command, tokens, call, file);
            var plan = call.Family switch
            {
                Family.Python => PlanPython(draft),
                Family.Go => PlanGo(draft),
                Family.Java => PlanJava(draft),
                Family.Php => PlanPhp(draft),
                Family.Node => PlanInManifestFolder(draft, "package.json"),
                Family.TypeScript => PlanInManifestFolder(draft, "package.json", "tsconfig.json"),
                Family.Dart => PlanInManifestFolder(draft, "pubspec.yaml"),
                Family.Ruby => PlanInManifestFolder(draft, "Gemfile"),
                _ => null,
            };
            return plan ?? asTyped;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                                      or NotSupportedException or System.Security.SecurityException)
        {
            // A path Windows won't take or a folder that can't be read: the command runs as typed.
            return asTyped;
        }
    }

    // ---------------------------------------------------------------------------------------------------- Python

    // What marks the folder a Python project runs from, as the project scan uses, plus setup.cfg.
    private static readonly string[] PythonManifests =
        { "pyproject.toml", "setup.py", "setup.cfg", "requirements.txt", "Pipfile", "manage.py" };

    private static readonly Regex FromImport = new(
        @"^[ \t]*from[ \t]+(?<dots>\.*)(?<name>[\w.]*)[ \t]+import\b", RegexOptions.Multiline);

    private static readonly Regex PlainImport = new(@"^[ \t]*import[ \t]+(?<names>[\w. \t,]+)", RegexOptions.Multiline);

    private static readonly Regex MainGuard = new(
        @"__name__\s*==\s*['""]__main__['""]|['""]__main__['""]\s*==\s*__name__");

    // A file in a package runs as a module (python -m pkg.mod) when it imports relatively (from .x import y), which
    // fails as a script, or imports its own package by name, which only finds it from the folder above the package.
    // Otherwise it stays a script, and its imports of the project's top-level packages get that folder on PYTHONPATH.
    private static RunPlan? PlanPython(Draft d)
    {
        var home = UnitRoot(d.Project, d.File, PythonManifests) ?? d.Project;
        var dir = Path.GetDirectoryName(d.File)!;
        var source = ReadSource(d.File);
        var (relativeLevel, imports) = PythonImports(source);

        if (PythonPackageRoot(d.File, home, relativeLevel, imports) is { } root && ModuleName(root, d.File) is { } module)
        {
            d.Replace[d.Call.Target] = "-m " + module;
            var package = Path.GetFileNameWithoutExtension(d.File) == "__main__" || !module.Contains('.')
                ? module
                : module[..module.LastIndexOf('.')];
            d.Notes.Add($"{d.Show(d.File)} is part of the {package} package, so it runs as the module {module}.");

            if (!SamePath(home, d.Project))
                d.MoveTo(home, $"It runs in {d.ShowFolder(home)}, the folder of its {ManifestIn(home, PythonManifests)}.");
            if (!SamePath(root, d.WorkingDirectory))
                d.AddToPythonPath(root, $"the {module.Split('.')[0]} package");

            if (!MainGuard.IsMatch(source) && Path.GetFileNameWithoutExtension(d.File) != "__main__")
            {
                var hint = $"{Path.GetFileName(d.File)} has no if __name__ == \"__main__\": block, so it may end as soon as it has loaded.";
                if (PackageWithMain(root, module) is { } starter) hint += $" The {starter} package starts with: {d.TextBefore(d.Call.Target)} -m {starter}";
                d.Notes.Add(hint);
            }
            return d.Finish();
        }

        // A script: from its own folder, Python doesn't see the project's top-level packages beside that folder.
        if (!SamePath(home, d.Project))
            d.MoveTo(home, $"It runs in {d.ShowFolder(home)}, the folder of its {ManifestIn(home, PythonManifests)}.");
        foreach (var (folder, names) in ProjectPackagesImported(dir, home, imports))
            d.AddToPythonPath(folder, string.Join(", ", names));
        return d.Finish();
    }

    // The folder python -m has to see for the file to import as it's written; null when it runs fine as a script.
    private static string? PythonPackageRoot(string file, string home, int relativeLevel, HashSet<string> imports)
    {
        var dir = Path.GetDirectoryName(file)!;

        // Regular packages: the folders with __init__.py, up from the file's own.
        string? packagesRoot = null;
        if (File.Exists(Path.Combine(dir, "__init__.py")))
        {
            var top = dir;
            while (Path.GetDirectoryName(top) is { } up && File.Exists(Path.Combine(up, "__init__.py"))) top = up;
            packagesRoot = Path.GetDirectoryName(top);
        }

        // A folder above the file that it imports by name, as its own package (from app.models import User in
        // app\api\users.py). It counts only when it really is that package, so a folder named like a library the file
        // imports (a flask folder, import flask) doesn't hide the library.
        string? namedRoot = null;
        for (var folder = dir; Path.GetDirectoryName(folder) is { } parent; folder = parent)
        {
            if (IsImportedPackage(folder, imports)) namedRoot = parent;
            if (SamePath(folder, home)) break;
        }

        if (relativeLevel == 0 && namedRoot == null) return null;

        var root = Outermost(packagesRoot, namedRoot) ?? Path.GetDirectoryName(dir);
        // from .. import x needs the file two packages deep: a folder without __init__.py can still be one.
        while (root != null && PackageDepth(root, dir) < relativeLevel) root = Path.GetDirectoryName(root);
        return root;
    }

    // Whether the folder is the package of that name that the file imports: a regular package, or one whose module the
    // import names (from app.models import X with app\models.py).
    private static bool IsImportedPackage(string folder, HashSet<string> imports)
    {
        var name = Path.GetFileName(folder);
        if (!imports.Any(i => i == name || i.StartsWith(name + ".", StringComparison.Ordinal))) return false;
        return File.Exists(Path.Combine(folder, "__init__.py")) || imports.Any(i => NamesModuleIn(folder, name, i));
    }

    // Whether import names a module that is in the folder, the package called name.
    private static bool NamesModuleIn(string folder, string name, string import)
    {
        if (!import.StartsWith(name + ".", StringComparison.Ordinal)) return false;
        var sub = import[(name.Length + 1)..].Split('.')[0];
        return File.Exists(Path.Combine(folder, sub + ".py")) || Directory.Exists(Path.Combine(folder, sub));
    }

    // The project's own top-level packages the file imports that Python won't find from the file's folder, by the folder
    // they're in: the project's, or its src folder.
    private static IEnumerable<(string Folder, List<string> Names)> ProjectPackagesImported(string dir, string home, HashSet<string> imports)
    {
        var found = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in imports.Select(i => i.Split('.')[0]).Distinct())
        {
            if (IsModuleIn(dir, name, imports)) continue;
            foreach (var folder in new[] { home, Path.Combine(home, "src") })
            {
                if (SamePath(folder, dir) || !IsModuleIn(folder, name, imports)) continue;
                if (!found.TryGetValue(folder, out var names)) found[folder] = names = new List<string>();
                names.Add(name);
                break;
            }
        }
        return found.Select(f => (f.Key, f.Value));
    }

    // Whether import name finds a module of the folder's: name.py, a regular package, or a folder with the imported module.
    private static bool IsModuleIn(string folder, string name, HashSet<string> imports)
    {
        if (File.Exists(Path.Combine(folder, name + ".py"))) return true;
        var package = Path.Combine(folder, name);
        return Directory.Exists(package)
               && (File.Exists(Path.Combine(package, "__init__.py")) || imports.Any(i => NamesModuleIn(package, name, i)));
    }

    private static (int RelativeLevel, HashSet<string> Imports) PythonImports(string source)
    {
        var level = 0;
        var imports = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in FromImport.Matches(source))
        {
            var dots = match.Groups["dots"].Length;
            if (dots > 0) level = Math.Max(level, dots);
            else if (match.Groups["name"].Value is { Length: > 0 } name) imports.Add(name);
        }
        foreach (Match match in PlainImport.Matches(source))
        {
            // import a.b as c, d
            foreach (var part in match.Groups["names"].Value.Split(','))
            {
                var name = part.Trim().Split(' ', '\t')[0];
                if (name.Length > 0 && !name.StartsWith('.')) imports.Add(name);
            }
        }
        return (level, imports);
    }

    // The module name python -m runs the file by, from the folder root; null when a folder isn't a name Python can import.
    private static string? ModuleName(string root, string file)
    {
        var relative = Path.GetRelativePath(root, file);
        if (IsOutside(relative)) return null;
        var parts = Path.ChangeExtension(relative, null).Split('\\', '/').ToList();
        // A package's __main__.py is what python -m package runs; its __init__.py runs when it's imported, not as a start.
        if (parts[^1] == "__init__") return null;
        if (parts[^1] == "__main__") parts.RemoveAt(parts.Count - 1);
        return parts.Count > 0 && parts.All(IsIdentifier) ? string.Join('.', parts) : null;
    }

    // The nearest package around the module that has a __main__.py, which python -m runs: the project's own start.
    private static string? PackageWithMain(string root, string module)
    {
        var parts = module.Split('.');
        for (var count = parts.Length - 1; count > 0; count--)
            if (File.Exists(Path.Combine(root, Path.Combine(parts[..count]), "__main__.py")))
                return string.Join('.', parts[..count]);
        return null;
    }

    private static int PackageDepth(string root, string dir)
    {
        var relative = Path.GetRelativePath(root, dir);
        return relative == "." ? 0 : relative.Split('\\', '/').Length;
    }

    private static bool IsIdentifier(string name) =>
        name.Length > 0 && (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c == '_');

    // ---------------------------------------------------------------------------------------------------- Go

    private static readonly Regex GoPackageClause = new(@"^package[ \t]+(\w+)", RegexOptions.Multiline);
    private static readonly Regex GoBuildConstraint = new(@"^//go:build\b|^// \+build\b", RegexOptions.Multiline);
    private static readonly Regex GoBuildIgnore = new(@"^//go:build[ \t]+ignore\b|^// \+build[ \t]+ignore\b", RegexOptions.Multiline);

    // go run main.go compiles only main.go, so the functions in the package's other files are "undefined": a file of a
    // package main with other files runs as the whole package (go run ./cmd/server), from the folder of its go.mod.
    // A file with a build constraint (//go:build ignore, as generators have) is meant to run on its own and stays so.
    private static RunPlan? PlanGo(Draft d)
    {
        var module = UnitRoot(d.Project, d.File, "go.mod");
        if (module != null && !SamePath(module, d.Project))
            d.MoveTo(module, $"It runs in {d.ShowFolder(module)}, the folder of its go.mod.");

        var dir = Path.GetDirectoryName(d.File)!;
        var source = ReadSource(d.File);
        if (GoPackageClause.Match(source) is { Success: true } clause && clause.Groups[1].Value == "main"
            && !GoBuildConstraint.IsMatch(source) && HasOtherGoFiles(dir, d.File) && !IsOutside(Path.GetRelativePath(d.WorkingDirectory, dir)))
        {
            var relative = Path.GetRelativePath(d.WorkingDirectory, dir).Replace('\\', '/');
            d.Replace[d.Call.Target] = relative == "." ? "." : StartCommandBuilder.Quote("./" + relative);
            d.Notes.Add($"{d.Show(d.File)} shares package main with other files in {d.ShowFolder(dir)}, so the whole package runs.");
        }
        return d.Finish();
    }

    // Other files of package main beside the file that go run of the folder builds with it.
    private static bool HasOtherGoFiles(string dir, string file) =>
        Directory.EnumerateFiles(dir, "*.go").Any(other =>
            !SamePath(other, file)
            && !other.EndsWith("_test.go", StringComparison.OrdinalIgnoreCase)
            && ReadSource(other) is var source
            && GoPackageClause.Match(source) is { Success: true } clause && clause.Groups[1].Value == "main"
            && !GoBuildIgnore.IsMatch(source));

    // ---------------------------------------------------------------------------------------------------- Java

    private static readonly string[] JavaBuilds = { "pom.xml", "build.gradle", "build.gradle.kts" };

    private static readonly Regex JavaCommentOrString = new(
        @"""(?:\\.|[^""\\\r\n])*""|/\*.*?\*/|//[^\r\n]*", RegexOptions.Singleline);

    private static readonly Regex JavaPackage = new(@"^\s*package\s+([\w.]+)\s*;", RegexOptions.Multiline);
    private static readonly Regex JavaType = new(@"\b(?:class|interface|enum|record)\s+([A-Za-z_$][\w$]*)");

    // java App.java compiles App.java alone (before Java 22), so the classes in the files beside it are missing, and a
    // file in a package (package com.example;) has to sit in its package's folders. Such a file is compiled with the
    // sources around it first, into the app's temp folder, and its class runs from there. A Maven or Gradle project is
    // left alone: it builds with its dependencies, which a plain javac doesn't have.
    private static RunPlan? PlanJava(Draft d)
    {
        if (UnitRoot(d.Project, d.File, JavaBuilds) != null) return null;

        var dir = Path.GetDirectoryName(d.File)!;
        var source = JavaCommentOrString.Replace(ReadSource(d.File), " ");
        var package = JavaPackage.Match(source) is { Success: true } match ? match.Groups[1].Value : null;
        var hasOthers = Directory.EnumerateFiles(dir, "*.java").Any(other => !SamePath(other, d.File));
        if (package == null && !hasOthers) return null;

        // The folder the package's folders start from: src for src\com\example\App.java in package com.example.
        var sourceRoot = dir;
        if (package != null)
        {
            foreach (var part in package.Split('.').Reverse())
            {
                if (!Path.GetFileName(sourceRoot).Equals(part, StringComparison.OrdinalIgnoreCase)) return null;
                sourceRoot = Path.GetDirectoryName(sourceRoot);
                if (sourceRoot == null) return null;
            }
        }

        var type = JavaType.Match(source) is { Success: true } declared ? declared.Groups[1].Value : Path.GetFileNameWithoutExtension(d.File);
        var mainClass = package == null ? type : $"{package}.{type}";
        var classes = Path.Combine(Path.GetTempPath(), "RepoNLauncher", "java", ShortHash(d.File));
        var java = d.TextOf(d.Call.Runner);
        var javac = JavacBeside(d.Tokens[d.Call.Runner].Text, d.Project);

        d.WholeCommand = $"{javac} -d {StartCommandBuilder.Quote(classes)} -sourcepath {d.QuoteFromProject(sourceRoot)} {d.QuoteFromProject(d.File)}"
                         + $" && {java} -cp {StartCommandBuilder.Quote(classes)} {mainClass}{d.TextAfter(d.Call.Target)}";
        d.StandsAlone = false;
        d.Notes.Add(package == null
            ? $"{d.Show(d.File)} has other classes beside it, so javac compiles them with it before {mainClass} runs."
            : $"{d.Show(d.File)} is in the package {package}, so javac compiles it with the sources it uses before {mainClass} runs.");
        return d.Finish();
    }

    // The javac of the JDK whose java the command names by path; else the one on the PATH.
    private static string JavacBeside(string java, string project)
    {
        if (java.IndexOfAny(['\\', '/']) < 0) return "javac";
        var javac = Path.Combine(Path.GetDirectoryName(Path.Combine(project, java)) ?? string.Empty, "javac.exe");
        return File.Exists(javac) ? StartCommandBuilder.Quote(javac) : "javac";
    }

    // ---------------------------------------------------------------------------------------------------- PHP

    // What a script for the command line uses, which a web page doesn't.
    private static readonly Regex PhpCommandLine = new(@"\$argv\b|\$argc\b|\bSTDIN\b|php_sapi_name\s*\(|\bPHP_SAPI\b");

    // php index.php prints the page once and ends: a site's index.php is served instead, by Laravel's artisan for a
    // Laravel app's public\index.php, else by PHP's own web server. Other files run from the folder of their composer.json.
    private static RunPlan? PlanPhp(Draft d)
    {
        var home = UnitRoot(d.Project, d.File, "composer.json", "artisan") ?? d.Project;
        var dir = Path.GetDirectoryName(d.File)!;
        var isWebPage = Path.GetFileName(d.File).Equals("index.php", StringComparison.OrdinalIgnoreCase)
                        && d.Call.Target == d.Call.Runner + 1 && d.Call.Target == d.Tokens.Count - 1
                        && !PhpCommandLine.IsMatch(ReadSource(d.File));
        if (!isWebPage)
        {
            if (!SamePath(home, d.Project))
                d.MoveTo(home, $"It runs in {d.ShowFolder(home)}, the folder of its {ManifestIn(home, "composer.json", "artisan")}.");
            return d.Finish();
        }

        d.RunIn(home);
        var php = d.TextOf(d.Call.Runner);
        if (File.Exists(Path.Combine(home, "artisan")) && SamePath(dir, Path.Combine(home, "public")))
        {
            d.WholeCommand = $"{php} artisan serve";
            d.Notes.Add($"{d.Show(d.File)} is a Laravel app's entry page, so the app runs with php artisan serve.");
        }
        else
        {
            d.WholeCommand = SamePath(dir, home)
                ? $"{php} -S localhost:8000"
                : $"{php} -S localhost:8000 -t {StartCommandBuilder.Quote(Path.GetRelativePath(home, dir))}";
            d.Notes.Add($"{d.Show(d.File)} is a web page, so PHP's own web server serves {d.ShowFolder(dir)}.");
        }
        return d.Finish();
    }

    // ---------------------------------------------------------------------------------------------------- Node, TypeScript, Dart, Ruby

    // A file in a subfolder with its own manifest (server\package.json) belongs to that app: npm, pub and bundler all run
    // it from there, where its .env, its config and its own tools (npx tsx, tsconfig.json paths) are.
    private static RunPlan? PlanInManifestFolder(Draft d, params string[] manifests)
    {
        var home = UnitRoot(d.Project, d.File, manifests);
        if (home == null || SamePath(home, d.Project)) return null;
        d.MoveTo(home, $"It runs in {d.ShowFolder(home)}, the folder of its {ManifestIn(home, manifests)}.");
        return d.Finish();
    }

    // ---------------------------------------------------------------------------------------------------- Reading the command

    private enum Family { Python, Node, TypeScript, Go, Dart, Ruby, Php, Java }

    // Runner is the program's token (python, node, java), Start the runner's last (run in go run), Target the file's.
    private sealed record Call(Family Family, int Runner, int Target);

    // A word of the command, without its quotes, and where it is in the command.
    private readonly record struct Token(string Text, int Start, int End);

    private static readonly Regex PythonRunner = new(@"^(?:python(?:\d+(?:\.\d+)?)?w?|pyw?)$");

    private static readonly Dictionary<Family, string[]> FileTypes = new()
    {
        [Family.Python] = [".py", ".pyw"],
        [Family.Node] = [".js", ".mjs", ".cjs", ".ts", ".mts", ".cts"],
        [Family.TypeScript] = [".ts", ".mts", ".cts", ".tsx", ".js", ".mjs", ".cjs", ".jsx"],
        [Family.Go] = [".go"],
        [Family.Dart] = [".dart"],
        [Family.Ruby] = [".rb"],
        [Family.Php] = [".php"],
        [Family.Java] = [".java"],
    };

    // Splits the command into words as cmd.exe does, or null when it is more than one program with its arguments:
    // &, |, < and > chain or redirect programs, ^ escapes, and %VARIABLES% only cmd.exe can fill in.
    private static List<Token>? Tokenize(string command)
    {
        var tokens = new List<Token>();
        var i = 0;
        while (true)
        {
            while (i < command.Length && char.IsWhiteSpace(command[i])) i++;
            if (i == command.Length) return tokens;

            var start = i;
            var text = new StringBuilder();
            var quoted = false;
            for (; i < command.Length && (quoted || !char.IsWhiteSpace(command[i])); i++)
            {
                var c = command[i];
                if (c == '"') quoted = !quoted;
                else if (c == '%' || (!quoted && c is '&' or '|' or '<' or '>' or '^')) return null;
                else text.Append(c);
            }
            if (quoted) return null;
            tokens.Add(new Token(text.ToString(), start, i));
        }
    }

    private static Call? Parse(List<Token> t)
    {
        var name = ProgramName(t[0].Text);

        // Python behind a project tool: uv run app.py, poetry run python app.py.
        if (name is "uv" or "rye" or "poetry" or "pipenv" or "pdm" or "hatch" && t.Count > 2 && t[1].Text == "run")
        {
            if (name is "uv" or "rye" && HasType(t[2].Text, Family.Python)) return new Call(Family.Python, 0, 2);
            return PythonRunner.IsMatch(ProgramName(t[2].Text)) ? AfterFlags(Family.Python, t, 2, 2) : null;
        }
        if (PythonRunner.IsMatch(name)) return AfterFlags(Family.Python, t, 0, 0);
        if (name is "node" or "nodemon") return AfterFlags(Family.Node, t, 0, 0);

        // npx tsx app.ts, tsx watch app.ts, ts-node app.ts.
        var at = 0;
        if (name == "npx")
        {
            at = 1;
            while (at < t.Count && t[at].Text is "-y" or "--yes") at++;
            if (at == t.Count) return null;
            name = ProgramName(t[at].Text);
        }
        if (name is "tsx" or "ts-node" or "ts-node-dev")
            return AfterFlags(Family.TypeScript, t, at, at + 1 < t.Count && t[at + 1].Text == "watch" ? at + 1 : at);
        if (at > 0) return null;

        return name switch
        {
            "go" when t.Count > 1 && t[1].Text == "run" => AfterFlags(Family.Go, t, 0, 1),
            "dart" => AfterFlags(Family.Dart, t, 0, t.Count > 1 && t[1].Text == "run" ? 1 : 0),
            "bundle" when t.Count > 2 && t[1].Text == "exec" && ProgramName(t[2].Text) == "ruby" => AfterFlags(Family.Ruby, t, 2, 2),
            "ruby" => AfterFlags(Family.Ruby, t, 0, 0),
            "php" => AfterFlags(Family.Php, t, 0, 0),
            "java" => AfterFlags(Family.Java, t, 0, 0),
            _ => null,
        };
    }

    // The file the runner's flags lead to; null when there is none, or a flag means something else runs (python -m,
    // node -e, php -S), or the runner already has its own idea of the folder (go run -C).
    private static Call? AfterFlags(Family family, List<Token> t, int runner, int start)
    {
        for (var i = start + 1; i < t.Count; i++)
        {
            var text = t[i].Text;
            if (text.Length < 2 || text[0] != '-')
            {
                if (!HasType(text, family)) return null;
                // go run a.go b.go names its files itself.
                if (family == Family.Go && t.Skip(i + 1).Any(next => HasType(next.Text, Family.Go))) return null;
                return new Call(family, runner, i);
            }
            switch (FlagKind(family, text))
            {
                case Flag.Stops: return null;
                case Flag.TakesValue: i++; break;
            }
        }
        return null;
    }

    private enum Flag { Alone, TakesValue, Stops }

    private static Flag FlagKind(Family family, string flag) => family switch
    {
        Family.Python => flag switch
        {
            "-X" or "-W" or "--check-hash-based-pycs" => Flag.TakesValue,
            _ when flag.StartsWith("--") || flag.StartsWith("-X") || flag.StartsWith("-W") || flag.StartsWith("-V:") || char.IsDigit(flag[1]) => Flag.Alone,
            // -m and -c, alone or among others (-um), run a module or a line of code instead of a file.
            _ when flag.IndexOfAny(['m', 'c']) >= 0 => Flag.Stops,
            _ => Flag.Alone,
        },
        Family.Node => flag switch
        {
            "-e" or "--eval" or "-p" or "--print" or "-c" or "--check" or "-i" or "--interactive" or "--test" or "--run" => Flag.Stops,
            "-r" or "--require" or "--import" or "--loader" or "--experimental-loader" or "--env-file" or "--env-file-if-exists"
                or "-C" or "--conditions" or "--input-type" or "--watch-path" or "--title" or "--inspect-port" => Flag.TakesValue,
            _ => Flag.Alone,
        },
        Family.TypeScript => flag switch
        {
            "-e" or "--eval" or "-p" or "--print" or "-i" or "--interactive" or "--test" => Flag.Stops,
            "--tsconfig" or "-P" or "--project" or "-O" or "--compiler-options" or "-r" or "--require" or "--import"
                or "--env-file" or "-C" or "--compiler" or "--ignore" or "--include" or "--exclude" => Flag.TakesValue,
            _ => Flag.Alone,
        },
        Family.Go => flag.TrimStart('-') switch
        {
            "C" => Flag.Stops,
            "tags" or "ldflags" or "gcflags" or "asmflags" or "mod" or "modfile" or "exec" or "p" or "overlay" or "pgo" or "o"
                or "toolexec" or "installsuffix" or "compiler" or "gccgoflags" or "pkgdir" or "covermode" or "coverpkg"
                or "buildmode" => Flag.TakesValue,
            _ => Flag.Alone,
        },
        Family.Dart => flag.StartsWith("--packages") ? Flag.Stops : Flag.Alone,
        Family.Ruby => flag switch
        {
            "-e" or "-C" => Flag.Stops,
            "-I" or "-r" or "-E" or "--encoding" => Flag.TakesValue,
            _ => Flag.Alone,
        },
        Family.Php => flag switch
        {
            "-S" or "-r" or "-a" or "-i" or "-l" or "-s" or "-w" or "-m" or "-v" => Flag.Stops,
            "-d" or "-c" or "-t" or "-z" => Flag.TakesValue,
            _ => Flag.Alone,
        },
        // java's own flags (a class path, preview features) say how to run it: such a command runs as typed.
        _ => Flag.Stops,
    };

    private static bool HasType(string file, Family family) =>
        FileTypes[family].Any(type => file.EndsWith(type, StringComparison.OrdinalIgnoreCase));

    // python for python, python3.12, C:\Python312\python.exe and "py.exe".
    private static string ProgramName(string token)
    {
        var name = Path.GetFileName(token).ToLowerInvariant();
        foreach (var extension in new[] { ".exe", ".cmd", ".bat" })
            if (name.EndsWith(extension)) return name[..^extension.Length];
        return name;
    }

    // ---------------------------------------------------------------------------------------------------- Folders and files

    // The nearest folder from the file's up to the project's that has one of the manifests; null when none has, or the
    // file isn't in the project.
    private static string? UnitRoot(string project, string file, params string[] manifests)
    {
        var dir = Path.GetDirectoryName(file);
        if (dir == null || IsOutside(Path.GetRelativePath(project, dir))) return null;
        for (; dir != null; dir = Path.GetDirectoryName(dir))
        {
            if (manifests.Any(manifest => File.Exists(Path.Combine(dir, manifest)))) return dir;
            if (SamePath(dir, project)) return null;
        }
        return null;
    }

    private static string ManifestIn(string folder, params string[] manifests) =>
        manifests.FirstOrDefault(manifest => File.Exists(Path.Combine(folder, manifest))) ?? manifests[0];

    // Of two folders that both hold the file, the one further up.
    private static string? Outermost(string? a, string? b) =>
        a == null ? b : b == null ? a : a.Length <= b.Length ? a : b;

    private static bool IsOutside(string relative) =>
        Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("..\\") || relative.StartsWith("../");

    private static string Normalize(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    private static bool SamePath(string a, string b) => string.Equals(Normalize(a), Normalize(b), StringComparison.OrdinalIgnoreCase);

    // The start of the file, enough for its imports and declarations, without reading a huge one whole.
    private static string ReadSource(string file)
    {
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var buffer = new char[256 * 1024];
        var read = reader.ReadBlock(buffer, 0, buffer.Length);
        return new string(buffer, 0, read);
    }

    private static string ShortHash(string path) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path.ToLowerInvariant())))[..16].ToLowerInvariant();

    // ---------------------------------------------------------------------------------------------------- The plan being made

    private sealed class Draft(string projectPath, string project, string command, List<Token> tokens, Call call, string file)
    {
        public string Project { get; } = project;
        public List<Token> Tokens { get; } = tokens;
        public Call Call { get; } = call;
        public string File { get; } = file;

        // New text for words of the command, by their index.
        public Dictionary<int, string> Replace { get; } = new();

        // A different command altogether (php -S, javac then java), in place of the typed one with its words replaced.
        public string? WholeCommand { get; set; }

        public string WorkingDirectory { get; private set; } = project;
        public List<string> Notes { get; } = new();
        public bool StandsAlone { get; set; } = true;

        private readonly Dictionary<string, string> _environment = new(StringComparer.OrdinalIgnoreCase);
        private bool _moved;

        /// <summary>
        /// Runs it from the folder instead of the project's. Paths before the file (a venv's python, --env-file .env)
        /// become full paths, the file is named from the folder, and the note goes in. False, and it stays in the
        /// project folder, when the program's own arguments name a path that only the project folder has.
        /// </summary>
        public bool MoveTo(string folder, string note)
        {
            for (var i = Call.Target + 1; i < Tokens.Count; i++)
                if (PathIn(Tokens[i].Text) is { } path && Exists(Project, path) && !Exists(folder, path)) return false;

            for (var i = 0; i < Call.Target; i++)
            {
                if (Replace.ContainsKey(i) || PathIn(Tokens[i].Text) is not { } path || !Exists(Project, path)) continue;
                var text = Tokens[i].Text;
                var full = Path.GetFullPath(Path.Combine(Project, path));
                Replace[i] = StartCommandBuilder.Quote(text.StartsWith('-') ? text[..(text.IndexOf('=') + 1)] + full : full);
            }
            Replace.TryAdd(Call.Target, StartCommandBuilder.Quote(Path.GetRelativePath(folder, File)));
            RunIn(folder);
            Notes.Add(note);
            return true;
        }

        /// <summary>Runs it from the folder, for a command made anew that names its paths from there.</summary>
        public void RunIn(string folder)
        {
            if (SamePath(folder, Project)) return;
            WorkingDirectory = folder;
            _moved = true;
        }

        /// <summary>Puts the folder first on PYTHONPATH, ahead of any the app was started with.</summary>
        public void AddToPythonPath(string folder, string what)
        {
            var current = _environment.TryGetValue("PYTHONPATH", out var set) ? set : System.Environment.GetEnvironmentVariable("PYTHONPATH");
            _environment["PYTHONPATH"] = string.IsNullOrEmpty(current) ? folder : $"{folder};{current}";
            Notes.Add($"PYTHONPATH starts with {ShowFolder(folder)}, where Python finds {what}.");
        }

        public RunPlan? Finish()
        {
            if (WholeCommand == null && Replace.Count == 0 && !_moved && _environment.Count == 0) return null;
            return new RunPlan(
                WholeCommand ?? Rebuild(),
                _moved ? WorkingDirectory : projectPath,
                _environment,
                Notes,
                StandsAlone && !_moved && _environment.Count == 0);
        }

        // The typed command with its replaced words, its spacing and its other words as they were.
        private string Rebuild()
        {
            var text = new StringBuilder();
            var at = 0;
            for (var i = 0; i < Tokens.Count; i++)
            {
                text.Append(command, at, Tokens[i].Start - at).Append(TextOf(i));
                at = Tokens[i].End;
            }
            return text.Append(command, at, command.Length - at).ToString();
        }

        /// <summary>The word as the command now has it, quotes and all.</summary>
        public string TextOf(int index) =>
            Replace.TryGetValue(index, out var text) ? text : command[Tokens[index].Start..Tokens[index].End];

        /// <summary>The words before this one, as the command now has them: the runner and its flags.</summary>
        public string TextBefore(int index) => string.Join(' ', Enumerable.Range(0, index).Select(TextOf));

        /// <summary>Everything after this word, as typed: the program's own arguments, with the space before them.</summary>
        public string TextAfter(int index) => command[Tokens[index].End..].TrimEnd();

        public string QuoteFromProject(string path)
        {
            var relative = Path.GetRelativePath(Project, path);
            return StartCommandBuilder.Quote(IsOutside(relative) ? path : relative);
        }

        public string Show(string path)
        {
            var relative = Path.GetRelativePath(Project, path);
            return IsOutside(relative) ? path : relative;
        }

        public string ShowFolder(string folder) => SamePath(folder, Project) ? "the project folder" : Show(folder);

        // A word that names a file or folder by a relative path (.env, src\app.py, --env-file=.\x), else null.
        private static string? PathIn(string text)
        {
            var value = text.StartsWith('-') ? text.Contains('=') ? text[(text.IndexOf('=') + 1)..] : null : text;
            if (string.IsNullOrEmpty(value) || Path.IsPathRooted(value)) return null;
            return value.IndexOfAny(['\\', '/']) >= 0 || value.StartsWith('.') ? value : null;
        }

        private static bool Exists(string folder, string path) =>
            System.IO.File.Exists(Path.Combine(folder, path)) || Directory.Exists(Path.Combine(folder, path));
    }
}
