using System.Diagnostics;
using System.Text;

namespace Nuplane.ImageBuilder;

internal static class Command
{
    public static async Task<string> RunAsync(string file, IEnumerable<string> arguments, string directory,
        CancellationToken cancellationToken, IProgress<string>? progress = null)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {file}.");
        try
        {
            var output = CaptureAsync(process.StandardOutput, progress);
            var errors = CaptureAsync(process.StandardError, progress);
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(output, errors);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{file} exited with code {process.ExitCode}.\n{await output}\n{await errors}");
            return (await output).Trim();
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }

    public static async Task CleanDockerAsync(string directory, params string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await RunAsync("docker", arguments, directory, timeout.Token);
        }
        catch (Exception error) when (error is InvalidOperationException or OperationCanceledException)
        {
            // Cleanup should preserve the original build or verification failure.
        }
    }

    private static async Task<string> CaptureAsync(StreamReader reader, IProgress<string>? progress)
    {
        var output = new StringBuilder();
        while (await reader.ReadLineAsync() is { } line)
        {
            output.AppendLine(line);
            progress?.Report(line);
        }

        return output.ToString().TrimEnd();
    }
}
