using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mutato.Cli.Setup;

// `mutato init`'s import of an existing Stryker.NET config. A repo moving over from Stryker has
// already written down its thresholds, its incremental target and its scope; init carries what
// maps faithfully into `.mutato/config.json` and names everything it leaves behind, so nothing is
// lost silently. Pure: this file finds, parses and maps — InitCommand decides whether to import
// and prints the result.
//
// Stryker's own rules, from its source (Stryker.CLI ConfigBuilder / FileConfigReader):
//   * with no --config-file it reads the first of stryker-config.json, .yml, .yaml in the
//     directory it runs from (its docs recommend the test project's folder);
//   * the options sit under a single "stryker-config" root object; JSON comments are allowed;
//   * relative paths (test-projects, solution) resolve against that run directory, which for a
//     default-named file is the file's own directory — so that is the anchor used here.
internal static class StrykerImport
{
    /// <summary>Stryker.NET's default config names, in its order of precedence.</summary>
    public static readonly string[] DefaultFileNames = [
        "stryker-config.json",
        "stryker-config.yml",
        "stryker-config.yaml"
    ];

    /// <summary>The Stryker config Stryker itself would pick up when run from <paramref name="dir"/>.</summary>
    public static string? Find(string dir) =>
        DefaultFileNames.Select(n => Path.Combine(dir, n)).FirstOrDefault(File.Exists);

    /// <summary>
    /// The nearest Stryker config from <paramref name="testsDir"/> up to, but not including,
    /// <paramref name="root"/>: the test project's folder (where Stryker's docs put it), then each
    /// folder above it — which is where a repo that runs Stryker against its solution keeps it.
    /// The test project's own folder is read even when it is not under <paramref name="root"/>
    /// (init run from a library folder with a sibling test project).
    /// </summary>
    public static string? FindAbove(string testsDir, string root)
    {
        if (Find(testsDir) is { } own)
        {
            return own;
        }

        var stop = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (var dir = Path.GetFullPath(testsDir); dir is not null && Path.GetRelativePath(
            stop,
            dir) is var rel && rel != "." && !rel.StartsWith(".."); dir = Path.GetDirectoryName(dir))
        {
            if (Find(dir) is { } found)
            {
                return found;
            }
        }
        return null;
    }

    /// <summary>YAML is detected but not read: no YAML parser ships in the solution.</summary>
    public static bool IsYaml(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".yml" or ".yaml";

    /// <summary>A key the import did not carry, and why.</summary>
    public sealed record Dropped(string Key, string Why);

    /// <summary>
    /// What a Stryker config maps to. <see cref="Config"/> holds only the imported keys;
    /// <see cref="Imported"/> describes them for init's output; <see cref="NotImported"/> is every
    /// other key the file set. <see cref="ProjectName"/> is not imported as a value — mutato keeps its own discovery —
    /// but init checks the pair against it and <see cref="TestProjects"/>, as written; test-projects is also imported
    /// whole, rebased to the init root, as <c>test-projects</c>.
    /// </summary>
    public sealed record Mapping(
        MutationConfig Config,
        IReadOnlyList<string> Imported,
        IReadOnlyList<Dropped> NotImported,
        string? ProjectName,
        IReadOnlyList<string> TestProjects);

    /// <summary>The "stryker-config" object of <paramref name="json"/>, or null with
    /// <paramref name="error"/> set when the file isn't a usable Stryker config.</summary>
    public static JsonElement? Parse(string json, out string? error)
    {
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(
                json,
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("stryker-config", out var options)
                && options.ValueKind == JsonValueKind.Object)
            {
                return options.Clone();
            }
            error = "no \"stryker-config\" root object";
            return null;
        }
        catch (JsonException e)
        {
            error = e.Message;
            return null;
        }
    }

