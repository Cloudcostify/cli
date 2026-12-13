using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CostEstimationCli.Services.Providers;

/// <summary>Why a stack export failed. Each value has a stable error code and an actionable message.</summary>
public enum PulumiExportFailure
{
    PulumiNotInstalled,
    NotLoggedIn,
    StackNotFound,
    SecretsProviderUnavailable,
    TimedOut,
    ExportFailed
}

/// <summary>
/// A failed stack export. The message is fixed per <see cref="Failure"/> and never contains pulumi's own output, which
/// can include backend URLs, organisation names, file paths or other details of the user's environment.
/// </summary>
public sealed class PulumiExportException(PulumiExportFailure failure, string message, int? exitCode = null)
    : InvalidOperationException(message)
{
    public PulumiExportFailure Failure { get; } = failure;
    public int? ExitCode { get; } = exitCode;

    /// <summary>A stable code for scripts and support, for example PULUMI_STACK_NOT_FOUND.</summary>
    public string ErrorCode => Failure switch
    {
        PulumiExportFailure.PulumiNotInstalled => "PULUMI_NOT_INSTALLED",
        PulumiExportFailure.NotLoggedIn => "PULUMI_NOT_LOGGED_IN",
        PulumiExportFailure.StackNotFound => "PULUMI_STACK_NOT_FOUND",
        PulumiExportFailure.SecretsProviderUnavailable => "PULUMI_SECRETS_PROVIDER_UNAVAILABLE",
        PulumiExportFailure.TimedOut => "PULUMI_EXPORT_TIMEOUT",
        _ => "PULUMI_EXPORT_FAILED"
    };
}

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
    internal const string DefaultExecutable = "pulumi";
    private readonly string _executable;
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(5);
    private static readonly Regex ProjectShape = new("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$", RegexOptions.CultureInvariant);
    private static readonly Regex StackShape = new("^[A-Za-z0-9][A-Za-z0-9._/-]{0,199}$", RegexOptions.CultureInvariant);

    /// <summary>The exact arguments passed to pulumi; never contains --show-secrets.</summary>
    public PulumiCliStackExporter() : this(DefaultExecutable)
    {
    }

    /// <summary>For tests: run another executable instead of pulumi.</summary>
    internal PulumiCliStackExporter(string executable) => _executable = executable;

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

            var startInfo = new ProcessStartInfo(_executable)
            {
                WorkingDirectory = workDir.FullName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var argument in Arguments(stackName))
                startInfo.ArgumentList.Add(argument);

            Process? started;
            try
            {
                started = Process.Start(startInfo);
            }
            catch (System.ComponentModel.Win32Exception)
            {
                started = null;
            }
            using var process = started ?? throw new PulumiExportException(PulumiExportFailure.PulumiNotInstalled,
                "The pulumi CLI was not found on PATH. Install Pulumi (https://www.pulumi.com/docs/install/) and try again.");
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
                if (cancellationToken.IsCancellationRequested)
                    throw;
                throw new PulumiExportException(PulumiExportFailure.TimedOut,
                    $"pulumi stack export did not finish within {Timeout.TotalMinutes:0} minutes. Check that the Pulumi backend is reachable and try again.");
            }

            if (process.ExitCode != 0)
                throw Failed(Classify(await stderr), process.ExitCode, projectName, stackName);

            return await stdout;
        }
        finally
        {
            try { workDir.Delete(recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    // HTTP 401 only as a status: "[401]", "HTTP 401", "status 401", "status code: 401", "status=401" or "401 unauthorized".
    // A 401 inside an ID, address, number or path is not a status code.
    private static readonly Regex Http401 = new(@"\[401\]|\b(?:http|status(?: code)?)\s*[:=]?\s*401\b|\b401 unauthorized\b",
        RegexOptions.CultureInvariant);

    /// <summary>
    /// Maps pulumi's error output to a failure kind. The output itself is only inspected here and then discarded: it is
    /// never put into an exception, a log line or the console.
    /// </summary>
    internal static PulumiExportFailure Classify(string stderr)
    {
        var text = stderr.ToLowerInvariant();
        if (text.Contains("no stack named") || (text.Contains("stack") && text.Contains("not found")))
            return PulumiExportFailure.StackNotFound;
        if (text.Contains("pulumi login") || text.Contains("not logged in") || text.Contains("pulumi_access_token")
            || Http401.IsMatch(text) || text.Contains("unauthorized"))
            return PulumiExportFailure.NotLoggedIn;
        if (text.Contains("passphrase") || text.Contains("secrets manager") || text.Contains("secrets provider"))
            return PulumiExportFailure.SecretsProviderUnavailable;
        return PulumiExportFailure.ExportFailed;
    }

    private static PulumiExportException Failed(PulumiExportFailure failure, int exitCode, string projectName, string stackName) =>
        new(failure, failure switch
        {
            PulumiExportFailure.StackNotFound =>
                $"The Pulumi stack '{stackName}' of project '{projectName}' was not found. Check CLOUDCOSTIFY_PULUMI_PROJECT_STACK_NAME "
                + "and the stacks listed by `pulumi stack ls`.",
            PulumiExportFailure.NotLoggedIn =>
                "Pulumi is not logged in to the stack's backend. Run `pulumi login`, or set PULUMI_ACCESS_TOKEN or PULUMI_BACKEND_URL, and try again.",
            PulumiExportFailure.SecretsProviderUnavailable =>
                "Pulumi could not open the stack's secrets provider. Make sure the provider is configured for this stack "
                + "(for a passphrase provider, set PULUMI_CONFIG_PASSPHRASE or PULUMI_CONFIG_PASSPHRASE_FILE) and try again.",
            _ =>
                $"pulumi stack export failed with exit code {exitCode}. Run `pulumi stack export --stack {stackName}` yourself to see pulumi's own message."
        }, exitCode);
}
