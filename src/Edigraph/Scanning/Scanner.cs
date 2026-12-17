namespace Edigraph.Scanning;

/// <summary>Builds a <see cref="Snapshot"/> from the repositories, the lib tags and the published .nuspec files.</summary>
public sealed class Scanner(EdigraphOptions options, CompositeRepoSource repos, NuGetMetadata nuget)
{
    public async Task<Snapshot> ScanAsync(IProgress<(int Done, int Total, string Message)>? progress, CancellationToken ct)
    {
        var warnings = new List<string>();
        var snapshot = new Snapshot { GeneratedAt = DateTimeOffset.UtcNow };
        var byId = options.Packages.ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        var total = options.Services.Count + options.Packages.Count(p => p.Repo is not null) + 1;
        var done = 0;
        void Step(string message) => progress?.Report((Interlocked.Increment(ref done), total, message));

        using var gate = new SemaphoreSlim(Math.Max(1, options.MaxParallelRepos));

        // 1. services, every branch
        var serviceTasks = options.Services.Select(async Task<(ServiceDef svc, Dictionary<string, ServiceState> states)> (svc) =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var states = await ScanServiceAsync(svc, byId, warnings, ct);
                Step($"{svc.Title} read");
                return (svc, states);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (warnings) warnings.Add($"{svc.Title}: {ex.Message}");
                Step($"{svc.Title} failed");
                return (svc, new Dictionary<string, ServiceState>());
            }
            finally { gate.Release(); }
        }).ToList();
        var scanned = await Task.WhenAll(serviceTasks);

        foreach (var branch in options.Branches)
            snapshot.Views[branch] = scanned.Where(s => s.states.ContainsKey(branch)).Select(s => s.states[branch]).ToList();

        // 2. latest version of every package = its highest stable tag
        var latestTasks = options.Packages.Where(p => p.Repo is not null).Select(async pkg =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var repo = new RepoRef(pkg.Project ?? "", pkg.Repo!);
                var source = await repos.OpenAsync(repo, m => { lock (warnings) warnings.Add(m); }, ct);
                var latest = Versions.Latest(await source.ListTagsAsync(repo, ct));
                if (latest is null) lock (warnings) warnings.Add($"{pkg.Title}: no version tag in {pkg.Repo}");
                Step($"{pkg.Title} latest tag");
                return (pkg.Key, latest);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lock (warnings) warnings.Add($"{pkg.Title}: latest version unknown ({ex.Message})");
                Step($"{pkg.Title} latest tag failed");
                return (pkg.Key, (string?)null);
            }
            finally { gate.Release(); }
        });
        foreach (var (key, latest) in await Task.WhenAll(latestTasks)) if (latest is not null) snapshot.Latest[key] = latest;

        // 3. what each used package version depends on (only tracked packages), followed transitively
        var tracked = byId.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var idOf = options.Packages.ToDictionary(p => p.Key, p => p.Id);
        var keyOf = options.Packages.ToDictionary(p => p.Id, p => p.Key, StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Key, string Ver)>(snapshot.Views.Values.SelectMany(v => v).SelectMany(s => s.Refs).Select(r => (r.Pkg, r.Ver)).Distinct());
        while (queue.Count > 0)
        {
            var (key, ver) = queue.Dequeue();
            var id = $"{key}@{ver}";
            if (snapshot.Deps.ContainsKey(id)) continue;
            try
            {
                var deps = await nuget.DependenciesAsync(idOf[key], ver, tracked, ct);
                snapshot.Deps[id] = deps.Select(d => new[] { keyOf[d.Id], d.Version }).ToList();
                foreach (var d in deps) queue.Enqueue((keyOf[d.Id], d.Version));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                snapshot.Deps[id] = [];
                warnings.Add($"{idOf[key]} {ver}: dependencies unknown ({ex.Message})");
            }
        }
        Step("Package dependencies read");

        snapshot.Warnings = warnings.Distinct().Order().ToList();
        return snapshot;
    }

    private async Task<Dictionary<string, ServiceState>> ScanServiceAsync(ServiceDef svc, Dictionary<string, PackageDef> byId, List<string> warnings, CancellationToken ct)
    {
        var repo = new RepoRef(svc.Project, svc.Repo);
        var source = await repos.OpenAsync(repo, m => { lock (warnings) warnings.Add(m); }, ct);
        var result = new Dictionary<string, ServiceState>();
        var cache = new Dictionary<string, ServiceState?>(); // branch actually read → state

        foreach (var wanted in options.Branches)
        {
            var read = wanted;
            var label = wanted;
            var commit = await source.GetCommitAsync(repo, read, ct);
            if (commit is null && wanted != options.FallbackBranch)
            {
                read = options.FallbackBranch;
                label = $"{read} (no {wanted})";
                commit = await source.GetCommitAsync(repo, read, ct);
            }
            if (commit is null) { lock (warnings) warnings.Add($"{svc.Title}: neither {wanted} nor {read} exists"); continue; }

            if (!cache.TryGetValue(read, out var state) || state is null)
            {
                state = await ReadBranchAsync(svc, repo, source, read, commit, byId, warnings, ct);
                cache[read] = state;
            }
            result[wanted] = new ServiceState
            {
                Key = svc.Key, Title = svc.Title, Repo = svc.Repo, Branch = label, Commit = commit,
                Source = source.Name, Refs = state.Refs,
            };
        }
        return result;
    }

    private static async Task<ServiceState> ReadBranchAsync(ServiceDef svc, RepoRef repo, IRepoSource source, string branch, string commit,
        Dictionary<string, PackageDef> byId, List<string> warnings, CancellationToken ct)
    {
        var paths = (await source.ListFilesAsync(repo, branch, ct)).Where(p => ProjectFiles.IsProject(p) || ProjectFiles.IsBuildProps(p)).ToList();
        var files = new Dictionary<string, string>();
        foreach (var p in paths)
            if (await source.ReadFileAsync(repo, branch, p, ct) is { } text) files[p] = text;

        var refs = new Dictionary<string, PackageRef>();
        foreach (var found in ProjectFiles.FindReferences(files).Where(f => byId.ContainsKey(f.Id)))
        {
            var pkg = byId[found.Id];
            var version = Versions.Extract(found.Version);
            if (version is null)
            {
                lock (warnings) warnings.Add($"{svc.Title} / {found.Project}: version of {found.Id} cannot be resolved ('{found.Version}')");
                continue;
            }
            if (!refs.TryGetValue(pkg.Key, out var existing)) refs[pkg.Key] = new PackageRef { Pkg = pkg.Key, Ver = version, Projects = [found.Project] };
            else if (existing.Ver == version) { if (!existing.Projects.Contains(found.Project)) existing.Projects.Add(found.Project); }
            else
            {
                // two versions of one package in one repository: show the highest, tell the user
                var higher = Versions.Compare(version, existing.Ver) > 0;
                lock (warnings) warnings.Add($"{svc.Title}: {pkg.Title} is {existing.Ver} and {version} in different projects; showing {(higher ? version : existing.Ver)}");
                if (higher) refs[pkg.Key] = new PackageRef { Pkg = pkg.Key, Ver = version, Projects = [found.Project] };
            }
        }
        return new ServiceState { Key = svc.Key, Title = svc.Title, Repo = svc.Repo, Branch = branch, Commit = commit, Source = source.Name, Refs = refs.Values.OrderBy(r => r.Pkg).ToList() };
    }
}