    // Stryker keys with no mutato counterpart, and why. Anything not listed here and not mapped
    // below falls back to "no mutato equivalent".
    static readonly Dictionary<string, string> Unmapped = new(StringComparer.Ordinal)
    {
        ["solution"] = "mutato builds the target/test project pair, not the solution",
        ["additional-timeout"] = "Stryker's slack on top of the measured test time — not mutato's per-mutant ceiling (timeout)",
        ["timeout-ratio"] = "mutato budgets each mutant from its own coverage, not a ratio of the baseline",
        ["mutation-level"] = "mutato has one operator set (plus opt-in flags such as --numeric-literals)",
        ["reporters"] = "mutato always writes its HTML report (and --json for the Stryker-schema JSON); for Stryker's "
            + "dashboard reporter set dashboard: true",
        ["report-file-name"] = "set html-report / json-report to the report paths instead",
        ["project-info"] = "dashboard identifiers: set dashboard-project, dashboard-version and dashboard-module by hand "
            + "(in GitHub Actions they default to the repository, the branch and the target)",
        ["dashboard-url"] = "set dashboard-url by hand (needed only for a self-hosted dashboard)",
        ["baseline"] = "no mutato equivalent (Stryker's baseline also implies since — set since by hand for incremental runs)",
        ["coverage-analysis"] = "mutato always routes each mutant by per-test coverage",
        ["test-case-filter"] = "mutato selects tests by class (test-classes, exclude-test-classes), not by a test-case filter expression",
        ["test-runner"] = "mutato picks its host from the test framework (see --host)",
        ["language-version"] = "deprecated in Stryker; mutato builds with the project's own LangVersion",
        ["verbosity"] = "no mutato equivalent",
        ["disable-bail"] = "no mutato equivalent",
        ["disable-mix-mutants"] = "no mutato equivalent",
        ["break-on-initial-test-failure"] = "mutato always stops on a failing baseline",
    };

    // Stryker's documented default for since.target.
    const string DefaultSinceTarget = "master";

    /// <summary>
    /// Map Stryker <paramref name="options"/> (the "stryker-config" object) into mutato config keys.
    /// <paramref name="projectDir"/> is the target project's directory relative to the init root
    /// (forward slashes; "" when the project sits at the root): Stryker's mutate globs are
    /// project-relative, mutato's files globs are path suffixes, so rooting needs it. Null when init set up several
    /// targets and the Stryker project names none of them: then the globs aren't mapped, since they are relative to
    /// one project's folder and there is no telling which.
    /// <paramref name="configDir"/> is the Stryker config's own directory relative to the init root, in the same form:
    /// its test-projects are relative to it, mutato's to the root.
    /// </summary>
    public static Mapping Map(JsonElement options, string? projectDir, string configDir = "")
    {
        var cfg = new MutationConfig();
        var imported = new List<string>();
        var dropped = new List<Dropped>();
        string? projectName = null;
        var testProjects = new List<string>();

        foreach (var prop in options.EnumerateObject())
        {
            var v = prop.Value;
            switch (prop.Name)
            {
                case "thresholds" when v.ValueKind == JsonValueKind.Object:
                    foreach (var t in v.EnumerateObject())
                    {
                        var key = $"thresholds.{t.Name}";
                        if (t.Name is not ("high" or "break"))
                        {
                            dropped.Add(new(key, t.Name == "low"
                                ? "mutato's thresholds have only high and break"
                                : "no mutato equivalent"));
                        }
                        // TryGetInt32 throws on a non-number, so the kind is checked first: a
                        // null or "80" must reach the dropped-key line, not abort init.
                        else if (t.Value.ValueKind == JsonValueKind.Number && t.Value.TryGetInt32(out var n))
                        {
                            cfg.Thresholds ??= new MutationConfig.ThresholdConfig();
                            if (t.Name == "high")
                            {
                                cfg.Thresholds.High = n;
                            }
                            else
                            {
                                cfg.Thresholds.Break = n;
                            }
                            imported.Add($"{key} {n}");
                        }
                        else
                        {
                            dropped.Add(new(key, "not a whole number"));
                        }
                    }
                    break;

                case "since":
                    MapSince(v, cfg, imported, dropped);
                    break;

                case "mutate" when v.ValueKind == JsonValueKind.Array:
                    MapMutate(
                        v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!),
                        projectDir,
                        cfg,
                        imported,
                        dropped);
                    break;

                case "concurrency" when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(
                    out var workers) && workers > 0:
                    cfg.Workers = workers;
                    imported.Add($"workers {workers} (from concurrency)");
                    break;

                // Stryker passes this through to a solution build, which takes the solution
                // "Config|Platform" form ("Debug|AnyCPU"); mutato builds the project pair,
                // where that is no configuration name at all. Keep the configuration; a platform
                // other than AnyCPU has no mutato flag, so it is named rather than lost.
                case "configuration" when v.ValueKind == JsonValueKind.String:
                    var parts = v.GetString()!.Split('|', 2, StringSplitOptions.TrimEntries);
                    cfg.Configuration = parts[0];
                    imported.Add($"configuration {cfg.Configuration}");
                    if (parts.Length == 2 && parts[1].Replace(" ", "") is var platform
                        && !platform.Equals("AnyCPU", StringComparison.OrdinalIgnoreCase))
                    {
                        dropped.Add(new("configuration (platform)",
                            $"platform {parts[1]} — mutato builds the project's default platform"));
                    }
                    break;

                // The same glob syntax, matched the same way (IgnoredMethods.cs in the C#
                // wrapper), so the list is carried verbatim. An empty list is no setting.
                case "ignore-methods" when v.ValueKind == JsonValueKind.Array:
                    var methods = v.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!.Trim())
                        .Where(m => m.Length > 0)
                        .ToArray();
                    if (methods.Length > 0)
                    {
                        cfg.IgnoreMethods = methods;
                        imported.Add($"ignore-methods {string.Join(", ", methods)}");
                    }
                    break;

                case "ignore-mutations" when v.ValueKind == JsonValueKind.Array:
                    MapIgnoreMutations(
                        v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!),
                        cfg,
                        imported,
                        dropped);
                    break;

