// Run: dotnet run --project server/Rookery.Tests  (no framework, no network; openssl on PATH). Ported from
// test_agent.py phase by phase.
using Rookery;

if (args is ["child", ..])
    return Child.Run(args[1..]);

// before Config: .env only fills unset keys
foreach (var (key, value) in new[] { ("ROOKERY_HOME", Assert.Home), ("WEBHOOK_SECRET", "s3cr3t"), ("REPOS_ONLY", ""), ("PROVIDER", "claude"),
    ("OWN", "o, P "), ("AGENT_USER", "rookery-agent"), ("RUN_AS", ""), ("GH_TOKEN", "x"), ("ANTHROPIC_API_KEY", "x"), ("CLIENT_SECRET", "cs") })
    Environment.SetEnvironmentVariable(key, value);

PureTests.Run();
InfraTests.Run();
SteeringTests.Run();

foreach (var file in Directory.EnumerateFiles(Assert.Temp, "*", SearchOption.AllDirectories))
    File.SetAttributes(file, FileAttributes.Normal);   // git's objects are read-only, which Windows will not delete
Directory.Delete(Assert.Temp, true);
Console.WriteLine(Assert.Failed == 0 ? $"ok, {Assert.Passed} checks" : $"{Assert.Failed} FAILED, {Assert.Passed} passed");
return Assert.Failed == 0 ? 0 : 1;
