using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Nuplane.ImageBuilder.Web;

internal sealed class Workbench
{
    public const string StockImage = "nuplane-workbench/cshells-host:local";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string[] ExportFiles = ["recipe.json", "recipe.lock.json", "shells.json", "NuGet.Config"];
    private readonly ConcurrentDictionary<Guid, BuildJob> jobs = new();
    private readonly SemaphoreSlim stockBuild = new(1);
    private readonly ImageProfileBuilder builder = new();
    private readonly string root;
    private readonly string storage;

    public Workbench(IHostEnvironment environment)
    {
        var directory = new DirectoryInfo(environment.ContentRootPath);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Nuplane.ImageBuilder.slnx")))
            directory = directory.Parent;
        root = directory?.FullName ?? throw new InvalidOperationException("Start the workbench from a Nuplane Image Builder checkout.");
        storage = Path.Combine(root, ".artifacts", "workbench");
        var reference = JsonSerializer.Deserialize<ImageRecipe>(File.ReadAllText(Path.Combine(root, "examples", "hello.json")), Json)!;
        Example = new ProfileDraft(StockImage, "", false, "nuplane-workbench/hello:local",
            File.ReadAllText(Path.Combine(root, "examples", "shells.json")), null,
            reference.Packages.Select(row => new PackageEntry(row.Key, row.Value, "example")).ToArray(), true);
    }

    public ProfileDraft Example { get; }

    public void Shutdown()
    {
        var active = jobs.Values.ToArray();
        foreach (var job in active)
            job.Cancel();
        Task.WhenAll(active.Where(job => job.Snapshot().Preview is not null)
            .Select(job => Command.CleanDockerAsync(job.Directory, "rm", "-fv", job.Container)))
            .GetAwaiter().GetResult();
    }

    private string UploadDirectory(Guid workspace) => Path.Combine(storage, workspace.ToString("N"), "uploads");

    public IReadOnlyList<PackageEntry> Uploads(Guid workspace)
    {
        var folder = UploadDirectory(workspace);
        if (!Directory.Exists(folder))
            return [];
        return Directory.EnumerateFiles(folder, "*.nupkg").Select(path => PackageSources.TryRead(path, "upload"))
            .OfType<PackageEntry>().OrderBy(row => row.Id, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<PackageEntry> UploadAsync(Guid workspace, IFormFile file, CancellationToken token)
    {
        if (file.Length is <= 0 or > 64 * 1024 * 1024 || !file.FileName.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a .nupkg archive up to 64 MB.");

        var directory = Directory.CreateDirectory(UploadDirectory(workspace)).FullName;
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await using (var stream = File.Create(temporary))
                await file.CopyToAsync(stream, token);

            PackageEntry entry;
            try
            {
                entry = PackageSources.Read(temporary, "upload");
            }
            catch (Exception error) when (error is IOException or InvalidDataException or XmlException or ArgumentException)
            {
                throw new ArgumentException("This file does not contain a valid NuGet package manifest.", error);
            }

            var destination = Path.Combine(directory, ArchiveName(entry));
            try
            {
                File.Move(temporary, destination);
            }
            catch (IOException) when (File.Exists(destination))
            {
                await using var current = File.OpenRead(destination);
                await using var upload = File.OpenRead(temporary);
                var original = await SHA256.HashDataAsync(current, token);
                var proposed = await SHA256.HashDataAsync(upload, token);
                if (!original.AsSpan().SequenceEqual(proposed))
                    throw new InvalidOperationException("That package ID and version already exist with different bytes. Pack the update with a new version.");
            }
            return entry;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public JobSnapshot StartPlan(Guid workspace, ProfileDraft profile)
    {
        ValidateDraft(profile);
        var directory = Directory.CreateDirectory(Path.Combine(storage, workspace.ToString("N"), "builds",
            Guid.NewGuid().ToString("N"))).FullName;
        var job = new BuildJob(directory, profile);
        jobs[job.Id] = job;
        _ = Task.Run(() => PlanAsync(workspace, job));
        return job.Snapshot();
    }

    public BuildJob? Find(Guid id) => jobs.GetValueOrDefault(id);
    private BuildJob Get(Guid id) => Find(id) ?? throw new ArgumentException("The workbench does not have this build.");

    public JobSnapshot StartBuild(Guid id)
    {
        var job = Get(id);
        job.BeginBuild();
        _ = Task.Run(() => BuildAsync(job));
        return job.Snapshot();
    }

    public JobSnapshot Cancel(Guid id)
    {
        var job = Get(id);
        job.Cancel();
        return job.Snapshot();
    }

    public string Export(Guid id)
    {
        var job = Get(id);
        var plan = job.Snapshot().Plan ?? throw new InvalidOperationException("Resolve the profile before exporting it.");
        var archive = Path.Combine(job.Directory, "profile.zip");
        if (File.Exists(archive))
            return archive;
        var temporary = archive + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var zip = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var file in ExportFiles)
                    zip.CreateEntryFromFile(Path.Combine(job.Directory, file), file);
                var config = XDocument.Load(Path.Combine(job.Directory, "NuGet.Config"));
                var mappings = config.Root?.Element("packageSourceMapping")?.Elements("packageSource") ?? [];
                var resolved = plan.NuGetLock.GetProperty("dependencies").EnumerateObject()
                    .SelectMany(framework => framework.Value.EnumerateObject())
                    .Where(row => row.Value.TryGetProperty("resolved", out _))
                    .Select(row => $"{row.Name}.{row.Value.GetProperty("resolved").GetString()}.nupkg")
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var folder in new[] { "uploads", "sample" })
                {
                    var feed = Path.Combine(job.Directory, folder);
                    if (Directory.Exists(feed))
                    {
                        zip.CreateEntry(folder + "/");
                        var key = folder == "uploads" ? "upload" : "example";
                        var ids = (mappings.FirstOrDefault(mapping => (string?)mapping.Attribute("key") == key)?
                            .Elements("package") ?? []).Select(entry => (string?)entry.Attribute("pattern"))
                            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                        foreach (var archiveFile in Directory.EnumerateFiles(feed, "*.nupkg"))
                            if (resolved.Contains(Path.GetFileName(archiveFile)) && ids.Contains(PackageSources.Read(archiveFile, key).Id))
                                zip.CreateEntryFromFile(archiveFile, folder + "/" + Path.GetFileName(archiveFile));
                    }
                }
            }
            File.Move(temporary, archive);
        }
        catch (IOException) when (File.Exists(archive))
        {
            // A concurrent request already published the same bundle.
        }
        finally
        {
            File.Delete(temporary);
        }
        return archive;
    }