                case "target-framework" when v.ValueKind == JsonValueKind.String:
                    cfg.TargetFramework = v.GetString();
                    imported.Add($"target-framework {cfg.TargetFramework}");
                    break;

                // Not imported as a value: init checks its discovered pair against it.
                case "project" when v.ValueKind == JsonValueKind.String:
                    projectName = v.GetString();
                    break;

                // Imported whole (ADR 0002): a run takes several test projects, in the order given.
                case "test-projects" when v.ValueKind == JsonValueKind.Array:
                    testProjects.AddRange(
                        v.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!));
                    if (testProjects.Count > 0)
                    {
                        cfg.TestProjects = [
                            .. testProjects.Select(t => Rooted(configDir, t)).Distinct(StringComparer.Ordinal)
                        ];
                        imported.Add($"test-projects {string.Join(", ", cfg.TestProjects)}");
                    }
                    break;

                default:
                    dropped.Add(new(prop.Name, Unmapped.TryGetValue(prop.Name, out var why) ? why
                        : prop.Name is "thresholds" or "since" or "mutate" or "concurrency" or "configuration" or "target-framework" or "project" or "test-projects" or "ignore-methods" or "ignore-mutations"
                            ? "unexpected value type"
                            : "no mutato equivalent"));
                    break;
            }
        }

        return new Mapping(cfg, imported, dropped, projectName, testProjects);
    }

    // Each Stryker mutator becomes the operators that make the same kind of change (MutationOperators.Stryker), the
    // table `// Stryker disable` comments read. Stryker's finer entries (`linq.Sum`, `string.empty`) name one change
    // of a mutator; mutato excludes whole operators, so those are named rather than widened. An operator Stryker
    // spreads over several mutators (MutationOperators.StrykerShared) is excluded only once every one of them is
    // ignored; until then the entry is named as imported in part, since excluding the operator would also drop the
    // mutants of a mutator the config keeps.
    static void MapIgnoreMutations(IEnumerable<string> entries, MutationConfig cfg, List<string> imported,
        List<Dropped> dropped)
    {
        var list = entries.Select(e => e.Trim()).Where(e => e.Length > 0).ToList();
        var ignored = list.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var operators = new List<string>();
        foreach (var entry in list)
        {
            if (entry.Contains('.'))
            {
                dropped.Add(new($"ignore-mutations ({entry})",
                    "mutato excludes whole operators: use a `// mutation disable` comment where it matters"));
            }
            else if (!MutationOperators.Stryker.TryGetValue(entry, out var categories))
            {
                dropped.Add(new($"ignore-mutations ({entry})", "not one of Stryker's mutators"));
            }
            else if (categories.Count == 0)
            {
                dropped.Add(new($"ignore-mutations ({entry})", "mutato makes no such mutants"));
            }
            else
            {
                foreach (var category in categories)
                {
                    var kept = MutationOperators.StrykerShared.GetValueOrDefault(category, [])
                        .Where(m => !ignored.Contains(m))
                        .ToList();
                    if (kept.Count == 0)
                    {
                        operators.Add(MutationOperators.Name(category));
                    }
                    else
                    {
                        var name = MutationOperators.Name(category);
                        dropped.Add(new($"ignore-mutations ({entry})",
                            $"`{name}` not excluded: some of its mutants are Stryker's {string.Join(" and ", kept)}, "
                            + $"which the config keeps; add `{name}` to exclude-operators to drop them all, or use a "
                            + $"`// Stryker disable {entry}` comment where it matters"));
                    }
                }
            }
        }

        if (operators.Count > 0)
        {
            cfg.ExcludeOperators = [.. operators.Distinct(StringComparer.Ordinal)];
            imported.Add($"exclude-operators {string.Join(", ", cfg.ExcludeOperators)} (from ignore-mutations)");
        }
    }

    // Stryker's file-config since is an object, implicitly enabled when present ({"since": {}}
    // means on); `since: true|false` is its CLI shape, accepted here too. The target defaults to
    // master. Stryker diffs the working tree against the target's tree and mutates whole changed
    // files; mutato diffs against merge-base(target, HEAD) and scopes to the changed lines.
    static void MapSince(JsonElement v, MutationConfig cfg, List<string> imported, List<Dropped> dropped)
    {
        bool enabled;
        string? target = null;
        switch (v.ValueKind)
        {
            case JsonValueKind.True or JsonValueKind.False:
                enabled = v.GetBoolean();
                break;
            case JsonValueKind.Object:
                enabled = !(v.TryGetProperty("enabled", out var e) && e.ValueKind == JsonValueKind.False);
                foreach (var p in v.EnumerateObject())
                {
                    switch (p.Name)
                    {
                        case "target" when p.Value.ValueKind == JsonValueKind.String:
                            target = p.Value.GetString();
                            break;
                        case "enabled":
                            break;
                        case "ignore-changes-in":
                            dropped.Add(
                                new(
                                "since.ignore-changes-in",
                                "mutato's since already scopes to the changed source lines"));
                            break;
                        default:
                            dropped.Add(new($"since.{p.Name}", "no mutato equivalent"));
                            break;
                    }
                }
                break;
            default:
                dropped.Add(new("since", "unexpected value type"));
                return;
        }

        if (!enabled)
        {
            dropped.Add(new("since", "disabled in the Stryker config (enabled: false)"));
            if (target is not null)
            {
                dropped.Add(new("since.target", "since is disabled"));
            }
            return;
        }

        cfg.Since = string.IsNullOrWhiteSpace(target) ? DefaultSinceTarget : target;
        imported.Add(
            $"since {cfg.Since}{(target is null ? " (Stryker's default target)" : "")} — mutato diffs against merge-base({cfg.Since}, HEAD), line-granular");
    }

    // A Stryker span suffix: Foo.cs{10..32}{40..50}.
    static readonly Regex SpanSuffix = new(@"(\{\d+\.\.\d+\})+$", RegexOptions.CultureInvariant);

    // Stryker's mutate: project-relative DotNet.Glob patterns, `!` to exclude, optional {a..b}
    // spans; with only exclusions, everything else is included. mutato's files: comma-separated
    // globs matched against the file name or as a path suffix (`*` within a segment, `**` across
    // segments — but `**/` needs at least one directory there, where Stryker's matches zero).
    // A pattern maps when it means the same file set:
    //   * "**/*" / "**/*.cs" — everything: no files key at all;
    //   * "**/<rest>" with no other `**` — verbatim (a suffix match anywhere in the project);
    //   * "<dir>/<name>" with no `**` — rooted at the project's directory, which pins the suffix.
    //     That includes a bare "*" / "*.*": in Stryker they match the project ROOT only (`*` never
    //     crosses a directory), so they are rooted too, not widened to everything.
    // Exclusions map by the same rules to exclude-files, which applies whatever files says. One that can't be mapped is
    // dropped on its own: the run then covers MORE than Stryker's, never less. If any include can't be mapped, no files
    // key is written: a partial union would quietly mutate LESS than Stryker did.
    internal static void MapMutate(
        IEnumerable<string> patterns,
        string? projectDir,
        MutationConfig cfg,
        List<string> imported,
        List<Dropped> dropped)
    {
        var severalTargets = projectDir is null;
        var includesDropped = false;
        if (severalTargets)
        {
            // Several targets: the globs were written against one project's folder, and files would apply them to every
            // target of the run, leaving the others with nothing to mutate. Any include but "everything" (mutato's
            // default too) is left for the user to set; exclusions still map, by the rules below.
            includesDropped = patterns.Select(p => p.Replace('\\', '/').Trim())
                .Any(p => !p.StartsWith('!') && p is not ("**/*" or "**/*.cs" or "**" or "./**/*" or "./**/*.cs"));
            if (includesDropped)
            {
                dropped.Add(new("mutate", "its globs are relative to one project's folder, and init set up several "
                    + "targets, which files would scope alike — set files by hand"));
            }
            projectDir = "";
        }

        // The rooting prefix. The wrapper matches globs against absolute source paths, where a ".."
        // segment never appears, so a project outside the init root (init run from the tests dir:
        // ../../src/Foo) anchors on what is left after the parent hops — still the project's own
        // path segments, which is what pins the suffix. Nothing left (the project is an ancestor
        // of the init root) is the same as a project at the root: nothing to anchor on.
        var anchor = string.Join('/', projectDir!.TrimEnd('/').Split('/').SkipWhile(s => s == ".."));
        var mapped = new List<(string From, string To)>();
        var unmappable = new List<Dropped>();
        var excludes = new List<string>();
        var everything = false;
        var anyInclude = false;

        foreach (var raw in patterns)
        {
            var p = raw.Replace('\\', '/').Trim();
            var key = $"mutate \"{raw}\"";
            var exclude = p.StartsWith('!');
            if (exclude)
            {
                p = p[1..].TrimStart();
            }
            else if (includesDropped)
            {
                continue;
            }
            else
            {
                anyInclude = true;
            }

            if (p.StartsWith("./", StringComparison.Ordinal))
            {
                p = p[2..];
            }

            var (to, why) = MapGlob(p, projectDir, anchor, severalTargets);
            if (exclude)
            {
                if (to is not null)
                {
                    // Everything is a glob exclude-files can say as it is.
                    excludes.Add(to.Length == 0 ? p : to);
                }
                else
                {
                    dropped.Add(new(key, $"{why} — the run covers those files too"));
                }
            }
            else if (to is null)
            {
                unmappable.Add(new(key, why!));
            }
            else if (to.Length == 0)
            {
                everything = true;
            }
            else
            {
                mapped.Add((raw, to));
            }
        }

        if (excludes.Count > 0)
        {
            cfg.ExcludeFiles = [.. excludes];
            imported.Add($"exclude-files {string.Join(',', cfg.ExcludeFiles)} (from mutate's ! patterns)");
        }

        if (unmappable.Count > 0)
        {
            dropped.AddRange(unmappable);
            dropped.AddRange(
                mapped.Select(
                m => new Dropped(
                $"mutate \"{m.From}\"",
                "kept out with the unmappable patterns above — importing part of the list would mutate less than Stryker did")));
            return;
        }

        if (!anyInclude || everything || mapped.Count == 0)
        {
            // Everything (Stryker's default) is mutato's default too: nothing to write.
            return;
        }

        cfg.Files = [.. mapped.Select(m => m.To)];
        imported.Add($"files {string.Join(',', cfg.Files)} (from mutate)");
    }

    /// <summary>One mutate pattern, without its <c>!</c>, as a glob for files or exclude-files: empty for everything,
    /// or null with why it can't be mapped.</summary>
    static (string? To, string? Why) MapGlob(string p, string projectDir, string anchor, bool severalTargets)
    {
        if (SpanSuffix.IsMatch(p))
        {
            return (null, "{start..end} spans — mutato scopes whole files");
        }
        if (p.IndexOfAny(['{', '}', '[', ']', ',']) >= 0)
        {
            return (null, "brace/bracket glob syntax mutato's files can't express");
        }
        if (p is "**/*" or "**/*.cs" or "**")
        {
            return ("", null);
        }
        if (p.StartsWith('/') || Path.IsPathRooted(p))
        {
            return (null, "absolute path");
        }
        if (p.StartsWith("**/", StringComparison.Ordinal) && !p[3..].Contains("**", StringComparison.Ordinal))
        {
            return (p, null);
        }
        if (!p.Contains("**", StringComparison.Ordinal) && anchor.Length > 0)
        {
            return ($"{anchor}/{p}", null);
        }
        return (null, p.Contains("**", StringComparison.Ordinal)
            ? "a ** inside the path matches zero directories in Stryker but at least one in mutato's files"
            : severalTargets
                ? "its glob is relative to one project's folder, and init set up several targets"
                : projectDir.Length == 0
                    ? "the project sits at the init root, so mutato's suffix match can't anchor it"
                    : "the project directory is an ancestor of the init root, so mutato's suffix match can't anchor it");
    }

    /// <summary>Does <paramref name="pair"/> agree with the Stryker config's project / test-projects?
    /// Null when the config names neither. <paramref name="configDir"/> anchors test-projects.</summary>
    public static bool? Agrees(Mapping m, string configDir, ProjectDiscovery.Pair pair) =>
        Agrees(m, configDir, [pair.Project], [pair.TestsProject]);

    /// <summary>As the pair overload, for a run of several targets and suites: its project names one of
    /// <paramref name="targets"/>, and one of its test-projects is among <paramref name="suites"/>.</summary>
    public static bool? Agrees(
        Mapping m,
        string configDir,
        IReadOnlyList<string> targets,
        IReadOnlyList<string> suites) =>
        m.ProjectName is null && m.TestProjects.Count == 0
            ? null
            : (m.ProjectName is null || targets.Any(t => NameMatches(m.ProjectName, t)))
              && (m.TestProjects.Count == 0 || m.TestProjects.Any(
                  t => suites.Any(s => SamePath(Path.Combine(configDir, t), s))));

    /// <summary><paramref name="path"/>, relative to <paramref name="dir"/>, as a path relative to the root
    /// <paramref name="dir"/> is relative to: forward slashes, <c>.</c> and <c>..</c> segments folded in. A rooted path
    /// is kept as it is. A rooted <paramref name="dir"/> (the config on another drive or a UNC share, which a relative
    /// path can't reach) keeps its root, so the result stays rooted there.</summary>
    internal static string Rooted(string dir, string path)
    {
        var portable = path.Replace('\\', '/');
        if (Path.IsPathRooted(portable) || (portable.Length > 1 && portable[1] == ':'))
        {
            return portable;
        }

        var from = dir.Replace('\\', '/');
        var root = from.StartsWith("//", StringComparison.Ordinal) ? UncRoot(from)
            : from.Length > 1 && from[1] == ':' ? from[..2] + "/"
                : from.StartsWith('/') ? "/"
                    : "";
        var segments = new List<string>();
        foreach (var segment in ((from.Length > root.Length ? from[root.Length..] : "") + "/" + portable).Split(
            '/',
            StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }
            if (segment == ".." && segments.Count > 0 && segments[^1] != "..")
            {
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            // Nothing is above a root.
            if (segment == ".." && root.Length > 0)
            {
                continue;
            }
            segments.Add(segment);
        }
        return root + string.Join('/', segments);
    }

    // A UNC path's root is its server and share (//server/share/): nothing above the share is a directory.
    static string UncRoot(string path)
    {
        var parts = path[2..].Split('/', 3);
        return parts.Length >= 2 ? $"//{parts[0]}/{parts[1]}/" : $"//{parts[0]}/";
    }

    static bool NameMatches(string name, string project) =>
        string.Equals(
            Path.GetFileName(name.Replace('\\', '/')),
            Path.GetFileName(project),
            StringComparison.OrdinalIgnoreCase);

    static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a.Replace('\\', '/')), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
}
