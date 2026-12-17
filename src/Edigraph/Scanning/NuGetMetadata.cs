using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Edigraph.Scanning;

/// <summary>Versions: parsing and ordering.</summary>
public static partial class Versions
{
    [GeneratedRegex(@"\d+(\.\d+){1,3}(-[0-9A-Za-z.\-]+)?")]
    private static partial Regex Number();

    /// <summary>First plain version inside "6.1.1", "[6.1.1]", "[6.1.1, )" or "v6.1.1"; null when none (e.g. "6.*").</summary>
    public static string? Extract(string? text)
    {
        if (text is null || text.Contains('*') || text.Contains("$(")) return null;
        var m = Number().Match(text);
        return m.Success ? m.Value : null;
    }

    public static bool IsStable(string v) => !v.Contains('-');

    /// <summary>Compares major.minor.patch numerically; a release is newer than its own prerelease.</summary>
    public static int Compare(string a, string b)
    {
        var (na, pa) = Split(a);
        var (nb, pb) = Split(b);
        for (var i = 0; i < Math.Max(na.Length, nb.Length); i++)
        {
            var x = i < na.Length ? na[i] : 0;
            var y = i < nb.Length ? nb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        if (pa == pb) return 0;
        if (pa.Length == 0) return 1;
        if (pb.Length == 0) return -1;
        return ComparePre(pa, pb);
    }

    private static (int[] Parts, string Pre) Split(string v)
    {
        var dash = v.IndexOf('-');
        var core = dash < 0 ? v : v[..dash];
        return (core.Split('.').Select(s => int.TryParse(s, out var n) ? n : 0).ToArray(), dash < 0 ? "" : v[(dash + 1)..]);
    }

    private static int ComparePre(string a, string b)
    {
        var xa = a.Split('.');
        var xb = b.Split('.');
        for (var i = 0; i < Math.Min(xa.Length, xb.Length); i++)
        {
            var c = int.TryParse(xa[i], out var ia) && int.TryParse(xb[i], out var ib) ? ia.CompareTo(ib) : string.CompareOrdinal(xa[i], xb[i]);
            if (c != 0) return c;
        }
        return xa.Length.CompareTo(xb.Length);
    }

    /// <summary>Highest stable tag (a leading "v" is ignored); falls back to the highest prerelease when there is no stable tag.</summary>
    public static string? Latest(IEnumerable<string> tags)
    {
        var versions = tags.Select(t => t.TrimStart('v', 'V')).Where(t => Number().Match(t) is { Success: true, Index: 0 } m && m.Length == t.Length).ToList();
        var stable = versions.Where(IsStable).ToList();
        var pool = stable.Count > 0 ? stable : versions;
        return pool.Count == 0 ? null : pool.Aggregate((best, v) => Compare(v, best) > 0 ? v : best);
    }
}

/// <summary>Reads the dependencies of a published package version from its .nuspec: local package cache first, then the NuGet feeds.</summary>
public sealed class NuGetMetadata(HttpClient http, AzureDevOpsToken token, IReadOnlyList<string> feeds, string? packageCache = null)
{
    private readonly string _cache = packageCache
        ?? Environment.GetEnvironmentVariable("NUGET_PACKAGES")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
    private readonly Dictionary<string, Task<IReadOnlyList<(string Id, string Version)>>> _memo = [];
    private readonly Dictionary<string, Task<string?>> _baseAddress = [];
    private readonly object _lock = new();

    /// <summary>Dependencies of <paramref name="id"/> <paramref name="version"/> restricted to ids in <paramref name="tracked"/>.</summary>
    public async Task<IReadOnlyList<(string Id, string Version)>> DependenciesAsync(string id, string version, ISet<string> tracked, CancellationToken ct)
    {
        Task<IReadOnlyList<(string Id, string Version)>> task;
        lock (_lock) task = _memo.TryGetValue(id + "@" + version, out var t) ? t : _memo[id + "@" + version] = LoadAsync(id, version, ct);
        var all = await task;
        return all.Where(d => tracked.Contains(d.Id)).ToList();
    }

    private async Task<IReadOnlyList<(string Id, string Version)>> LoadAsync(string id, string version, CancellationToken ct)
    {
        var lower = id.ToLowerInvariant();
        var local = Path.Combine(_cache, lower, version.ToLowerInvariant(), lower + ".nuspec");
        var xml = File.Exists(local) ? await File.ReadAllTextAsync(local, ct) : await FromFeedsAsync(lower, version.ToLowerInvariant(), ct);
        return xml is null ? throw new InvalidOperationException($"Cannot find {id} {version} in the package cache or the NuGet feeds") : ParseNuspec(xml);
    }

    /// <summary>Dependencies of the newest target-framework group (or the flat list for old packages).</summary>
    public static IReadOnlyList<(string Id, string Version)> ParseNuspec(string xml)
    {
        var doc = XDocument.Parse(xml.TrimStart('﻿'));
        var groups = doc.Descendants().Where(e => e.Name.LocalName == "group" && e.Parent?.Name.LocalName == "dependencies").ToList();
        IEnumerable<XElement> deps;
        if (groups.Count == 0) deps = doc.Descendants().Where(e => e.Name.LocalName == "dependency");
        else
        {
            var newest = groups.OrderByDescending(g => NetRank((string?)g.Attribute("targetFramework"))).First();
            deps = newest.Elements().Where(e => e.Name.LocalName == "dependency");
        }
        return deps.Select(d => (Id: (string?)d.Attribute("id") ?? "", Version: Versions.Extract((string?)d.Attribute("version")) ?? ""))
                   .Where(d => d.Id.Length > 0 && d.Version.Length > 0).ToList();
    }

    private static double NetRank(string? tfm)
    {
        var m = Regex.Match(tfm ?? "", @"net(?:coreapp)?(\d+(?:\.\d+)?)");
        return m.Success ? double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : 0;
    }

    private async Task<string?> FromFeedsAsync(string lowerId, string lowerVersion, CancellationToken ct)
    {
        foreach (var feed in feeds)
        {
            try
            {
                var baseUrl = await BaseAddressAsync(feed, ct);
                if (baseUrl is null) continue;
                using var req = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}{lowerId}/{lowerVersion}/{lowerId}.nuspec");
                req.Headers.Authorization = await AuthFor(feed, ct);
                using var res = await http.SendAsync(req, ct);
                if (res.IsSuccessStatusCode) return await res.Content.ReadAsStringAsync(ct);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException) { /* try the next feed */ }
        }
        return null;
    }

    private Task<string?> BaseAddressAsync(string feed, CancellationToken ct)
    {
        lock (_lock) return _baseAddress.TryGetValue(feed, out var t) ? t : _baseAddress[feed] = ReadBaseAddressAsync(feed, ct);
    }

    private async Task<string?> ReadBaseAddressAsync(string feed, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, feed);
        req.Headers.Authorization = await AuthFor(feed, ct);
        using var res = await http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return null;
        var json = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        foreach (var r in json.RootElement.GetProperty("resources").EnumerateArray())
        {
            var type = r.GetProperty("@type").GetString() ?? "";
            if (type.StartsWith("PackageBaseAddress/3.0.0", StringComparison.Ordinal)) return r.GetProperty("@id").GetString();
        }
        return null;
    }

    private async Task<AuthenticationHeaderValue?> AuthFor(string feed, CancellationToken ct)
        => new Uri(feed).Host.EndsWith("dev.azure.com", StringComparison.OrdinalIgnoreCase) ? await token.GetAsync(ct) : null;
}
