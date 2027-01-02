// Run: dotnet run --project server/Rookery.Tests  (no framework, no network; openssl on PATH). `run-as <user>` runs only the
// two-user check, which run-as.sh sets a container up for. `copilot [user]` and `opencode [user]` run only the check of that real CLI on PATH.
using Rookery;

if (args is ["child", ..])
    return Child.Run(args[1..]);

// before Config: .env only fills unset keys
foreach (var (key, value) in new[] { ("ROOKERY_HOME", Assert.Home), ("WEBHOOK_SECRET", "s3cr3t"), ("REPOS_ONLY", ""), ("REPOS_SKIP", ""), ("PROVIDER", "claude"),
    ("OWN", "o, P "), ("AGENT_USER", "rookery-agent"), ("RUN_AS", args is ["run-as" or "copilot" or "opencode", var user] ? user : ""), ("GH_TOKEN", "x"), ("ANTHROPIC_API_KEY", "x"), ("CLIENT_SECRET", "cs") })
    Environment.SetEnvironmentVariable(key, value);

_ = Sandbox.Real;   // before the first fake
if (args is ["run-as", ..])
{
    FlowTests.RunAs();
}
else if (args is ["copilot", ..])
{
    CopilotTests.Run();
}
else if (args is ["opencode", ..])
{
    OpenCodeTests.Run();
}
else
{
    PureTests.Run();
    InfraTests.Run();
    SteeringTests.Run();
    FlowTests.Run();
    WebhookTests.Run();
    WebTests.Run();
}

foreach (var file in Directory.EnumerateFiles(Assert.Temp, "*", SearchOption.AllDirectories))
    File.SetAttributes(file, FileAttributes.Normal);   // git's objects are read-only, which Windows will not delete
Directory.Delete(Assert.Temp, true);
Console.WriteLine(Assert.Failed == 0 ? $"ok, {Assert.Passed} checks" : $"{Assert.Failed} FAILED, {Assert.Passed} passed");
return Assert.Failed == 0 ? 0 : 1;
