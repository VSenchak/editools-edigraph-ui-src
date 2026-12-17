using Edigraph.Scanning;

var builder = WebApplication.CreateBuilder(args);

var options = builder.Configuration.GetSection(EdigraphOptions.Section).Get<EdigraphOptions>() ?? new EdigraphOptions();
options.ReposRoot = Environment.ExpandEnvironmentVariables(options.ReposRoot);
if (options.Sources.Length == 0 || options.Branches.Length == 0 || options.Services.Count == 0)
    throw new InvalidOperationException("Edigraph configuration is incomplete: Sources, Branches and Services are required (see appsettings.json).");
builder.Services.AddSingleton(options);

builder.Services.AddHttpClient("edigraph", c => c.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<AzureDevOpsToken>();
builder.Services.AddSingleton(sp =>
{
    var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient("edigraph");
    var token = sp.GetRequiredService<AzureDevOpsToken>();
    var sources = new List<IRepoSource>();
    foreach (var name in options.Sources)
        switch (name.ToLowerInvariant())
        {
            case "git": sources.Add(new GitCliSource(options.ReposRoot)); break;
            case "azuredevops": sources.Add(new AzureDevOpsSource(http, options.Organization, token)); break;
            default: throw new InvalidOperationException($"Unknown source '{name}' (use 'git' or 'azuredevops')");
        }
    return new CompositeRepoSource(sources);
});
builder.Services.AddSingleton(sp => new NuGetMetadata(
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("edigraph"), sp.GetRequiredService<AzureDevOpsToken>(), options.NuGetFeeds));
builder.Services.AddSingleton<Scanner>();
builder.Services.AddSingleton<RefreshService>();

var app = builder.Build();

// Command line: `dotnet run --project src/Edigraph -- refresh` rescans everything, writes data/snapshot.json and exits.
if (args.Contains("refresh"))
{
    var refresh = app.Services.GetRequiredService<RefreshService>();
    var snapshot = await refresh.RunAsync(CancellationToken.None);
    Console.WriteLine($"Snapshot written: {snapshot.Views.Sum(v => v.Value.Count)} service states, {snapshot.Deps.Count} package versions.");
    foreach (var c in snapshot.Changes) Console.WriteLine("  changed: " + c);
    foreach (var w in snapshot.Warnings) Console.WriteLine("  warning: " + w);
    return;
}

app.UseDefaultFiles();
app.UseStaticFiles();

// Everything the page needs: how to draw (config) and what was found (snapshot).
app.MapGet("/api/graph", async (RefreshService refresh, CancellationToken ct) =>
{
    var snapshot = await refresh.LoadAsync(ct);
    return Results.Json(new
    {
        config = new { groups = options.Groups, services = options.Services.Select(s => new { s.Key, s.Group }), packages = options.Packages.Select(p => new { p.Key, p.Id, p.Title, p.Tone, p.Col, p.Group, p.Eyebrow, p.Repo, p.Note, p.ShowUsers, p.RowNote, p.RowNoteByDependency }) },
        snapshot,
    }, RefreshService.Json);
});

app.MapPost("/api/refresh", (RefreshService refresh) => Results.Json(refresh.Start(), RefreshService.Json, statusCode: 202));
app.MapGet("/api/refresh/status", (RefreshService refresh) => Results.Json(refresh.Status, RefreshService.Json));

app.Run();
