# editools-edigraph-ui-src

Edigraph draws which Portima services use which shared EDI NuGet packages (Edi.Core, Convert.Shared,
Validation.Shared, Api.Spec, Engine.*, EdiClient, Antivirus) and what those packages depend on, for
`origin/dev` and `origin/main`. The **Refresh** button re-reads everything from the repositories.

One technology: a single ASP.NET Core (.NET 10) app. It serves a static page (plain JavaScript and SVG, no build
step, no node_modules) and a small API.

## Run

```powershell
dotnet run --project src/Edigraph --urls http://localhost:5187
```

Open <http://localhost:5187>. The page shows the last snapshot (`data/snapshot.json`) at once; **Refresh** rescans
(about 40 s) and redraws.

Command line refresh (same code as the button, used by the `edigraph-refresh` Claude skill):

```powershell
dotnet run --project src/Edigraph -- refresh
```

## Where the data comes from

| What | Source |
|---|---|
| Package references per service and branch | `.csproj`, `Directory.Packages.props`, `Directory.Build.props` on `origin/dev` and `origin/main` |
| Latest version of a package | highest stable tag of the repo that builds it |
| What a package version depends on | its published `.nuspec` (local NuGet cache first, then the NuGet feeds) |

Repository access is tried in the order of `Edigraph:Sources`, per repository, and one source answers for a whole
repository:

1. `git`: the local clone under `Edigraph:ReposRoot`, after a `git fetch` (uses your git credentials).
2. `azuredevops`: the Azure DevOps Git REST API, so a missing clone is not a problem. Authentication is
   `EDIGRAPH_AZDO_PAT` if set, otherwise the signed-in Azure CLI (`az login`). Tokens stay on the server.

A service without `main` (EDIMERX API and Inbound) is shown with its dev state, labelled `dev (no main)`.
Anything the scan cannot do is listed as a warning in the page; nothing is silently skipped.

## Configuration

`src/Edigraph/appsettings.json`, section `Edigraph`: `ReposRoot`, `Sources`, `Branches`, `NuGetFeeds`, and the lists
of `Groups`, `Services` and `Packages`. To add a service or a package, add one entry (see
`.claude/skills/edigraph-refresh/SKILL.md`). Any setting can be overridden by an environment variable such as
`Edigraph__ReposRoot`.

## Layout

```
src/Edigraph/Scanning/   repo sources (git, Azure DevOps), project-file parser, NuGet metadata, scanner, snapshot diff
src/Edigraph/wwwroot/    index.html, style.css, app.js (layout, arrow routing, hover tracing, refresh)
src/Edigraph/Program.cs  endpoints: GET /api/graph, POST /api/refresh, GET /api/refresh/status
data/snapshot.json       last scan (seed copy; rewritten by every refresh)
tests/Edigraph.Tests/    xunit v3 tests for the parsing, versions, nuspec and diff logic
```

## Test

```powershell
dotnet test --solution Edigraph.slnx
```

## Reading the picture

Version colour: green is the latest tag, amber is slightly behind (same minor and at most two patches, or one minor),
red is further behind. Arrows go from a service (or package) to the package it depends on; all arrows to the same
package merge into one line. Hover or click a card or a version row to trace its path.
