using System.Text.Json;

namespace Edigraph.Scanning;

public sealed record RefreshStatus(string State, int Done, int Total, string Message, string? Error);

/// <summary>
/// Owns snapshot.json. One refresh runs at a time; clicking Refresh while one is running just reports its progress.
/// </summary>
public sealed class RefreshService(EdigraphOptions options, Scanner scanner, IHostEnvironment env, ILogger<RefreshService> log)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly object _lock = new();
    private RefreshStatus _status = new("idle", 0, 0, "", null);
    private Task? _running;

    public RefreshStatus Status { get { lock (_lock) return _status; } }

    private string DataDir => Path.GetFullPath(Path.IsPathRooted(options.DataDirectory) ? options.DataDirectory : Path.Combine(env.ContentRootPath, options.DataDirectory));
    private string SnapshotPath => Path.Combine(DataDir, "snapshot.json");

    public async Task<Snapshot?> LoadAsync(CancellationToken ct = default)
        => File.Exists(SnapshotPath) ? JsonSerializer.Deserialize<Snapshot>(await File.ReadAllTextAsync(SnapshotPath, ct), Json) : null;

    /// <summary>Starts a refresh in the background unless one is already running.</summary>
    public RefreshStatus Start()
    {
        lock (_lock)
        {
            if (_running is { IsCompleted: false }) return _status;
            _status = new RefreshStatus("running", 0, 1, "Starting…", null);
            _running = Task.Run(() => RunAsync(CancellationToken.None));
            return _status;
        }
    }

    /// <summary>Runs a refresh and waits for it (used by the command line).</summary>
    public async Task<Snapshot> RunAsync(CancellationToken ct)
    {
        try
        {
            var progress = new Progress<(int Done, int Total, string Message)>(p =>
            {
                lock (_lock) _status = new RefreshStatus("running", p.Done, p.Total, p.Message, null);
            });
            var before = await LoadAsync(ct);
            var snapshot = await scanner.ScanAsync(progress, ct);
            var titles = options.Packages.ToDictionary(p => p.Key, p => p.Title);
            snapshot.Changes = SnapshotDiff.Describe(before, snapshot, titles);

            Directory.CreateDirectory(DataDir);
            if (File.Exists(SnapshotPath)) File.Copy(SnapshotPath, Path.Combine(DataDir, "snapshot.previous.json"), overwrite: true);
            var tmp = SnapshotPath + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(snapshot, Json), ct);
            File.Move(tmp, SnapshotPath, overwrite: true);

            lock (_lock) _status = new RefreshStatus("done", 1, 1, $"{snapshot.Changes.Count} change(s), {snapshot.Warnings.Count} warning(s)", null);
            return snapshot;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Refresh failed");
            lock (_lock) _status = new RefreshStatus("failed", 0, 1, "", ex.Message);
            throw;
        }
    }
}
