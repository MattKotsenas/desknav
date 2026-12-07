const string testTarget = "Test";
const string desktopSmokeTarget = "DesktopSmoke";
const string allTarget = "All";

var target = Argument("target", allTarget);

Task(testTarget)
    .Does(() =>
{
    var exitCode = StartProcess(
        "dotnet",
        new ProcessSettings
        {
            Arguments = new ProcessArgumentBuilder()
                .Append("test")
                .Append("--solution")
                .AppendQuoted("desknav.slnx")
                .Append("--configuration")
                .Append("Release")
                .Append("--report-xunit-trx"),
        });

    if (exitCode != 0)
    {
        throw new InvalidOperationException(
            $"Tests failed with exit code {exitCode}.");
    }
});

Task(desktopSmokeTarget)
    .Does(() =>
{
    var resultsDirectory = MakeAbsolute(Directory("./artifacts/test-results/desktop-smoke"));
    var arguments = new ProcessArgumentBuilder()
        .Append("test")
        .Append("--project")
        .AppendQuoted("tests/Desknav.App.Tests/Desknav.App.Tests.csproj")
        .Append("--configuration")
        .Append("Release");
    if (Argument("no-build", false))
    {
        arguments.Append("--no-build");
    }

    var exitCode = StartProcess(
        "dotnet",
        new ProcessSettings
        {
            Arguments = arguments
                .Append("--explicit").Append("only")
                .Append("--filter-trait").AppendQuoted("Category=DesktopSmoke")
                .Append("--parallel").Append("none")
                .Append("--minimum-expected-tests").Append("1")
                .Append("--results-directory").AppendQuoted(resultsDirectory.FullPath)
                .Append("--report-xunit-trx")
                .Append("--report-xunit-trx-filename").AppendQuoted("desktop-smoke.trx"),
            EnvironmentVariables = new Dictionary<string, string>
            {
                ["DESKNAV_DESKTOP_SMOKE_ARTIFACTS"] = resultsDirectory.FullPath,
            },
        });

    if (exitCode != 0)
    {
        throw new InvalidOperationException($"Desktop smoke tests failed with exit code {exitCode}.");
    }
});

Task(allTarget)
    .IsDependentOn(testTarget);

RunTarget(target);