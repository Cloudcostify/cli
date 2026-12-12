using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CostEstimationCli.Services.Providers;

/// <summary>Exports the current state of a Pulumi stack as JSON.</summary>
public interface IPulumiStackExporter
{
    Task<string> ExportAsync(string projectName, string stackName, CancellationToken cancellationToken = default);
}

/// <summary>
/// Runs <c>pulumi stack export</c> WITHOUT <c>--show-secrets</c>, so secret values stay encrypted (Pulumi secret
/// envelopes with ciphertext) and are never decrypted on this machine. The command runs in an empty temporary
/// directory that holds only a minimal <c>Pulumi.yaml</c> naming the project, the same context the previous
/// Automation API inline workspace used. Unlike that workspace it never creates a missing stack: it fails instead.
/// </summary>
public sealed class PulumiCliStackExporter : IPulumiStackExporter
{
    internal const string Executable = "pulumi";
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly Regex ProjectShape = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant);
    private static readonly Regex StackShape = new("^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$", RegexOptions.CultureInvariant);

    /// <summary>The exact arguments passed to pulumi; never contains --show-secrets.</summary>
    public static IReadOnlyList<string> Arguments(string stackName) =>
        ["stack", "export", "--stack", stackName, "--non-interactive"];

    public async Task<string> ExportAsync(string projectName, string stackName, CancellationToken cancellationToken = default)
    {
        if (!ProjectShape.IsMatch(projectName))
            throw new ArgumentException("The Pulumi project name is not valid.", nameof(projectName));
        if (!StackShape.IsMatch(stackName))
            throw new ArgumentException("The Pulumi stack name is not valid.", nameof(stackName));

        var workDir = Directory.CreateTempSubdirectory("cloudcostify-pulumi-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir.FullName, "Pulumi.yaml"),
                $"name: {projectName}\nruntime: dotnet\n", cancellationToken);

            var startInfo = new ProcessStartInfo(Executable)
            {
                WorkingDirectory = workDir.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in Arguments(stackName))
                startInfo.ArgumentList.Add(argument);

            using var process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("The pulumi CLI could not be started.");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(Timeout);

            // Drain both streams concurrently; draining only one can deadlock the child process.
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
                await Task.WhenAll(stdout, stderr);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("pulumi stack export did not finish in time.");
            }

            if (process.ExitCode != 0)
            {
                var detail = (await stderr).Trim();
                throw new InvalidOperationException(
                    $"pulumi stack export failed with exit code {process.ExitCode}: {(detail.Length > 300 ? detail[..300] : detail)}");
            }

            return await stdout;
        }
        finally
        {
            try { workDir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