    public async Task<JobSnapshot> RunExampleAsync(Guid id, CancellationToken token)
    {
        var job = Get(id);
        await job.RuntimeGate.WaitAsync(token);
        try
        {
            var state = job.Snapshot();
            if (!job.Profile.Example || state.Phase != "complete" || state.Image is null)
                throw new InvalidOperationException("Build and verify the example before opening it.");
            if (state.Preview is not null)
                return state;
            try
            {
                await Command.RunAsync("docker", ["run", "--detach", "--pull", "never", "--platform", state.Image.Platform,
                    "--publish", "127.0.0.1::8080", "--name", job.Container, state.Image.ImageId], job.Directory, token);
                var binding = await Command.RunAsync("docker", ["port", job.Container, "8080/tcp"], job.Directory, token);
                var url = new Uri("http://" + binding + "/demo/hello");
                if (!IPAddress.TryParse(url.Host, out var ip) || !IPAddress.IsLoopback(ip))
                    throw new InvalidOperationException("Docker did not provide a loopback port.");
                using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                while (!deadline.IsCancellationRequested)
                {
                    try
                    {
                        using var response = await client.GetAsync(url, deadline.Token);
                        if (response.IsSuccessStatusCode)
                        {
                            job.SetPreview(url.AbsoluteUri);
                            return job.Snapshot();
                        }
                    }
                    catch (Exception error) when (error is HttpRequestException ||
                                                  error is OperationCanceledException && !token.IsCancellationRequested)
                    {
                        // The published port can be bound before the application starts.
                    }
                    if (!deadline.IsCancellationRequested)
                        await Task.Delay(300, token);
                }
                throw new InvalidOperationException("The sample endpoint did not become ready.");
            }
            catch
            {
                await Command.CleanDockerAsync(job.Directory, "rm", "-fv", job.Container);
                throw;
            }
        }
        finally
        {
            job.RuntimeGate.Release();
        }
    }

    public async Task<JobSnapshot> StopExampleAsync(Guid id, CancellationToken token)
    {
        var job = Get(id);
        await job.RuntimeGate.WaitAsync(token);
        try
        {
            if (job.Snapshot().Preview is not null)
            {
                await Command.RunAsync("docker", ["rm", "-fv", job.Container], job.Directory, token);
                job.SetPreview(null);
            }
            return job.Snapshot();
        }
        finally
        {
            job.RuntimeGate.Release();
        }
    }

