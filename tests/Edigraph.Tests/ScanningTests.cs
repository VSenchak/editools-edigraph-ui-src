using Xunit;
using Edigraph.Scanning;

namespace Edigraph.Tests;

public class ProjectFilesTests
{
    private static IReadOnlyList<FoundReference> Find(params (string Path, string Xml)[] files)
        => ProjectFiles.FindReferences(files.ToDictionary(f => f.Path, f => f.Xml));

    [Fact]
    public void Reads_inline_versions_and_names_the_project()
    {
        var refs = Find(("src/Api/Api.csproj", """
            <Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup>
              <PackageReference Include="Portima.Edi.Core" Version="6.1.1" />
            </ItemGroup></Project>
            """));

        var r = Assert.Single(refs);
        Assert.Equal(("Portima.Edi.Core", "6.1.1", "Api"), (r.Id, r.Version, r.Project));
    }

    [Fact]
    public void Ignores_commented_out_references()
    {
        var refs = Find(("Tests.csproj", """
            <Project><ItemGroup>
              <!-- <PackageReference Include="Portima.Edi.Convert.Shared" Version="7.5.1" /> -->
              <PackageReference Include="Portima.Edi.Core" Version="6.1.1" />
            </ItemGroup></Project>
            """));

        Assert.Equal(["Portima.Edi.Core"], refs.Select(r => r.Id));
    }

    [Fact]
    public void Takes_central_versions_from_the_nearest_Directory_Packages_props()
    {
        var refs = Find(
            ("Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Portima.Edi.Core" Version="1.0.0" /></ItemGroup></Project>"""),
            ("src/Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Portima.Edi.Core" Version="6.1.1" /></ItemGroup></Project>"""),
            ("src/Api/Api.csproj", """<Project><ItemGroup><PackageReference Include="Portima.Edi.Core" /></ItemGroup></Project>"""));

        Assert.Equal("6.1.1", Assert.Single(refs).Version);
    }

    [Fact]
    public void Expands_msbuild_properties_and_honours_VersionOverride()
    {
        var refs = Find(
            ("Directory.Build.props", """<Project><PropertyGroup><CoreVersion>6.1.1</CoreVersion></PropertyGroup></Project>"""),
            ("Directory.Packages.props", """<Project><ItemGroup><PackageVersion Include="Portima.Edi.Api.Spec" Version="3.5.2" /></ItemGroup></Project>"""),
            ("A/A.csproj", """
                <Project><ItemGroup>
                  <PackageReference Include="Portima.Edi.Core" Version="$(CoreVersion)" />
                  <PackageReference Include="Portima.Edi.Api.Spec" VersionOverride="3.5.1" />
                </ItemGroup></Project>
                """));

        Assert.Equal("6.1.1", refs.Single(r => r.Id == "Portima.Edi.Core").Version);
        Assert.Equal("3.5.1", refs.Single(r => r.Id == "Portima.Edi.Api.Spec").Version);
    }

    [Fact]
    public void Leaves_unresolvable_properties_visible()
    {
        var refs = Find(("A.csproj", """<Project><ItemGroup><PackageReference Include="X" Version="$(Unknown)" /></ItemGroup></Project>"""));

        Assert.Null(Versions.Extract(Assert.Single(refs).Version));
    }

    [Fact]
    public void Skips_files_that_are_not_valid_xml()
        => Assert.Empty(Find(("Broken.csproj", "<Project><ItemGroup>")));
}

public class VersionsTests
{
    [Theory]
    [InlineData("6.1.1", "6.1.1")]
    [InlineData("[6.1.1]", "6.1.1")]
    [InlineData("[6.1.1, )", "6.1.1")]
    [InlineData("1.1.0-alpha.11", "1.1.0-alpha.11")]
    [InlineData("6.*", null)]
    [InlineData("$(X)", null)]
    [InlineData(null, null)]
    public void Extracts_the_first_plain_version(string? text, string? expected)
        => Assert.Equal(expected, Versions.Extract(text));

    [Theory]
    [InlineData("6.1.1", "6.0.6", 1)]
    [InlineData("1.2.6", "1.2.10", -1)]
    [InlineData("7.4.5", "7.4.5", 0)]
    [InlineData("1.1.0", "1.1.0-alpha.9", 1)]
    [InlineData("1.1.0-alpha.9", "1.1.0-alpha.11", -1)]
    public void Compares_numerically(string a, string b, int sign)
        => Assert.Equal(sign, Math.Sign(Versions.Compare(a, b)));

    [Fact]
    public void Latest_prefers_the_highest_stable_tag()
        => Assert.Equal("10.1.0", Versions.Latest(["7.6.1", "10.1.0", "10.2.0-beta.1", "v9.0.0", "release-notes", "3.0.0"]));

    [Fact]
    public void Latest_falls_back_to_a_prerelease_when_nothing_is_stable()
        => Assert.Equal("1.1.0-alpha.11", Versions.Latest(["1.1.0-alpha.9", "1.1.0-alpha.11"]));

    [Fact]
    public void Latest_is_null_without_version_tags()
        => Assert.Null(Versions.Latest(["deploy", "last-good"]));
}

public class NuspecTests
{
    [Fact]
    public void Reads_the_newest_target_framework_group()
    {
        const string xml = """
            <package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"><metadata><dependencies>
              <group targetFramework="net8.0"><dependency id="Portima.Edi.Core" version="5.5.0" /></group>
              <group targetFramework="net10.0">
                <dependency id="Portima.Edi.Core" version="6.1.1" />
                <dependency id="Portima.Edi.Engine.Rendering" version="[1.2.6, )" exclude="Build" />
              </group>
            </dependencies></metadata></package>
            """;

        var deps = NuGetMetadata.ParseNuspec(xml);

        Assert.Equal([("Portima.Edi.Core", "6.1.1"), ("Portima.Edi.Engine.Rendering", "1.2.6")], deps);
    }

    [Fact]
    public void Reads_a_flat_dependency_list()
    {
        const string xml = """<package><metadata><dependencies><dependency id="A" version="1.0.0" /></dependencies></metadata></package>""";

        Assert.Equal([("A", "1.0.0")], NuGetMetadata.ParseNuspec(xml));
    }
}

public class SnapshotDiffTests
{
    private static Snapshot With(string commit, string coreVersion) => new()
    {
        Latest = { ["core"] = coreVersion },
        Views =
        {
            ["dev"] = [new ServiceState { Key = "a", Title = "A API", Commit = commit, Refs = [new PackageRef { Pkg = "core", Ver = coreVersion }] }],
        },
    };

    private static readonly Dictionary<string, string> Titles = new() { ["core"] = "Edi.Core" };

    [Fact]
    public void Reports_package_and_latest_changes()
    {
        var changes = SnapshotDiff.Describe(With("aaa1111", "6.0.6"), With("bbb2222", "6.1.1"), Titles);

        Assert.Contains("New latest Edi.Core: 6.0.6 → 6.1.1", changes);
        Assert.Contains("A API (dev): Edi.Core 6.0.6 → 6.1.1", changes);
    }

    [Fact]
    public void Reports_a_new_commit_with_unchanged_packages()
        => Assert.Equal(["A API (dev): new commit aaa1111 → bbb2222, same packages"],
            SnapshotDiff.Describe(With("aaa1111", "6.1.1"), With("bbb2222", "6.1.1"), Titles));

    [Fact]
    public void Reports_nothing_when_there_is_no_previous_snapshot()
        => Assert.Empty(SnapshotDiff.Describe(null, With("aaa1111", "6.1.1"), Titles));
}
