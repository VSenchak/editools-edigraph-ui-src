---
name: edigraph-refresh
description: Refresh the Edigraph EDI NuGet dependency map from the repositories, explain what changed, and add a new service or NuGet package to it. Use when the user says a service or a NuGet repo was updated, asks to refresh/update the dependency map or edigraph, or asks to add a service or package to the map.
---

# Edigraph refresh

Edigraph shows which Portima services use which shared EDI NuGet packages, per branch (origin/dev and origin/main).
Everything is deterministic code in `src/Edigraph`; this skill only runs it and reads the result. Do not edit
`data/snapshot.json` by hand.

## Refresh

1. From the repository root run:

   ```powershell
   dotnet run --project src/Edigraph -- refresh
   ```

   It fetches every service and library repo (local clone first, Azure DevOps REST when a clone is missing),
   reads the `.csproj` / `Directory.Packages.props` files on `origin/dev` and `origin/main`, takes the latest
   version of each package from its highest stable tag, reads the package dependencies from the published
   `.nuspec`, and writes `data/snapshot.json`. It takes about 40 seconds.
2. Read the output:
   - `changed:` lines are what moved since the previous snapshot (new latest versions, services that changed packages, new commits).
   - `warning:` lines are things the scan could not do. Treat each one as a real finding and report it, never hide it:
     a repo unavailable from every source (ask the user to `az login` or set `EDIGRAPH_AZDO_PAT`), a version that cannot be resolved, two versions of one package in one repo, a missing tag.
3. Report to the user, briefly: which services are behind the latest package versions, what changed, and every warning.
4. Do not commit `data/snapshot.json` unless the user asks.

The Refresh button in the web page runs the same code, so the page and this command always agree. The skill is for
runs the user starts from Claude and for the configuration changes below.

## Add a service or a package

Both live in `src/Edigraph/appsettings.json`, section `Edigraph`.

- A service: add an entry to `Services` (`key`, `title`, `repo`, `project`, `group`). The `group` must exist in `Groups`.
  The key is short and unique (it is used for the card id).
- A package: add an entry to `Packages` with its exact NuGet `id`, a `title`, a colour `tone` (spec, val, conv, engine, core, av, client),
  `col` (1 to 3: the column used when the package has dependencies of its own), and `repo` + `project` of the repository whose highest tag is the latest version.
  A package with no tracked dependencies is drawn in the last column automatically.
  For a new colour family add `--t-<tone>` / `--e-<tone>` tokens (light and dark) and the `.edge.pk-<key>` rules in `src/Edigraph/wwwroot/style.css`.
- Then run the refresh, run `dotnet test --solution Edigraph.slnx`, and check the page in a browser.

Azure DevOps projects of the repos: services are in `edicore`, `editools` or `edimerx`; shared libraries are in
`shrdcomp - SharedComponents`, `edicore` or `editools` (see `git remote get-url origin` in the clone).
