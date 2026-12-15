using System.Text.RegularExpressions;
using System.Xml.Linq;
using TicketFlow.Core.Checks;

namespace TicketFlow.Core.Migrations;

/// <summary>
/// One EF Core DbContext that has migrations, and how <c>dotnet ef</c> is pointed at it. Project paths are repo-relative
/// with forward slashes; <see cref="Id"/> (the full type name when the namespace is known) is what <c>--context</c> gets
/// and what connection strings are stored under.
/// </summary>
public sealed record EfContextInfo(
    string Id,
    string Name,
    string? ContextProject,
    string MigrationsProject,
    string StartupProject,
    string StartupRule,
    int Migrations,
    bool StartupOverridden,
    List<string> Notes)
{
    /// <summary>Read by the design-time factory for its connection string; dotnet ef runs with each set to the chosen one.</summary>
    public List<string> EnvironmentVariables { get; init; } = [];
}

public sealed record EfDetection(string Repo, List<EfContextInfo> Contexts, List<string> Notes);

/// <summary>
/// Finds a repo's EF Core contexts from the files on disk (deterministic, no build):
/// <list type="number">
/// <item>Every <c>*ModelSnapshot.cs</c> with <c>[DbContext(typeof(X))]</c> is one context; the project holding it is the
/// migrations project (<c>--project</c>).</item>
/// <item>X's declaration (outside test projects) gives its namespace; several are told apart by the snapshot's usings.</item>
/// <item>Startup project, first rule that matches: (a) an <c>IDesignTimeDbContextFactory&lt;X&gt;</c> in the context's or
/// the migrations project, and the migrations project references Microsoft.EntityFrameworkCore.Design → the migrations
/// project; (b) the project calling <c>MigrationsAssembly("&lt;migrations assembly&gt;")</c>; (c) a web/exe project that
/// references the migrations project; (d) the migrations project.</item>
/// </list>
/// </summary>
public static partial class EfContextDetector
{
    [GeneratedRegex(@"\[\s*DbContext\s*\(\s*typeof\s*\(\s*(?:global::)?([\w.]+)\s*\)\s*\)\s*\]")]
    private static partial Regex DbContextAttribute();

    [GeneratedRegex(@":\s*ModelSnapshot\b")]
    private static partial Regex ModelSnapshotBase();

    [GeneratedRegex(@"^\s*namespace\s+([\w.]+)", RegexOptions.Multiline)]
    private static partial Regex NamespaceDecl();

    [GeneratedRegex(@"^\s*using\s+(?:static\s+)?([\w.]+)\s*;", RegexOptions.Multiline)]
    private static partial Regex UsingDecl();

    [GeneratedRegex(@"\[\s*Migration\s*\(\s*""")]
    private static partial Regex MigrationAttribute();

    [GeneratedRegex(@"MigrationsAssembly\s*\(\s*""([^""]+)""\s*\)")]
    private static partial Regex MigrationsAssemblyCall();

    [GeneratedRegex(@"Include\s*=\s*""Microsoft\.EntityFrameworkCore\.Design""", RegexOptions.IgnoreCase)]
    private static partial Regex EfDesignReference();

    private static Regex ClassDecl(string name) => new($@"\bclass\s+{Regex.Escape(name)}\b(?!\s*\.)", RegexOptions.CultureInvariant);

    private static Regex FactoryDecl(string name) =>
        new($@"IDesignTimeDbContextFactory\s*<\s*(?:global::)?(?:[\w]+\.)*{Regex.Escape(name)}\s*>", RegexOptions.CultureInvariant);

