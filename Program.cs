using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

return App.Run(args);

internal static partial class App
{
    private sealed record Entry(string Path, string Kind, string? Guid);
    private sealed record Finding(string Code, string Severity, string? Tree, string? BeforePath, string? AfterPath,
                                  string? BeforeGuid, string? AfterGuid, string[]? Paths = null);
    private sealed record Tree(SortedDictionary<string, Entry> Paths, Dictionary<string, Entry[]> Guids);
    private static readonly StringComparer Ordinal = StringComparer.Ordinal;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    [GeneratedRegex("^guid[ \t]*:[ \t]*([0-9a-fA-F]{32})[ \t]*(?:#.*)?$", RegexOptions.CultureInvariant)]
    private static partial Regex GuidLine();
    [GeneratedRegex("^guid(?:[ \t]*:|[ \t]*$)", RegexOptions.CultureInvariant)]
    private static partial Regex GuidField();

    internal static int Run(string[] args)
    {
        if (args.Length == 1 && args[0] is "--help" or "-h")
        {
            Console.WriteLine("Usage: unity-meta-drift [--json] [--allow-removed] [--] BASELINE_ASSETS CANDIDATE_ASSETS");
            return 0;
        }

        var useJson = false;
        var allowRemoved = false;
        var options = true;
        var roots = new List<string>(2);
        foreach (var arg in args)
        {
            if (options && arg == "--") options = false;
            else if (options && arg == "--json" && !useJson) useJson = true;
            else if (options && arg == "--allow-removed" && !allowRemoved) allowRemoved = true;
            else if (options && arg.StartsWith("-", StringComparison.Ordinal))
                return Error("Unknown or repeated option: " + Quote(arg));
            else roots.Add(arg);
        }
        if (roots.Count != 2) return Error("Pass two Assets directories. Use --help for usage.");

        try
        {
            var findings = new List<Finding>();
            var baseline = Scan(roots[0], "baseline", findings);
            var candidate = Scan(roots[1], "candidate", findings);
            Compare(baseline, candidate, allowRemoved, findings);
            var ordered = findings.OrderBy(f => f.Severity == "error" ? 0 : 1)
                                  .ThenBy(f => f.Code, Ordinal).ThenBy(f => f.Tree, Ordinal)
                                  .ThenBy(f => f.BeforePath, Ordinal).ThenBy(f => f.AfterPath, Ordinal)
                                  .ThenBy(f => f.BeforeGuid, Ordinal).ThenBy(f => f.AfterGuid, Ordinal).ToArray();
            var errors = ordered.Count(f => f.Severity == "error");
            if (useJson)
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    baselineEntries = baseline.Paths.Count,
                    candidateEntries = candidate.Paths.Count,
                    errors,
                    findings = ordered
                }, JsonOptions));
            else
            {
                Console.WriteLine($"Baseline: {baseline.Paths.Count}  Candidate: {candidate.Paths.Count}  Errors: {errors}");
                foreach (var f in ordered)
                {
                    var parts = new List<string>();
                    if (f.Tree is not null) parts.Add(f.Tree);
                    if (f.BeforePath is not null) parts.Add(Quote(f.BeforePath));
                    if (f.AfterPath is not null && f.AfterPath != f.BeforePath) parts.Add(Quote(f.AfterPath));
                    if (f.BeforeGuid is not null) parts.Add(f.BeforeGuid);
                    if (f.AfterGuid is not null && f.AfterGuid != f.BeforeGuid) parts.Add(f.AfterGuid);
                    if (f.Paths is not null) parts.Add(string.Join(", ", f.Paths.Select(Quote)));
                    Console.WriteLine($"{f.Severity.ToUpperInvariant()} {f.Code}: {string.Join(" | ", parts)}");
                }
            }
            return errors == 0 ? 0 : 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                  or System.Security.SecurityException or NotSupportedException)
        {
            return Error(ex.Message);
        }
    }

    private static Tree Scan(string input, string side, List<Finding> findings)
    {
        var root = Path.GetFullPath(input);
        var rootInfo = new DirectoryInfo(root);
        if (!rootInfo.Exists || rootInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new DirectoryNotFoundException($"{side} root must be an existing, non-link directory.");
        var pending = new Stack<DirectoryInfo>();
        pending.Push(rootInfo);
        var assets = new SortedDictionary<string, string>(Ordinal);
        var metas = new SortedDictionary<string, List<FileInfo>>(Ordinal);

        string Rel(FileSystemInfo fs) => Path.GetRelativePath(root, fs.FullName)
                                             .Replace(Path.DirectorySeparatorChar, '/');
        while (pending.TryPop(out var dir))
        {
            foreach (var fs in dir.EnumerateFileSystemInfos())
            {
                if (fs.Name.StartsWith('.') || fs.Name.EndsWith('~') ||
                    fs.Name.Equals("CVS", StringComparison.OrdinalIgnoreCase))
                    continue;
                var rel = Rel(fs);
                if (fs.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException($"{side}: cannot scan link or reparse point {Quote(rel)}.");
                if (fs is DirectoryInfo folder)
                {
                    assets.Add(rel, "folder");
                    pending.Push(folder);
                }
                else if (fs is FileInfo file && rel.EndsWith(".meta", StringComparison.OrdinalIgnoreCase))
                {
                    var key = rel[..^5];
                    if (!metas.TryGetValue(key, out var files)) metas[key] = files = [];
                    files.Add(file);
                }
                else assets.Add(rel, "file");
            }
        }

        foreach (var names in assets.Keys.GroupBy(p => p, StringComparer.OrdinalIgnoreCase))
        {
            var items = names.ToArray();
            if (items.Length > 1)
                findings.Add(new("case-collision", "error", side, items[0], null, null, null, items));
        }

        var entries = new SortedDictionary<string, Entry>(Ordinal);
        foreach (var (path, kind) in assets)
        {
            string? guid = null;
            if (!metas.TryGetValue(path, out var files)) Add("missing-meta", path);
            else if (files.Count != 1) Add("ambiguous-meta", path, files.Select(Rel).Order(Ordinal).ToArray());
            else if ((guid = ParseGuid(files[0])) is null) Add("invalid-guid", path);
            entries.Add(path, new(path, kind, guid));
        }

        foreach (var (path, files) in metas)
            if (!assets.ContainsKey(path)) Add("orphan-meta", path, files.Select(Rel).Order(Ordinal).ToArray());

        var groups = entries.Values.Where(e => e.Guid is not null)
                            .GroupBy(e => e.Guid!, Ordinal)
                            .ToDictionary(g => g.Key, g => g.ToArray(), Ordinal);
        foreach (var (guid, matching) in groups)
            if (matching.Length > 1)
                findings.Add(new("duplicate-guid", "error", side, matching[0].Path, null, guid, null,
                                 matching.Select(e => e.Path).ToArray()));
        return new(entries, groups);

        void Add(string code, string path, string[]? paths = null) =>
            findings.Add(new(code, "error", side, path, null, null, null, paths));
    }

    private static string? ParseGuid(FileInfo file)
    {
        if (file.Length > 32 * 1024 * 1024)
            throw new IOException("A .meta file exceeds the supported 32 MiB limit.");
        using var reader = new StreamReader(file.FullName, new UTF8Encoding(false, true), true);
        string? guid = null;
        try
        {
            while (reader.ReadLine() is { } line)
            {
                if (!GuidField().IsMatch(line)) continue;
                var match = GuidLine().Match(line);
                if (guid is not null || !match.Success) return null;
                guid = match.Groups[1].Value.ToLowerInvariant();
                if (guid.All(c => c == '0')) return null;
            }
        }
        catch (DecoderFallbackException) { return null; }
        return guid;
    }

    private static void Compare(Tree old, Tree newer, bool allowRemoved, List<Finding> findings)
    {
        foreach (var (path, before) in old.Paths)
        {
            if (!newer.Paths.TryGetValue(path, out var after)) continue;
            if (before.Kind != after.Kind)
                Add("kind-changed", "error", before, after);
            if (before.Guid is not null && after.Guid is not null && before.Guid != after.Guid)
                Add("guid-changed", "error", before, after);
        }

        foreach (var (guid, before) in old.Guids)
        {
            if (before.Length != 1) continue;
            if (!newer.Guids.TryGetValue(guid, out var after))
            {
                // A stable path with missing/invalid metadata already has its own actionable finding.
                if (!newer.Paths.ContainsKey(before[0].Path))
                    Add("identity-removed", allowRemoved ? "info" : "error", before[0], null);
            }
            else if (after.Length == 1 && before[0].Path != after[0].Path)
            {
                if (before[0].Kind != after[0].Kind)
                    Add("kind-changed", "error", before[0], after[0]);
                else
                    Add("guid-moved", "info", before[0], after[0]);
            }
        }

        foreach (var (guid, after) in newer.Guids)
            if (after.Length == 1 && !old.Guids.ContainsKey(guid) && !old.Paths.ContainsKey(after[0].Path))
                Add("identity-added", "info", null, after[0]);

        void Add(string code, string severity, Entry? before, Entry? after) =>
            findings.Add(new(code, severity, null, before?.Path, after?.Path, before?.Guid, after?.Guid));
    }

    private static string Quote(string s) => JsonSerializer.Serialize(s);

    private static int Error(string message)
    {
        Console.Error.WriteLine("unity-meta-drift: " + message);
        return 2;
    }
}
