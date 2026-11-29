using CShells.AspNetCore.Configuration;
using CShells.AspNetCore.Extensions;
using CShells.DependencyInjection;
using CShells.Features;
using CShells.Lifecycle;
using CShells.Nuplane;
using Nuplane;
using Nuplane.Loading.Hosting.Builder;
using Nuplane.Sources.Directory.Configuration;

if (args is ["--health-probe"])
{
    using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
    try
    {
        using var response = await client.GetAsync("http://127.0.0.1:8080/health/ready");
        return response.IsSuccessStatusCode ? 0 : 1;
    }
    catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException)
    {
        return 1;
    }
}

var builder = WebApplication.CreateBuilder(args);
var profile = Path.Combine(builder.Environment.ContentRootPath, "profile");
var manifest = Path.Combine(profile, "profile-desired.json");
builder.Configuration.AddJsonFile(Path.Combine(profile, "shells.json"), optional: true)
    .AddEnvironmentVariables().AddCommandLine(args);
if (File.Exists(manifest))
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Nuplane:Setup:Feeds:0:Name"] = "baked",
        ["Nuplane:Setup:Feeds:0:DirectoryPath"] = Path.Combine(profile, "packages"),
        ["Nuplane:Setup:Feeds:0:Directory:Role"] = "Cache",
        ["Nuplane:Setup:Feeds:0:Directory:Watch"] = "false",
        ["Nuplane:FeedResolution:OfflineMode"] = "true",
        ["Nuplane:Convergence:Manifest:Enabled"] = "true",
        ["Nuplane:Convergence:Manifest:Path"] = manifest,
        ["Nuplane:LockFile:Mode"] = "Strict",
        ["Nuplane:LockFile:Path"] = Path.Combine(profile, "nuplane.lock.json"),
        ["Nuplane:LockFile:FailOnHashMismatch"] = "true",
        ["Nuplane:Reconciliation:StartupFailurePolicy"] = "FailHost"
    });
}
else
{
    builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Nuplane:LockFile:Path"] = Path.Combine(builder.Environment.ContentRootPath, ".nuplane", "nuplane.lock.json")
    });
}

builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
{
    ["Nuplane:Loading:Enabled"] = "true",
    ["Nuplane:Loading:DefaultLoadMode"] = "HostIntegrated"
});
var nuplane = builder.Configuration.GetSection("Nuplane");
builder.Services.AddNuplane(nuplane, options =>
{
    options.UseBasePath(builder.Environment.ContentRootPath);
    options.AddDirectoryFeedsFromConfiguration(nuplane);
    options.AutoloadPackages(nuplane.GetSection("Loading"));
});
builder.Services.AddCShellsAspNetCore(shells => shells
    .WithNuplaneFeatureDiscovery()
    .WithConfigurationProvider(builder.Configuration)
    .WithWebRouting(routing =>
    {
        routing.EnablePathRouting = true;
        routing.ExcludePaths = ["/health/live", "/health/ready"];
    }));

var app = builder.Build();
app.MapGet("/health/live", () => Results.Ok(new { status = "live" }));
app.MapGet("/health/ready", async (IShellRegistry registry, IRuntimeFeatureCatalog catalog,
    CancellationToken cancellationToken) =>
{
    var names = app.Configuration.GetSection("CShells:Shells").GetChildren().Select(shell => shell.Key).ToArray();
    try
    {
        var snapshot = await catalog.GetSnapshotAsync(cancellationToken);
        var available = snapshot.FeatureDescriptors.Select(feature => feature.Id)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            var blueprint = await registry.GetBlueprintAsync(name, cancellationToken)
                ?? throw new InvalidOperationException($"Shell '{name}' has no blueprint.");
            var settings = await blueprint.Blueprint.ComposeAsync(cancellationToken);
            var missing = settings.EnabledFeatures.Except(available, StringComparer.OrdinalIgnoreCase).ToArray();
            if (missing.Length > 0)
                throw new InvalidOperationException($"Shell '{name}' has unavailable features: {string.Join(", ", missing)}.");
            await registry.GetOrActivateAsync(name, cancellationToken);
        }
        return Results.Ok(new { status = "ready", shells = names });
    }
    catch (Exception error) when (!cancellationToken.IsCancellationRequested)
    {
        app.Logger.LogError(error, "A configured shell could not be activated");
        return Results.Json(new { status = "not-ready" }, statusCode: 503);
    }
});
app.MapShells();
await app.RunAsync();
return 0;