/// <summary>Human-readable list of what changed between two snapshots.</summary>
public static class SnapshotDiff
{
    public static List<string> Describe(Snapshot? before, Snapshot after, IReadOnlyDictionary<string, string> titleOf)
    {
        var changes = new List<string>();
        if (before is null) return changes;
        foreach (var (pkg, ver) in after.Latest)
            if (before.Latest.TryGetValue(pkg, out var old) && old != ver) changes.Add($"New latest {titleOf.GetValueOrDefault(pkg, pkg)}: {old} → {ver}");
        foreach (var (branch, services) in after.Views)
        {
            var old = before.Views.GetValueOrDefault(branch)?.ToDictionary(s => s.Key) ?? [];
            foreach (var s in services)
            {
                if (!old.TryGetValue(s.Key, out var o)) { changes.Add($"{s.Title} ({branch}): added"); continue; }
                foreach (var r in s.Refs)
                {
                    var was = o.Refs.FirstOrDefault(x => x.Pkg == r.Pkg);
                    if (was is null) changes.Add($"{s.Title} ({branch}): now uses {titleOf.GetValueOrDefault(r.Pkg, r.Pkg)} {r.Ver}");
                    else if (was.Ver != r.Ver) changes.Add($"{s.Title} ({branch}): {titleOf.GetValueOrDefault(r.Pkg, r.Pkg)} {was.Ver} → {r.Ver}");
                }
                foreach (var gone in o.Refs.Where(x => s.Refs.All(r => r.Pkg != x.Pkg)))
                    changes.Add($"{s.Title} ({branch}): no longer uses {titleOf.GetValueOrDefault(gone.Pkg, gone.Pkg)}");
                if (o.Commit != s.Commit && !changes.Any(c => c.StartsWith($"{s.Title} ({branch})")))
                    changes.Add($"{s.Title} ({branch}): new commit {o.Commit} → {s.Commit}, same packages");
            }
        }
        return changes;
    }
}
