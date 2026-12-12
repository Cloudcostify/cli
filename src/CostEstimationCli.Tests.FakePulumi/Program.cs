// Test-only stand-in for `pulumi stack export`. Records how it was called and prints a prepared export:
// the encrypted form normally, the decrypted form only when --show-secrets is passed (as the real CLI does).
var log = Environment.GetEnvironmentVariable("FAKE_PULUMI_CALL_LOG");
if (!string.IsNullOrEmpty(log))
{
    var projectFile = Path.Combine(Environment.CurrentDirectory, "Pulumi.yaml");
    var project = File.Exists(projectFile) ? File.ReadAllText(projectFile).Replace("\n", "\\n") : "<none>";
    File.AppendAllText(log, string.Join('\u001f', args) + "\u001e" + project + "\n");
}

if (args is not ["stack", "export", ..])
{
    Console.Error.WriteLine("fake pulumi: unsupported command");
    return 2;
}

var export = args.Contains("--show-secrets")
    ? Environment.GetEnvironmentVariable("FAKE_PULUMI_EXPORT_DECRYPTED")
    : Environment.GetEnvironmentVariable("FAKE_PULUMI_EXPORT");
Console.Out.Write(File.ReadAllText(export!));
return 0;
