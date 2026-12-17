using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Edigraph.Scanning;

/// <summary>One package reference found in a project file, with its version resolved.</summary>
public sealed record FoundReference(string Id, string? Version, string Project);

/// <summary>
/// Reads PackageReference items from .csproj files and resolves versions that live in
/// Directory.Packages.props (central package management) or in MSBuild properties.
/// </summary>
public static partial class ProjectFiles
{
    public static bool IsProject(string path) => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase);

    public static bool IsBuildProps(string path)
    {
        var name = Path.GetFileName(path);
        return name.Equals("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Directory.Build.props", StringComparison.OrdinalIgnoreCase);
    }

    /// <param name="files">path → content for every csproj and Directory.*.props of one branch.</param>
    public static IReadOnlyList<FoundReference> FindReferences(IReadOnlyDictionary<string, string> files)
    {
        var docs = files.ToDictionary(f => f.Key, f => Load(f.Value));
        var result = new List<FoundReference>();

        foreach (var (path, doc) in docs.Where(d => IsProject(d.Key)))
        {
            if (doc is null) continue;
            var props = PropertiesFor(path, docs);
            var central = CentralVersionsFor(path, docs, props);
            var project = Path.GetFileNameWithoutExtension(path);

            foreach (var el in doc.Descendants().Where(e => e.Name.LocalName == "PackageReference"))
            {
                var id = (string?)el.Attribute("Include");
                if (string.IsNullOrWhiteSpace(id)) continue;
                var version = (string?)el.Attribute("VersionOverride") ?? (string?)el.Element(Ns(el, "VersionOverride"))
                              ?? (string?)el.Attribute("Version") ?? (string?)el.Element(Ns(el, "Version"));
                version ??= central.GetValueOrDefault(id);
                result.Add(new FoundReference(id, version is null ? null : Expand(version, props), project));
            }
        }
        return result;
    }

    private static XName Ns(XElement el, string local) => el.Name.Namespace + local;

    private static XDocument? Load(string text)
    {
        try { return XDocument.Parse(text.TrimStart('﻿')); }
        catch (System.Xml.XmlException) { return null; }
    }

    /// <summary>MSBuild properties visible to a project: Directory.Build.props above it, then its own PropertyGroups.</summary>
    private static Dictionary<string, string> PropertiesFor(string projectPath, Dictionary<string, XDocument?> docs)
    {
        var props = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (p, d) in docs.Where(x => x.Key.EndsWith("Directory.Build.props", StringComparison.OrdinalIgnoreCase) && IsAncestor(x.Key, projectPath)).OrderBy(x => x.Key.Length))
            Collect(d, props);
        foreach (var (p, d) in docs.Where(x => x.Key.EndsWith("Directory.Packages.props", StringComparison.OrdinalIgnoreCase) && IsAncestor(x.Key, projectPath)).OrderBy(x => x.Key.Length))
            Collect(d, props);
        Collect(docs[projectPath], props);
        return props;
    }

    private static void Collect(XDocument? doc, Dictionary<string, string> props)
    {
        if (doc is null) return;
        foreach (var g in doc.Descendants().Where(e => e.Name.LocalName == "PropertyGroup"))
            foreach (var e in g.Elements()) props[e.Name.LocalName] = e.Value.Trim();
    }

    /// <summary>PackageVersion items of the nearest Directory.Packages.props above the project.</summary>
    private static Dictionary<string, string> CentralVersionsFor(string projectPath, Dictionary<string, XDocument?> docs, Dictionary<string, string> props)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var nearest = docs.Where(x => x.Key.EndsWith("Directory.Packages.props", StringComparison.OrdinalIgnoreCase) && IsAncestor(x.Key, projectPath))
                          .OrderByDescending(x => x.Key.Length).FirstOrDefault();
        if (nearest.Value is null) return map;
        foreach (var el in nearest.Value.Descendants().Where(e => e.Name.LocalName == "PackageVersion"))
        {
            var id = (string?)el.Attribute("Include");
            var version = (string?)el.Attribute("Version") ?? (string?)el.Element(Ns(el, "Version"));
            if (id is not null && version is not null) map[id] = Expand(version, props);
        }
        return map;
    }

    private static bool IsAncestor(string propsPath, string projectPath)
    {
        var dir = Path.GetDirectoryName(propsPath)?.Replace('\\', '/') ?? "";
        var proj = projectPath.Replace('\\', '/');
        return dir.Length == 0 || proj.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Replaces $(Name) with the property value when known.</summary>
    public static string Expand(string value, IReadOnlyDictionary<string, string> props)
        => PropertyRef().Replace(value.Trim(), m => props.TryGetValue(m.Groups[1].Value, out var v) ? v : m.Value);

    [GeneratedRegex(@"\$\(([^)]+)\)")]
    private static partial Regex PropertyRef();
}