    private async Task PlanAsync(Guid workspace, BuildJob job)
    {
        try
        {
            var profile = job.Profile;
            var token = job.Token;
            var baseImage = profile.BaseImage;
            if (profile.BaseImage == StockImage && !profile.PullBaseImage)
            {
                if (!string.IsNullOrWhiteSpace(profile.Platform))
                    baseImage += "-" + profile.Platform.Replace('/', '-');
                await EnsureStockAsync(job, baseImage);
            }

            if (profile.Packages.Any(row => row.Source == "example"))
            {
                var sample = Directory.CreateDirectory(Path.Combine(job.Directory, "sample")).FullName;
                job.Report("Packing the Hello example as a NuGet package.");
                await Command.RunAsync("dotnet", ["pack", "examples/HelloFeature", "--output", sample], root, token, job);
            }
            var uploads = UploadDirectory(workspace);
            if (Directory.Exists(uploads))
            {
                var snapshot = Directory.CreateDirectory(Path.Combine(job.Directory, "uploads")).FullName;
                foreach (var file in Directory.EnumerateFiles(uploads, "*.nupkg"))
                    File.Copy(file, Path.Combine(snapshot, Path.GetFileName(file)));
            }

            CreateNuGetConfig(job);
            var recipe = new ImageRecipe(1, baseImage, "shells.json",
                profile.Packages.ToDictionary(row => row.Id, row => row.Version, StringComparer.OrdinalIgnoreCase),
                "NuGet.Config", profile.PullBaseImage, string.IsNullOrWhiteSpace(profile.Platform) ? null : profile.Platform);
            await File.WriteAllTextAsync(job.RecipePath, JsonSerializer.Serialize(recipe, Json), token);
            await File.WriteAllTextAsync(Path.Combine(job.Directory, "shells.json"), profile.Shells, token);
            job.Report("Resolving packages and recording the base image and shell settings in the lock.");
            var plan = await builder.PlanAsync(job.RecipePath, job.LockPath, token);
            job.Report($"Ready for review. The image will contain {plan.Packages.Count} baked package archives.");
            job.Planned(plan);
        }
        catch (Exception error)
        {
            job.Finish(error);
        }
    }

    private async Task EnsureStockAsync(BuildJob job, string reference)
    {
        await stockBuild.WaitAsync(job.Token);
        try
        {
            try
            {
                await Command.RunAsync("docker", ["image", "inspect", reference], root, job.Token);
            }
            catch (InvalidOperationException error) when (error.Message.Contains("No such image", StringComparison.OrdinalIgnoreCase))
            {
                job.Report("Building the stock CShells Host for the first time.");
                var arguments = new List<string> { "buildx", "build", "--load", "--progress", "plain", "--tag", reference };
                if (!string.IsNullOrWhiteSpace(job.Profile.Platform))
                    arguments.AddRange(["--platform", job.Profile.Platform]);
                arguments.AddRange(["-f", "src/CShells.Host/Dockerfile", "."]);
                await Command.RunAsync("docker", arguments, root, job.Token, job);
            }
        }
        finally
        {
            stockBuild.Release();
        }
    }

    private async Task BuildAsync(BuildJob job)
    {
        try
        {
            job.Report("Building the image from the reviewed lock.");
            var image = await builder.BuildAsync(job.RecipePath, job.LockPath, job.Profile.ImageTag, job, job.Token);
            var cargo = await ReadCargoAsync(job, image);
            job.Built(image, cargo);
            job.Report("Starting the image with networking disabled for verification.");
            await builder.VerifyAsync(image.ImageId, TimeSpan.FromMinutes(1), job.Token);
            job.Report("The image passed its health check with networking disabled.");
            job.Finish();
        }
        catch (Exception error)
        {
            job.Finish(error);
        }
    }

