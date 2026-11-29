using System.ComponentModel;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using Nuplane.ImageBuilder;

const string planUsage = "nuplane-image plan <recipe.json> [--lock <file>]";
const string buildUsage = "nuplane-image build <recipe.json> --tag <image:tag> [--lock <file>]";
const string verifyUsage = "nuplane-image verify <image:tag>";

if (args is [] or ["--help"] or ["-h"])
{
    Usage();
    return 0;
}

if (args is ["--version"])
{
    var assembly = Assembly.GetExecutingAssembly();
    var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    Console.WriteLine(version?.Split('+', 2)[0] ?? assembly.GetName().Version?.ToString());
    return 0;
}

if (args is [var command, "--help" or "-h"])
{
    var usage = command switch
    {
        "plan" => planUsage,
        "build" => buildUsage,
        "verify" => verifyUsage,
        _ => null
    };
    if (usage is not null)
    {
        Console.WriteLine(usage);
        return 0;
    }
}

using var cancellation = new CancellationTokenSource();
using var termination = OperatingSystem.IsWindows() ? null :
    PosixSignalRegistration.Create(PosixSignal.SIGTERM, signal =>
    {
        signal.Cancel = true;
        cancellation.Cancel();
    });
Console.CancelKeyPress += (_, eventArgs) =>
{
    eventArgs.Cancel = true;
    cancellation.Cancel();
};

var builder = new ImageProfileBuilder();
try
{
    switch (args)
    {
        case ["plan", var recipe, ..]:
        {
            var options = ParseOptions(args[2..], "--lock");
            var plan = await builder.PlanAsync(recipe, LockPath(recipe, options), cancellation.Token);
            Print(plan);
            break;
        }
        case ["build", var recipe, ..]:
        {
            var options = ParseOptions(args[2..], "--tag", "--lock");
            if (!options.TryGetValue("--tag", out var tag))
                throw new ArgumentException("The build command requires --tag.");
            var result = await builder.BuildAsync(recipe, LockPath(recipe, options), tag, new ConsoleProgress(), cancellation.Token);
            Print(result);
            break;
        }
        case ["verify", var image]:
            await builder.VerifyAsync(image, TimeSpan.FromMinutes(1), cancellation.Token);
            Print(new { image, status = "healthy", network = "none" });
            break;
        default:
            Usage();
            return 2;
    }

    return 0;
}
catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
{
    Console.Error.WriteLine("Operation cancelled.");
    return 130;
}
catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or
    JsonException or Win32Exception or TimeoutException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static Dictionary<string, string> ParseOptions(string[] words, params string[] accepted)
{
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < words.Length; index += 2)
    {
        var option = words[index];
        if (!accepted.Contains(option) || index + 1 >= words.Length || words[index + 1].StartsWith("--") ||
            !options.TryAdd(option, words[index + 1]))
            throw new ArgumentException($"Invalid option '{option}'.");
    }
    return options;
}

static string LockPath(string recipe, Dictionary<string, string> options)
    => options.GetValueOrDefault("--lock", Path.ChangeExtension(recipe, ".lock.json"));

static void Print<T>(T value)
    => Console.WriteLine(JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

static void Usage()
{
    Console.WriteLine("Nuplane Image Builder");
    Console.WriteLine($"  {planUsage}");
    Console.WriteLine($"  {buildUsage}");
    Console.WriteLine($"  {verifyUsage}");
    Console.WriteLine("  nuplane-image --version");
}

internal sealed class ConsoleProgress : IProgress<string>
{
    public void Report(string value) => Console.Error.WriteLine(value);
}
