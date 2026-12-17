namespace Edigraph.Scanning;

/// <summary>A git repository on Azure DevOps (project + name).</summary>
public sealed record RepoRef(string Project, string Name);

public sealed class EdigraphOptions
{
    public const string Section = "Edigraph";

    /// <summary>Folder that holds the local clones. Environment variables such as %USERPROFILE% are expanded.</summary>
    public string ReposRoot { get; set; } = "%USERPROFILE%\\source\\repos";

    /// <summary>Where snapshot.json is stored. Relative paths resolve against the content root.</summary>
    public string DataDirectory { get; set; } = "../../data";

    public string Organization { get; set; } = "tfsportima";

    /// <summary>Order in which repository sources are tried: "git" (local clone), "azuredevops" (REST). Defaults live in appsettings.json: the configuration binder appends to non-empty array defaults.</summary>
    public string[] Sources { get; set; } = [];

    /// <summary>NuGet v3 feeds used when a .nuspec is not in the local package cache.</summary>
    public string[] NuGetFeeds { get; set; } = [];

    public string[] Branches { get; set; } = [];

    /// <summary>A service without the requested branch is shown with the state of this branch instead.</summary>
    public string FallbackBranch { get; set; } = "dev";

    public int MaxParallelRepos { get; set; } = 4;

    public List<GroupDef> Groups { get; set; } = [];
    public List<ServiceDef> Services { get; set; } = [];
    public List<PackageDef> Packages { get; set; } = [];
}

public sealed class GroupDef
{
    public string Key { get; set; } = "";
    /// <summary>Title of the box around the services of this group.</summary>
    public string Api { get; set; } = "";
    /// <summary>Title of the box around the packages of this group (optional).</summary>
    public string? Pkg { get; set; }
}

public sealed class ServiceDef
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Project { get; set; } = "";
    public string Group { get; set; } = "";
}

public sealed class PackageDef
{
    public string Key { get; set; } = "";
    /// <summary>NuGet package id, matched exactly against PackageReference/PackageVersion.</summary>
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Colour family: spec, val, conv, engine, core, av, client.</summary>
    public string Tone { get; set; } = "";
    /// <summary>Column used when the package has dependencies of its own (1..3); packages without any go to the last column.</summary>
    public int Col { get; set; } = 3;
    public string? Group { get; set; }
    public string? Eyebrow { get; set; }
    public string[]? Note { get; set; }
    /// <summary>Adds a "Used by …" line to the package card, computed from the snapshot.</summary>
    public bool ShowUsers { get; set; }
    /// <summary>Repository that builds the package; its highest stable tag is the "latest" version.</summary>
    public string? Repo { get; set; }
    public string? Project { get; set; }
    /// <summary>Small text shown next to every version row of this package.</summary>
    public string? RowNote { get; set; }
    /// <summary>Row note chosen by the first listed dependency of that version (e.g. rend → "split engine").</summary>
    public Dictionary<string, string>? RowNoteByDependency { get; set; }
}

public sealed class PackageRef
{
    public string Pkg { get; set; } = "";
    public string Ver { get; set; } = "";
    public List<string> Projects { get; set; } = [];
}

public sealed class ServiceState
{
    public string Key { get; set; } = "";
    public string Title { get; set; } = "";
    public string Repo { get; set; } = "";
    public string Branch { get; set; } = "";
    public string Commit { get; set; } = "";
    /// <summary>Which source answered: git or azuredevops.</summary>
    public string Source { get; set; } = "";
    public List<PackageRef> Refs { get; set; } = [];
}

public sealed class Snapshot
{
    public DateTimeOffset GeneratedAt { get; set; }
    /// <summary>Latest tag per package key.</summary>
    public Dictionary<string, string> Latest { get; set; } = [];
    /// <summary>"pkg@version" → tracked dependencies [pkg, version], read from the published .nuspec.</summary>
    public Dictionary<string, List<string[]>> Deps { get; set; } = [];
    public Dictionary<string, List<ServiceState>> Views { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public List<string> Changes { get; set; } = [];
}
