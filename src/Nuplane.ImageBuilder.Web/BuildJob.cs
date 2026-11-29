namespace Nuplane.ImageBuilder.Web;

internal sealed class BuildJob(string directory, ProfileDraft profile) : IProgress<string>
{
    private readonly object gate = new();
    private readonly Queue<string> logs = new();
    private readonly CancellationTokenSource cancellation = new();
    private string phase = "planning";
    private string? error;
    private ProfileLock? plan;
    private BuildResult? image;
    private Cargo? cargo;
    private string? preview;

    public Guid Id { get; } = Guid.NewGuid();
    public string Directory { get; } = directory;
    public string RecipePath => Path.Combine(Directory, "recipe.json");
    public string LockPath => Path.Combine(Directory, "recipe.lock.json");
    public ProfileDraft Profile { get; } = profile;
    public CancellationToken Token => cancellation.Token;
    public SemaphoreSlim RuntimeGate { get; } = new(1);
    public string Container => "nuplane-workbench-" + Id.ToString("N");

    public JobSnapshot Snapshot()
    {
        lock (gate)
            return new JobSnapshot(Id, phase, logs.ToArray(), plan, image, cargo, error, preview);
    }

    public void Report(string message)
    {
        lock (gate)
        {
            foreach (var line in message.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                logs.Enqueue(line.Length > 2000 ? line[..2000] : line);
                if (logs.Count > 220)
                    logs.Dequeue();
            }
        }
    }

    public void Planned(ProfileLock result)
    {
        lock (gate)
        {
            Token.ThrowIfCancellationRequested();
            plan = result;
            phase = "planned";
        }
    }

    public void BeginBuild()
    {
        lock (gate)
        {
            if (phase != "planned")
                throw new InvalidOperationException("Resolve a new plan before building.");
            phase = "building";
        }
    }

    public void Built(BuildResult result, Cargo resultCargo)
    {
        lock (gate)
        {
            image = result;
            cargo = resultCargo;
            phase = "verifying";
        }
    }

    public void Finish(Exception? failure = null)
    {
        lock (gate)
        {
            error = cancellation.IsCancellationRequested ? null : failure?.Message.Split('\n')[0];
            phase = cancellation.IsCancellationRequested ? "cancelled" : failure is null ? "complete" : "failed";
        }
        if (failure is not null && failure is not OperationCanceledException)
            Report(failure.Message);
    }

    public void Cancel()
    {
        lock (gate)
        {
            if (phase is "planning" or "building" or "verifying")
                cancellation.Cancel();
        }
    }

    public void SetPreview(string? url)
    {
        lock (gate)
            preview = url;
    }
}

internal sealed record ProfileDraft(string BaseImage, string Platform, bool PullBaseImage,
    string ImageTag, string Shells, string? Feed, IReadOnlyList<PackageEntry> Packages, bool Example);

internal sealed record Cargo(IReadOnlyList<CargoPackage> Packages, string Shells);
internal sealed record CargoPackage(string Id, string Version);

internal sealed record JobSnapshot(Guid Id, string Phase, IReadOnlyList<string> Logs, ProfileLock? Plan,
    BuildResult? Image, Cargo? Cargo, string? Error, string? Preview);