    /// <param name="startupOverrides">Context id → repo-relative startup project chosen by the user (wins over detection).</param>
    public static EfDetection Detect(string repoName, string repoRoot, IReadOnlyDictionary<string, string>? startupOverrides = null)
    {
        var root = Path.GetFullPath(repoRoot);
        if (!Directory.Exists(root)) return new EfDetection(repoName, [], ["Folder not found"]);

        var scan = Scan(root);
        var snapshots = scan.Sources
            .Where(f => f.EndsWith("ModelSnapshot.cs", StringComparison.OrdinalIgnoreCase))
            .Select(f => (Path: f, Text: Read(f)))
            .Where(s => ModelSnapshotBase().IsMatch(s.Text) && DbContextAttribute().IsMatch(s.Text))
            .ToList();
        if (snapshots.Count == 0) return new EfDetection(repoName, [], ["No EF Core migrations found (no *ModelSnapshot.cs in this repo)"]);

        var migrationDirs = snapshots.Select(s => Path.GetDirectoryName(s.Path)!).ToList();
        // everything but the migrations themselves: that's where contexts, factories and MigrationsAssembly calls live
        var code = scan.Sources
            .Where(f => !migrationDirs.Any(d => IsUnder(f, d)) && !f.EndsWith(".Designer.cs", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var texts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string Text(string f) => texts.TryGetValue(f, out var t) ? t : texts[f] = Read(f);

        var contexts = new List<EfContextInfo>();
        foreach (var (snapPath, snapText) in snapshots.OrderBy(s => s.Path, StringComparer.OrdinalIgnoreCase))
        {
            var notes = new List<string>();
            var typeName = DbContextAttribute().Match(snapText).Groups[1].Value;
            var name = typeName.Split('.')[^1];
            var qualifier = typeName.Contains('.') ? typeName[..typeName.LastIndexOf('.')] : null;
            var migrationsProject = scan.ProjectOf(snapPath);
            if (migrationsProject is null)
            {
                notes.Add($"{Rel(root, snapPath)} is not inside a project");
                continue;
            }

            // the context's declaration: not in a test project; several → the snapshot's qualifier or usings decide
            var cls = ClassDecl(name);
            var candidates = code
                .Where(f => Text(f).Contains(name, StringComparison.Ordinal) && cls.IsMatch(Text(f)))
                .Select(f => (File: f, Namespace: NamespaceAt(Text(f), cls.Match(Text(f)).Index), Project: scan.ProjectOf(f)))
                .Where(c => c.Project is null || !IsTestProject(c.Project))
                .ToList();
            if (qualifier is not null)
            {
                var exact = candidates.Where(c => c.Namespace == qualifier).ToList();
                if (exact.Count > 0) candidates = exact;
            }
            if (candidates.Count > 1)
            {
                var imported = new HashSet<string>(UsingDecl().Matches(snapText).Select(m => m.Groups[1].Value)) { NamespaceAt(snapText, snapText.Length) ?? "" };
                var byUsing = candidates.Where(c => c.Namespace is not null && imported.Contains(c.Namespace)).ToList();
                if (byUsing.Count > 0) candidates = byUsing;
            }
            if (candidates.Count > 1)
                notes.Add($"{name} is declared {candidates.Count} times; using {Rel(root, candidates[0].File)}");
            var decl = candidates.Count > 0 ? candidates[0] : default;
            if (decl.File is null) notes.Add($"Could not find the declaration of {name}; --context gets the short name");
            var ns = decl.File is not null ? decl.Namespace : qualifier;
            var id = ns is null ? name : $"{ns}.{name}";
            var contextProject = decl.Project;

            var migrations = Directory.EnumerateFiles(Path.GetDirectoryName(snapPath)!, "*.Designer.cs", SearchOption.AllDirectories)
                .Count(f => MigrationAttribute().IsMatch(Read(f)));

            var factoryFile = FactoryFile(scan, name, contextProject, migrationsProject, code, Text);
            var (startup, rule) = Startup(scan, root, factoryFile, migrationsProject, code, Text);
            var factoryProject = factoryFile is null ? null : scan.ProjectOf(factoryFile);
            var envVars = factoryFile is null ? [] : FactoryEnvironmentVariables(Text(factoryFile),
                code.Where(f => f != factoryFile && factoryProject is not null && Same(scan.ProjectOf(f), factoryProject)).Select(Text));
            var overridden = false;
            if (startupOverrides is not null && startupOverrides.TryGetValue(id, out var ov) && !string.IsNullOrWhiteSpace(ov))
            {
                var ovFull = Path.GetFullPath(Path.Combine(root, ov));
                if (File.Exists(ovFull))
                {
                    startup = ovFull;
                    rule = "Chosen by you";
                    overridden = true;
                }
                else notes.Add($"Your startup project {ov} no longer exists; using the detected one");
            }

            contexts.Add(new EfContextInfo(id, name, contextProject is null ? null : Rel(root, contextProject), Rel(root, migrationsProject),
                Rel(root, startup), rule, migrations, overridden, notes) { EnvironmentVariables = envVars });
        }

        return new EfDetection(repoName, contexts, []);
    }

    /// <summary>An <c>IDesignTimeDbContextFactory&lt;X&gt;</c> in the context's or the migrations project (EF only looks there).</summary>
    private static string? FactoryFile(ProjectScan scan, string name, string? contextProject, string migrationsProject, List<string> code, Func<string, string> text)
    {
        var factory = FactoryDecl(name);
        var dirs = new[] { contextProject, migrationsProject }.OfType<string>().Select(p => Path.GetDirectoryName(p)!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return code.FirstOrDefault(f =>
            dirs.Any(d => IsUnder(f, d)) &&
            (scan.ProjectOf(f) is { } p && (Same(p, contextProject) || Same(p, migrationsProject))) &&
            text(f).Contains("IDesignTimeDbContextFactory", StringComparison.Ordinal) && factory.IsMatch(text(f)));
    }

    /// <summary>
    /// Environment variables a design-time factory reads its connection string from: <c>GetEnvironmentVariable("X")</c>,
    /// <c>GetEnvironmentVariable(SomeConst)</c> with the const in the same file, and <c>GetConnectionString("X")</c>
    /// (→ <c>ConnectionStrings__X</c>, as configuration's environment provider reads it). Each is set to the chosen
    /// connection string for the dotnet ef process, so a factory that throws without one still runs.
    /// </summary>
    /// <param name="otherSources">More files to look in for a constant's value (the rest of the factory's project).</param>
    public static List<string> FactoryEnvironmentVariables(string factorySource, IEnumerable<string>? otherSources = null)
    {
        var sources = new List<string> { factorySource };
        string? Const(string ident)
        {
            var name = Regex.Escape(ident.Split('.')[^1]);
            foreach (var s in sources.Concat(otherSources ?? []))
            {
                var decl = Regex.Match(s, $@"\bstring\s+{name}\s*=\s*""([^""]+)""");
                if (decl.Success) return decl.Groups[1].Value;
            }
            return null;
        }
        string? Arg(Match m) => m.Groups["lit"].Success ? m.Groups["lit"].Value : Const(m.Groups["id"].Value);

        var names = new List<string>();
        names.AddRange(EnvVarCall().Matches(factorySource).Select(Arg).OfType<string>());
        names.AddRange(ConnectionStringCall().Matches(factorySource).Select(Arg).OfType<string>().Select(n => $"ConnectionStrings__{n}"));
        // configuration keys (config["X"], GetValue<string>("X"), GetSection("X")): environment variables when AddEnvironmentVariables is used
        names.AddRange(ConfigKey().Matches(factorySource).Select(Arg).OfType<string>().Select(n => n.Replace(":", "__")));
        // any other literal that looks like a connection-string variable name (read some other way)
        names.AddRange(PlainLiteral().Matches(factorySource).Select(m => m.Groups[1].Value).Where(v => ConnectionWord().IsMatch(v)));
        return names.Where(n => Regex.IsMatch(n, @"^[A-Za-z_][\w.:-]*$")).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private const string ArgPattern = @"\s*(?:""(?<lit>[^""]+)""|(?<id>[A-Za-z_][\w.]*)\s*[,)\]])";

    [GeneratedRegex(@"GetEnvironmentVariable\s*\(" + ArgPattern)]
    private static partial Regex EnvVarCall();

    [GeneratedRegex(@"GetConnectionString\s*\(" + ArgPattern)]
    private static partial Regex ConnectionStringCall();

    [GeneratedRegex(@"(?:\w\s*\[|GetValue\s*<[^>]+>\s*\(|GetSection\s*\()" + ArgPattern)]
    private static partial Regex ConfigKey();

    // "Name" but not $"…" or @"…"; names only (no spaces, dots or punctuation)
    [GeneratedRegex(@"(?<![$@\w])""([A-Za-z_][A-Za-z0-9_]{3,})""")]
    private static partial Regex PlainLiteral();

    [GeneratedRegex(@"conn|db|database|sql", RegexOptions.IgnoreCase)]
    private static partial Regex ConnectionWord();

    private static (string Project, string Rule) Startup(ProjectScan scan, string root, string? factoryFile, string migrationsProject,
        List<string> code, Func<string, string> text)
    {
        // (a) design-time factory next to the context or its migrations, and the migrations project can be a startup project
        if (factoryFile is not null)
        {
            if (EfDesignReference().IsMatch(Read(migrationsProject)))
                return (migrationsProject, $"Design-time factory in {Rel(root, factoryFile)}");
        }

        // (b) the app that tells EF where its migrations are
        var asm = AssemblyName(migrationsProject);
        var call = code.FirstOrDefault(f =>
            text(f).Contains("MigrationsAssembly", StringComparison.Ordinal) &&
            MigrationsAssemblyCall().Matches(text(f)).Any(m => string.Equals(m.Groups[1].Value, asm, StringComparison.OrdinalIgnoreCase)) &&
            scan.ProjectOf(f) is { } p && !IsTestProject(p));
        if (call is not null)
            return (scan.ProjectOf(call)!, $"Calls MigrationsAssembly(\"{asm}\") in {Rel(root, call)}");

        // (c) a runnable project that references the migrations project
        var app = scan.Projects
            .Where(p => !Same(p, migrationsProject) && !IsTestProject(p) && scan.References(p, migrationsProject))
            .Select(p => (Path: p, Kind: RunnableKind(p)))
            .Where(p => p.Kind > 0)
            .OrderByDescending(p => p.Kind)
            .ThenBy(p => p.Path.Count(c => c is '/' or '\\'))
            .ThenBy(p => p.Path, StringComparer.OrdinalIgnoreCase)
            .Select(p => p.Path)
            .FirstOrDefault();
        if (app is not null)
            return (app, "Runnable project that references the migrations project");

        // (d)
        return (migrationsProject, factoryFile is not null
            ? $"Migrations project (factory in {Rel(root, factoryFile)}, but the project doesn't reference Microsoft.EntityFrameworkCore.Design)"
            : "Migrations project (no factory, MigrationsAssembly call or app found)");
    }

    // ------------------------------------------------------------------ scanning

    private sealed class ProjectScan
    {
        public List<string> Sources { get; } = [];
        public List<string> Projects { get; } = [];
        private readonly Dictionary<string, string?> _projectOfDir = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, List<string>> _refs = new(StringComparer.OrdinalIgnoreCase);
        public required string Root { get; init; }

        /// <summary>The nearest .csproj at or above the file's folder (within the repo).</summary>
        public string? ProjectOf(string file)
        {
            var dir = Path.GetDirectoryName(file)!;
            var walked = new List<string>();
            string? found = null;
            for (var d = dir; d is not null && IsUnder(d, Root); d = Path.GetDirectoryName(d))
            {
                if (_projectOfDir.TryGetValue(d, out var known)) { found = known; break; }
                walked.Add(d);
                var p = Projects.Where(x => string.Equals(Path.GetDirectoryName(x), d, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (p is not null) { found = p; break; }
            }
            foreach (var w in walked) _projectOfDir[w] = found;
            return found;
        }

        public List<string> DirectRefs(string project)
        {
            if (_refs.TryGetValue(project, out var r)) return r;
            r = [];
            try
            {
                var dir = Path.GetDirectoryName(project)!;
                r = XDocument.Load(project).Descendants()
                    .Where(e => e.Name.LocalName == "ProjectReference")
                    .Select(e => (string?)e.Attribute("Include"))
                    .OfType<string>()
                    .Select(i => Path.GetFullPath(Path.Combine(dir, i.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar))))
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException) { }
            return _refs[project] = r;
        }

        public bool References(string from, string target)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var queue = new Queue<string>([from]);
            while (queue.Count > 0)
            {
                var p = queue.Dequeue();
                if (!seen.Add(p)) continue;
                foreach (var r in DirectRefs(p))
                {
                    if (Same(r, target)) return true;
                    queue.Enqueue(r);
                }
            }
            return false;
        }
    }

    private static ProjectScan Scan(string root)
    {
        var scan = new ProjectScan { Root = root };
        var stack = new Stack<string>([root]);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir))
                {
                    if (f.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)) scan.Sources.Add(f);
                    else if (f.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)) scan.Projects.Add(f);
                }
                foreach (var d in Directory.EnumerateDirectories(dir))
                    if (!CheckDetector.Pruned.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.'))
                        stack.Push(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        scan.Sources.Sort(StringComparer.OrdinalIgnoreCase);
        scan.Projects.Sort(StringComparer.OrdinalIgnoreCase);
        return scan;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The innermost namespace declared before <paramref name="index"/> (file-scoped or block).</summary>
    private static string? NamespaceAt(string text, int index) =>
        NamespaceDecl().Matches(text).Where(m => m.Index < index).Select(m => m.Groups[1].Value).LastOrDefault();

    private static bool IsTestProject(string project)
    {
        var name = Path.GetFileNameWithoutExtension(project);
        return CheckDetector.IsTestProject(project) ||
               name.EndsWith("Tests", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".Test", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>2 = web app, 1 = console/worker exe, 0 = library.</summary>
    private static int RunnableKind(string project)
    {
        var text = Read(project);
        if (text.Contains("Microsoft.NET.Sdk.Web", StringComparison.OrdinalIgnoreCase)) return 2;
        if (Regex.IsMatch(text, @"<OutputType>\s*(Win)?Exe\s*</OutputType>", RegexOptions.IgnoreCase) ||
            text.Contains("Microsoft.NET.Sdk.Worker", StringComparison.OrdinalIgnoreCase)) return 1;
        return 0;
    }

    private static string AssemblyName(string project)
    {
        var m = Regex.Match(Read(project), @"<AssemblyName>\s*([^<]+?)\s*</AssemblyName>");
        return m.Success && !m.Groups[1].Value.Contains("$(") ? m.Groups[1].Value : Path.GetFileNameWithoutExtension(project);
    }

    private static string Read(string path)
    {
        try { return File.ReadAllText(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    private static bool IsUnder(string path, string dir)
    {
        var d = dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return path.Equals(d, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(d + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(d + Path.AltDirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Same(string? a, string? b) => a is not null && b is not null && string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    internal static string Rel(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