    private static async Task<Cargo> ReadCargoAsync(BuildJob job, BuildResult image)
    {
        var name = job.Container + "-inspect";
        var manifest = Path.Combine(job.Directory, "cargo.json");
        var shells = Path.Combine(job.Directory, "cargo-shells.json");
        try
        {
            await Command.RunAsync("docker", ["create", "--pull", "never", "--platform", image.Platform,
                "--name", name, image.ImageId], job.Directory, job.Token);
            await Command.RunAsync("docker", ["cp", name + ":/app/profile/profile-desired.json", manifest], job.Directory, job.Token);
            await Command.RunAsync("docker", ["cp", name + ":/app/profile/shells.json", shells], job.Directory, job.Token);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(manifest, job.Token));
            return new Cargo(result.RootElement.GetProperty("packages").Deserialize<CargoPackage[]>(Json)!,
                await File.ReadAllTextAsync(shells, job.Token));
        }
        finally
        {
            await Command.CleanDockerAsync(job.Directory, "rm", "-v", name);
        }
    }

    private static void CreateNuGetConfig(BuildJob job)
    {
        var profile = job.Profile;
        var sources = new Dictionary<string, string> { ["nuget"] = PackageSources.PublicFeed };
        var customFeed = PackageSources.ValidateFeed(profile.Feed);
        if (customFeed is not null)
            sources["custom"] = customFeed;
        if (Directory.Exists(Path.Combine(job.Directory, "uploads")))
            sources["upload"] = "uploads";
        if (Directory.Exists(Path.Combine(job.Directory, "sample")))
            sources["example"] = "sample";

        var mappings = sources.ToDictionary(pair => pair.Key, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        mappings["nuget"].Add("*");
        if (mappings.TryGetValue("custom", out var custom))
            custom.Add("*");
        if (mappings.TryGetValue("upload", out var staged))
            foreach (var file in Directory.EnumerateFiles(Path.Combine(job.Directory, "uploads"), "*.nupkg"))
                staged.Add(PackageSources.Read(file, "upload").Id);
        foreach (var package in profile.Packages)
        {
            if (!mappings.TryGetValue(package.Source, out var source))
                throw new ArgumentException($"Add the source for {package.Id} before resolving.");
            if (package.Source == "upload" && !File.Exists(Path.Combine(job.Directory, "uploads", ArchiveName(package))))
                throw new ArgumentException($"Upload {package.Id} {package.Version} before resolving.");
            foreach (var other in mappings.Values)
                other.Remove(package.Id);
            source.Add(package.Id);
        }

        new XDocument(new XElement("configuration",
            new XElement("packageSources", new XElement("clear"), sources.Select(pair =>
                new XElement("add", new XAttribute("key", pair.Key), new XAttribute("value", pair.Value),
                    pair.Value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                        ? new XAttribute("allowInsecureConnections", "true") : null))),
            new XElement("packageSourceMapping", mappings.Where(pair => pair.Value.Count > 0).Select(pair =>
                new XElement("packageSource", new XAttribute("key", pair.Key), pair.Value.Order()
                    .Select(pattern => new XElement("package", new XAttribute("pattern", pattern))))))))
            .Save(Path.Combine(job.Directory, "NuGet.Config"));
    }

    private void ValidateDraft(ProfileDraft profile)
    {
        if (string.IsNullOrWhiteSpace(profile.BaseImage) || string.IsNullOrWhiteSpace(profile.ImageTag) ||
            string.IsNullOrWhiteSpace(profile.Shells) || profile.Shells.Length > 256_000 ||
            profile.Packages is null || profile.Packages.Count > 100)
            throw new ArgumentException("Enter a base, an image tag, valid shell settings, and up to 100 packages.");
        using var settings = JsonDocument.Parse(profile.Shells);
        if (!string.IsNullOrWhiteSpace(profile.Platform) && !Regex.IsMatch(profile.Platform, @"\Alinux/[a-z0-9]+\z"))
            throw new ArgumentException("Choose a Linux platform.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var package in profile.Packages)
        {
            if (package is null)
                throw new ArgumentException("Choose a package ID and version.");
            PackageSources.ValidatePackage(package);
            if (!ids.Add(package.Id))
                throw new ArgumentException($"Choose one version of {package.Id}.");
            if (package.Source == "example" && !Example.Packages.Any(row => row.Id == package.Id && row.Version == package.Version))
                throw new ArgumentException("Choose the sample package that comes with this checkout.");
        }
        if (profile.Example && (profile.BaseImage != StockImage || profile.PullBaseImage ||
            !profile.Packages.Any(row => row.Source == "example")))
            throw new ArgumentException("Choose the stock host and sample package to run the guided example.");
    }

    private static string ArchiveName(PackageEntry package) => $"{package.Id}.{package.Version}.nupkg".ToLowerInvariant();
}
