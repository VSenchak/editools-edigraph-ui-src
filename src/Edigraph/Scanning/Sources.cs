using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace Edigraph.Scanning;

/// <summary>Reads the git state of a repository (commit, files, file content, tags) from one place.</summary>
public interface IRepoSource
{
    string Name { get; }
    /// <summary>Makes the source current (git fetch). Throws when the repository is not available from this source.</summary>
    Task PrepareAsync(RepoRef repo, CancellationToken ct);
    Task<string?> GetCommitAsync(RepoRef repo, string branch, CancellationToken ct);
    Task<IReadOnlyList<string>> ListFilesAsync(RepoRef repo, string branch, CancellationToken ct);
    Task<string?> ReadFileAsync(RepoRef repo, string branch, string path, CancellationToken ct);
    Task<IReadOnlyList<string>> ListTagsAsync(RepoRef repo, CancellationToken ct);
}

/// <summary>Local clone, driven by the git CLI (uses the credentials already configured for git).</summary>
public sealed class GitCliSource(string reposRoot) : IRepoSource
{
    public string Name => "git";

    private string Dir(RepoRef r) => Path.Combine(reposRoot, r.Name);

    public async Task PrepareAsync(RepoRef repo, CancellationToken ct)
    {
        if (!Directory.Exists(Path.Combine(Dir(repo), ".git"))) throw new DirectoryNotFoundException($"No clone of {repo.Name} in {reposRoot}");
        // Azure DevOps resets connections now and then: retry a few times.
        for (var attempt = 1; ; attempt++)
        {
            var (code, _, err) = await RunAsync(Dir(repo), ct, "fetch", "origin", "--tags", "--prune", "--force", "-q");
            if (code == 0) return;
            if (attempt == 4) throw new InvalidOperationException($"git fetch failed for {repo.Name}: {err.Trim()}");
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt), ct);
        }
    }

    public async Task<string?> GetCommitAsync(RepoRef repo, string branch, CancellationToken ct)
    {
        var (code, output, _) = await RunAsync(Dir(repo), ct, "rev-parse", "--short=7", "--verify", "-q", $"origin/{branch}");
        return code == 0 ? output.Trim() : null;
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(RepoRef repo, string branch, CancellationToken ct)
    {
        var (code, output, err) = await RunAsync(Dir(repo), ct, "ls-tree", "-r", "--name-only", $"origin/{branch}");
        if (code != 0) throw new InvalidOperationException($"git ls-tree failed for {repo.Name}/{branch}: {err.Trim()}");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    public async Task<string?> ReadFileAsync(RepoRef repo, string branch, string path, CancellationToken ct)
    {
        var (code, output, _) = await RunAsync(Dir(repo), ct, "show", $"origin/{branch}:{path}");
        return code == 0 ? output : null;
    }

    public async Task<IReadOnlyList<string>> ListTagsAsync(RepoRef repo, CancellationToken ct)
    {
        var (code, output, err) = await RunAsync(Dir(repo), ct, "tag", "--list");
        if (code != 0) throw new InvalidOperationException($"git tag failed for {repo.Name}: {err.Trim()}");
        return output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string workDir, CancellationToken ct, params string[] args)
    {
        var psi = new ProcessStartInfo("git")
        {
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Cannot start git");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        await p.WaitForExitAsync(ct);
        return (p.ExitCode, (await stdout).TrimStart('﻿'), await stderr);
    }
}

/// <summary>Azure DevOps Git REST API. Works without a clone. Token: EDIGRAPH_AZDO_PAT, otherwise the signed-in Azure CLI.</summary>
public sealed class AzureDevOpsSource(HttpClient http, string organization, AzureDevOpsToken token) : IRepoSource
{
    public string Name => "azuredevops";

    private string Api(RepoRef r) => $"https://dev.azure.com/{organization}/{Uri.EscapeDataString(r.Project)}/_apis/git/repositories/{Uri.EscapeDataString(r.Name)}";
    private static string Version(string branch) => $"versionDescriptor.version={Uri.EscapeDataString(branch)}&versionDescriptor.versionType=branch";

    public async Task PrepareAsync(RepoRef repo, CancellationToken ct)
        => _ = await GetStringAsync($"{Api(repo)}?api-version=7.1", ct) ?? throw new InvalidOperationException($"{repo.Name} not found in project {repo.Project}");

    public async Task<string?> GetCommitAsync(RepoRef repo, string branch, CancellationToken ct)
    {
        var json = await GetStringAsync($"{Api(repo)}/refs?filter=heads/{Uri.EscapeDataString(branch)}&api-version=7.1", ct);
        if (json is null) return null;
        foreach (var item in JsonDocument.Parse(json).RootElement.GetProperty("value").EnumerateArray())
            if (item.GetProperty("name").GetString() == $"refs/heads/{branch}")
                return item.GetProperty("objectId").GetString()![..7];
        return null;
    }

    public async Task<IReadOnlyList<string>> ListFilesAsync(RepoRef repo, string branch, CancellationToken ct)
    {
        var json = await GetStringAsync($"{Api(repo)}/items?scopePath=/&recursionLevel=Full&{Version(branch)}&api-version=7.1", ct)
                   ?? throw new InvalidOperationException($"Cannot list {repo.Name}/{branch}");
        return JsonDocument.Parse(json).RootElement.GetProperty("value").EnumerateArray()
            .Where(i => !(i.TryGetProperty("isFolder", out var f) && f.GetBoolean()))
            .Select(i => i.GetProperty("path").GetString()!.TrimStart('/'))
            .ToList();
    }

    public Task<string?> ReadFileAsync(RepoRef repo, string branch, string path, CancellationToken ct)
        => GetStringAsync($"{Api(repo)}/items?path={Uri.EscapeDataString("/" + path)}&{Version(branch)}&$format=text&api-version=7.1", ct);

    public async Task<IReadOnlyList<string>> ListTagsAsync(RepoRef repo, CancellationToken ct)
    {
        var json = await GetStringAsync($"{Api(repo)}/refs?filter=tags/&api-version=7.1", ct) ?? throw new InvalidOperationException($"Cannot list tags of {repo.Name}");
        return JsonDocument.Parse(json).RootElement.GetProperty("value").EnumerateArray()
            .Select(i => i.GetProperty("name").GetString()!["refs/tags/".Length..]).ToList();
    }

    private async Task<string?> GetStringAsync(string url, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = await token.GetAsync(ct);
        using var res = await http.SendAsync(req, ct);
        if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsStringAsync(ct);
    }
}

/// <summary>Authorization header for Azure DevOps: a PAT from the environment, or an Entra token from the Azure CLI.</summary>
public sealed class AzureDevOpsToken
{
    private const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AuthenticationHeaderValue? _cached;
    private DateTimeOffset _expires;

    public async Task<AuthenticationHeaderValue> GetAsync(CancellationToken ct)
    {
        var pat = Environment.GetEnvironmentVariable("EDIGRAPH_AZDO_PAT");
        if (!string.IsNullOrWhiteSpace(pat))
            return new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes(":" + pat)));

        await _gate.WaitAsync(ct);
        try
        {
            if (_cached is not null && DateTimeOffset.UtcNow < _expires) return _cached;
            // az is a .cmd script on Windows, so it has to be started through the command interpreter.
            var psi = OperatingSystem.IsWindows() ? new ProcessStartInfo("cmd.exe") : new ProcessStartInfo("az");
            psi.RedirectStandardOutput = true; psi.RedirectStandardError = true; psi.UseShellExecute = false; psi.CreateNoWindow = true;
            var azArgs = new[] { "account", "get-access-token", "--resource", AzureDevOpsResource, "--query", "accessToken", "-o", "tsv" };
            if (OperatingSystem.IsWindows()) { psi.ArgumentList.Add("/c"); psi.ArgumentList.Add("az"); }
            foreach (var a in azArgs) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi) ?? throw new InvalidOperationException("Cannot start the Azure CLI");
            var output = await p.StandardOutput.ReadToEndAsync(ct);
            var error = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
                throw new InvalidOperationException("No Azure DevOps credentials: set EDIGRAPH_AZDO_PAT or run 'az login'. " + error.Trim());
            _cached = new AuthenticationHeaderValue("Bearer", output.Trim());
            _expires = DateTimeOffset.UtcNow.AddMinutes(45);
            return _cached;
        }
        finally { _gate.Release(); }
    }
}

/// <summary>
/// Picks, per repository, the first configured source that can be prepared (local clone fetched, or REST reachable).
/// That source then answers every question about the repository, so a snapshot never mixes two sources for one repo.
/// </summary>
public sealed class CompositeRepoSource(IReadOnlyList<IRepoSource> sources)
{
    public async Task<IRepoSource> OpenAsync(RepoRef repo, Action<string> warn, CancellationToken ct)
    {
        var errors = new List<string>();
        foreach (var s in sources)
        {
            try
            {
                await s.PrepareAsync(repo, ct);
                if (errors.Count > 0) warn($"{repo.Name}: served by {s.Name} ({errors[0]})");
                return s;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { errors.Add($"{s.Name}: {ex.Message}"); }
        }
        throw new InvalidOperationException($"{repo.Name} is unavailable from every source ({string.Join("; ", errors)})");
    }
}
