using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http.Features;
using Nuplane.ImageBuilder.Web;

var builder = WebApplication.CreateBuilder(args);
var port = builder.Configuration.GetValue("NUPLANE_WORKBENCH_PORT", 5187);
if (port is < 1 or > 65535)
    throw new InvalidOperationException("Choose a valid NUPLANE_WORKBENCH_PORT.");
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Loopback, port);
    server.Limits.MaxRequestBodySize = 70 * 1024 * 1024;
});
builder.Services.Configure<FormOptions>(options => options.MultipartBodyLengthLimit = 68 * 1024 * 1024);
builder.Services.AddSingleton<Workbench>();
builder.Services.AddHttpClient<PackageSources>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(12);
    client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("NuplaneImageBuilder", "1"));
});

var app = builder.Build();
var workbench = app.Services.GetRequiredService<Workbench>();
app.Lifetime.ApplicationStopping.Register(workbench.Shutdown);
app.Use(async (context, next) =>
{
    var request = context.Request;
    if (request.Host.Host is not ("127.0.0.1" or "localhost") ||
        (request.Path.StartsWithSegments("/api") && request.Headers["X-Nuplane-Workbench"] != "1"))
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }

    try
    {
        await next(context);
    }
    catch (Exception error) when (error is BadHttpRequestException or ArgumentException or InvalidOperationException or
                                  IOException or HttpRequestException or System.Text.Json.JsonException ||
                                  error is OperationCanceledException && !request.HttpContext.RequestAborted.IsCancellationRequested)
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        await context.Response.WriteAsJsonAsync(new { error = error.Message });
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();
var api = app.MapGroup("/api");
api.MapGet("/example", (Workbench workbench) => workbench.Example);
api.MapGet("/sources/search", async (string? feed, string? query, PackageSources sources, CancellationToken token) =>
    await sources.SearchAsync(feed, query, token));
api.MapGet("/workspaces/{workspace:guid}/uploads", (Guid workspace, Workbench workbench) =>
    workbench.Uploads(workspace));
api.MapPost("/workspaces/{workspace:guid}/uploads", async (Guid workspace, HttpRequest request, Workbench workbench, CancellationToken token) =>
{
    var form = await request.ReadFormAsync(token);
    if (form.Files.Count != 1)
        throw new ArgumentException("Upload one .nupkg archive per request.");
    return await workbench.UploadAsync(workspace, form.Files[0], token);
});
api.MapPost("/workspaces/{workspace:guid}/plan", (Guid workspace, ProfileDraft profile, Workbench workbench) =>
    workbench.StartPlan(workspace, profile));
api.MapGet("/jobs/{id:guid}", (Guid id, Workbench workbench) =>
    workbench.Find(id) is { } job ? Results.Ok(job.Snapshot()) : Results.NotFound());
api.MapPost("/jobs/{id:guid}/build", (Guid id, Workbench workbench) => workbench.StartBuild(id));
api.MapPost("/jobs/{id:guid}/cancel", (Guid id, Workbench workbench) => workbench.Cancel(id));
api.MapGet("/jobs/{id:guid}/export", (Guid id, Workbench workbench) =>
    Results.File(workbench.Export(id), "application/zip", "nuplane-profile.zip"));
api.MapPost("/jobs/{id:guid}/run", async (Guid id, Workbench workbench, CancellationToken token) =>
    await workbench.RunExampleAsync(id, token));
api.MapPost("/jobs/{id:guid}/stop", async (Guid id, Workbench workbench, CancellationToken token) =>
    await workbench.StopExampleAsync(id, token));
app.Run();
