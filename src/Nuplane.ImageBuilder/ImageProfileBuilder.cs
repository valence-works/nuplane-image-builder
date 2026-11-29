using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Nuplane.ImageBuilder;

public sealed class ImageProfileBuilder
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private const string Label = "io.valenceworks.image-profile.";
    private const string FeedName = "baked";
    private static readonly DateTimeOffset ManifestTimestamp = DateTimeOffset.UnixEpoch;

    public async Task<ProfileLock> PlanAsync(string recipePath, string lockPath,
        CancellationToken cancellationToken = default)
    {
        using var work = TempDirectory.Create();
        var input = await ReadRecipeAsync(recipePath, cancellationToken);
        var destination = Path.GetFullPath(lockPath);
        if (new[] { Path.GetFullPath(recipePath), input.ShellPath, input.NuGetConfig }
            .Contains(destination, StringComparer.OrdinalIgnoreCase))
            throw new ArgumentException("Choose a lock path separate from the recipe, shell settings and NuGet configuration.");
        var image = await InspectAsync(input.Recipe.BaseImage, work.Path, cancellationToken);
        var packagesProvided = await ReadHostPackagesAsync(image, work.Path, cancellationToken);
        var plan = await ResolveAsync(input, image, packagesProvided, work.Path, null, cancellationToken);

        var temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await WriteJsonAsync(temporary, plan, cancellationToken);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        return plan;
    }

    public async Task<BuildResult> BuildAsync(string recipePath, string lockPath, string imageTag,
        IProgress<string>? progress = null, CancellationToken cancellationToken = default)
    {
        using var work = TempDirectory.Create();
        var input = await ReadRecipeAsync(recipePath, cancellationToken);
        var expected = await ReadJsonAsync<ProfileLock>(lockPath, cancellationToken);
        if (expected.Packages is null || expected.NuGetLock.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The profile lock is missing its package inventory or NuGet lock.");
        var image = await InspectAsync(input.Recipe.BaseImage, work.Path, cancellationToken);
        if (expected.SchemaVersion != 1 || expected.BaseImageId != image.Id ||
            expected.Platform != image.Platform || expected.TargetFramework != image.TargetFramework)
            throw new InvalidOperationException("The base image or platform differs from the profile lock. Run plan and review the new lock.");
        if (expected.ShellSettingsSha256 != input.ShellSettingsSha256)
            throw new InvalidOperationException("The shell settings differ from the profile lock. Run plan and review the new lock.");
        if (string.IsNullOrWhiteSpace(imageTag) || imageTag.StartsWith('-'))
            throw new ArgumentException("Choose an output image tag.", nameof(imageTag));
        var outputImage = await FindImageIdAsync(imageTag, work.Path, cancellationToken);
        if (outputImage == image.Id)
            throw new InvalidOperationException("Choose an output tag that does not identify the base image.");

        var provided = await ReadHostPackagesAsync(image, work.Path, cancellationToken);
        var actual = await ResolveAsync(input, image, provided, work.Path, expected.NuGetLock, cancellationToken);
        if (!expected.Packages.SequenceEqual(actual.Packages))
            throw new InvalidOperationException("The resolved package inventory or archive hashes differ from the profile lock.");

        var context = Directory.CreateDirectory(Path.Combine(work.Path, "context")).FullName;
        var profile = Directory.CreateDirectory(Path.Combine(context, "profile")).FullName;
        var feed = Directory.CreateDirectory(Path.Combine(profile, "packages")).FullName;
        await File.WriteAllBytesAsync(Path.Combine(profile, "shells.json"), input.ShellSettings, cancellationToken);
        foreach (var package in actual.Packages)
            File.Copy(ArchivePath(work.Path, package.Id, package.Version), Path.Combine(feed, ArchiveName(package.Id, package.Version)));
        await WriteJsonAsync(Path.Combine(profile, "profile-desired.json"), new
        {
            schemaVersion = "1.0", generatedAtUtc = ManifestTimestamp,
            packages = actual.Packages.Select(package => new { package.Id, package.Version, sourceHint = FeedName })
        }, cancellationToken);
        await WriteJsonAsync(Path.Combine(profile, "nuplane.lock.json"), new
        {
            schemaVersion = "2.0", generatedAt = ManifestTimestamp,
            packages = actual.Packages.Select(package => new
            {
                package.Id, package.Version, feed = FeedName, hash = "sha512:" + package.Sha512, timestamp = ManifestTimestamp
            })
        }, cancellationToken);

        // Tag the resolved image ID for this build so a caller's mutable base tag can move safely.
        var pinned = "nuplane-image-builder/base:" + Guid.NewGuid().ToString("N");
        await Command.RunAsync("docker", ["image", "tag", image.Id, pinned], work.Path, cancellationToken);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"),
                $"FROM {pinned}\nCOPY profile/ /app/profile/\n", cancellationToken);
            var iid = Path.Combine(work.Path, "image.id");
            await Command.RunAsync("docker", ["buildx", "build", "--load", "--pull=false", "--network", "none",
                "--progress", "plain", "--platform", image.Platform, "--iidfile", iid, "--tag", imageTag,
                "--label", "org.opencontainers.image.base.name=" + input.Recipe.BaseImage,
                "--label", Label + "base-id=" + image.Id, context], work.Path, cancellationToken, progress);
            return new BuildResult(imageTag, (await File.ReadAllTextAsync(iid, cancellationToken)).Trim(), image.Id, image.Platform);
        }
        finally
        {
            await Command.CleanDockerAsync(work.Path, "image", "rm", pinned);
        }
    }

    public async Task VerifyAsync(string image, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        using var work = TempDirectory.Create();
        var metadata = await InspectAsync(image, work.Path, cancellationToken);
        var name = "nuplane-profile-verify-" + Guid.NewGuid().ToString("N");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await Command.RunAsync("docker", ["run", "--detach", "--pull", "never", "--network", "none",
                "--name", name, metadata.Id], work.Path, deadline.Token);
            while (true)
            {
                var state = await Command.RunAsync("docker", ["inspect", "--format", "{{json .State}}", name],
                    work.Path, deadline.Token);
                using var document = JsonDocument.Parse(state);
                var root = document.RootElement;
                if (!root.GetProperty("Running").GetBoolean())
                    throw new InvalidOperationException($"The verification container stopped with code {root.GetProperty("ExitCode").GetInt32()}.");
                if (!root.TryGetProperty("Health", out var health))
                    throw new InvalidOperationException("The image must declare a health check to use verify.");
                if (health.GetProperty("Status").GetString() == "healthy")
                    return;
                await Task.Delay(TimeSpan.FromMilliseconds(600), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("The image did not become healthy with networking disabled.");
        }
        finally
        {
            await Command.CleanDockerAsync(work.Path, "rm", "-fv", name);
        }
    }

    private static async Task<ProfileLock> ResolveAsync(RecipeInput input, BaseImage image,
        Dictionary<string, string> host, string directory, JsonElement? approved, CancellationToken token)
    {
        foreach (var (id, version) in input.Recipe.Packages)
            if (host.TryGetValue(id, out var supplied) && !string.Equals(version, supplied, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The base image supplies {id} {supplied}. The recipe requests {version}.");

        // Central transitive pinning constrains dependencies shared by the host when they occur in the profile graph.
        var pins = new Dictionary<string, string>(host, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, version) in input.Recipe.Packages)
            pins[id] = version;
        new XElement("Project",
            new XElement("PropertyGroup",
                new XElement("ManagePackageVersionsCentrally", "true"),
                new XElement("CentralPackageTransitivePinningEnabled", "true")),
            new XElement("ItemGroup", pins.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new XElement("PackageVersion", new XAttribute("Include", pair.Key),
                    new XAttribute("Version", $"[{pair.Value}]")))))
            .Save(Path.Combine(directory, "Directory.Packages.props"));
        var project = Path.Combine(directory, "Profile.csproj");
        new XElement("Project", new XAttribute("Sdk", "Microsoft.NET.Sdk"),
            new XElement("PropertyGroup", new XElement("TargetFramework", image.TargetFramework),
                new XElement("RestorePackagesWithLockFile", "true"),
                new XElement("TreatWarningsAsErrors", "true")),
            new XElement("ItemGroup", input.Recipe.Packages.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new XElement("PackageReference", new XAttribute("Include", pair.Key)))))
            .Save(project);
        var lockFile = Path.Combine(directory, "packages.lock.json");
        var arguments = new List<string> { "restore", project, "--packages", Path.Combine(directory, "nuget"), "--lock-file-path", lockFile };
        if (input.NuGetConfig is not null)
            arguments.AddRange(["--configfile", input.NuGetConfig]);
        if (approved is not null)
        {
            await File.WriteAllTextAsync(lockFile, approved.Value.GetRawText(), token);
            arguments.Add("--locked-mode");
        }

        await Command.RunAsync("dotnet", arguments, input.Directory, token);
        if (!File.Exists(lockFile))
            throw new InvalidOperationException("NuGet did not produce a dependency lock.");
        using var assets = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(directory, "obj", "project.assets.json"), token));
        using var nugetLock = JsonDocument.Parse(await File.ReadAllTextAsync(lockFile, token));
        var packages = new List<LockedPackage>();
        foreach (var library in assets.RootElement.GetProperty("libraries").EnumerateObject().OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (library.Value.GetProperty("type").GetString() != "package")
                continue;
            var identity = library.Name.Split('/');
            var id = identity[0];
            var version = identity[1];
            if (host.TryGetValue(id, out var supplied))
            {
                if (!string.Equals(version, supplied, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException($"The profile requires {id} {version}, but the base supplies {supplied}.");
                continue;
            }

            await using var archive = File.OpenRead(ArchivePath(directory, id, version));
            var hash = Convert.ToBase64String(await SHA512.HashDataAsync(archive, token));
            packages.Add(new LockedPackage(id, version, hash));
        }

        return new ProfileLock(1, image.Id, image.Platform, image.TargetFramework, input.ShellSettingsSha256,
            nugetLock.RootElement.Clone(), packages);
    }

    private static async Task<BaseImage> InspectAsync(string reference, string directory, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(reference) || reference.StartsWith('-'))
            throw new ArgumentException("Choose a base image reference.");
        var output = await Command.RunAsync("docker", ["image", "inspect", "--format", "{{json .}}", reference], directory, token);
        using var document = JsonDocument.Parse(output);
        var root = document.RootElement;
        if (!root.GetProperty("Config").TryGetProperty("Labels", out var labels) ||
            labels.ValueKind != JsonValueKind.Object ||
            !labels.TryGetProperty(Label + "contract", out var contract) || contract.GetString() != "1" ||
            !labels.TryGetProperty(Label + "deps", out var deps) ||
            !labels.TryGetProperty(Label + "tfm", out var tfm))
            throw new InvalidOperationException("The base image does not declare image-profile contract version 1.");
        var depsFile = deps.GetString() ?? "";
        var framework = tfm.GetString() ?? "";
        var platform = root.GetProperty("Os").GetString() + "/" + root.GetProperty("Architecture").GetString();
        if (!Regex.IsMatch(depsFile, @"^/app/[A-Za-z0-9_.-]+\.deps\.json$") ||
            !Regex.IsMatch(framework, @"^net[0-9]+\.[0-9]+$") || !platform.StartsWith("linux/", StringComparison.Ordinal))
            throw new InvalidOperationException("The profile contract requires a Linux image, a .NET target framework and a .deps.json in /app.");
        return new BaseImage(root.GetProperty("Id").GetString()!, platform, framework, depsFile,
            labels.TryGetProperty(Label + "base-id", out _));
    }

    private static async Task<string?> FindImageIdAsync(string reference, string directory, CancellationToken token)
    {
        try
        {
            return await Command.RunAsync("docker", ["image", "inspect", "--format", "{{.Id}}", reference], directory, token);
        }
        catch (InvalidOperationException error) when (error.Message.Contains("No such image", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
    }

    private static async Task<Dictionary<string, string>> ReadHostPackagesAsync(BaseImage image, string directory, CancellationToken token)
    {
        if (image.IsDerived)
            throw new InvalidOperationException("Choose an unprofiled host image as the base.");
        var name = "nuplane-profile-inspect-" + Guid.NewGuid().ToString("N");
        var file = Path.Combine(directory, "host.deps.json");
        try
        {
            await Command.RunAsync("docker", ["create", "--pull", "never", "--platform", image.Platform,
                "--name", name, image.Id], directory, token);
            await Command.RunAsync("docker", ["cp", $"{name}:{image.DepsFile}", file], directory, token);
            using var document = JsonDocument.Parse(await File.ReadAllTextAsync(file, token));
            return document.RootElement.GetProperty("libraries").EnumerateObject()
                .Where(item => item.Value.GetProperty("type").GetString() == "package")
                .Select(item => item.Name.Split('/'))
                .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            await Command.CleanDockerAsync(directory, "rm", "-v", name);
        }
    }

    private static async Task<RecipeInput> ReadRecipeAsync(string path, CancellationToken token)
    {
        var recipe = await ReadJsonAsync<ImageRecipe>(path, token);
        if (recipe.SchemaVersion != 1 || string.IsNullOrWhiteSpace(recipe.BaseImage) ||
            string.IsNullOrWhiteSpace(recipe.Shells) || recipe.Packages is null)
            throw new InvalidOperationException("A version 1 recipe requires a base image, a shell settings file and a packages object.");
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, version) in recipe.Packages)
            if (!ids.Add(id) || !Regex.IsMatch(id, @"^[A-Za-z0-9][A-Za-z0-9._-]*$") ||
                version is null || !Regex.IsMatch(version, @"^[0-9]+(\.[0-9]+){1,3}(-[A-Za-z0-9.-]+)?$"))
                throw new InvalidOperationException($"Use a unique NuGet package ID and an exact version for '{id}'.");
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        var shellPath = Path.GetFullPath(recipe.Shells, directory);
        var shellSettings = await File.ReadAllBytesAsync(shellPath, token);
        var jsonBytes = shellSettings.AsSpan().StartsWith("\uFEFF"u8) ? shellSettings.AsMemory(3) : shellSettings;
        using var settings = JsonDocument.Parse(jsonBytes);
        if (settings.RootElement.ValueKind != JsonValueKind.Object ||
            !settings.RootElement.TryGetProperty("CShells", out var shells) || shells.ValueKind != JsonValueKind.Object ||
            settings.RootElement.EnumerateObject().Count() != 1 ||
            !shells.TryGetProperty("Shells", out var configured) || configured.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The settings file must contain a CShells object with a Shells object.");
        return new RecipeInput(recipe, directory, shellPath,
            recipe.NuGetConfig is null ? null : Path.GetFullPath(recipe.NuGetConfig, directory),
            shellSettings, Convert.ToHexString(SHA256.HashData(shellSettings)));
    }

    private static string ArchiveName(string id, string version) => $"{id}.{version}.nupkg".ToLowerInvariant();
    private static string ArchivePath(string directory, string id, string version) =>
        Path.Combine(directory, "nuget", id.ToLowerInvariant(), version.ToLowerInvariant(), ArchiveName(id, version));

    private static async Task<T> ReadJsonAsync<T>(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<T>(file, Json, token) ??
            throw new InvalidOperationException($"Expected a JSON object in {path}.");
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken token)
    {
        await using var file = File.Create(path);
        await JsonSerializer.SerializeAsync(file, value, Json, token);
    }

    private sealed record BaseImage(string Id, string Platform, string TargetFramework, string DepsFile, bool IsDerived);
    private sealed record RecipeInput(ImageRecipe Recipe, string Directory, string ShellPath, string? NuGetConfig,
        byte[] ShellSettings, string ShellSettingsSha256);

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("nuplane-image-profile-").FullName;
        public static TempDirectory Create() => new();
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
