const string installTarget = "Install-Kanata-Simulator";
const string testTarget = "Test";
const string desktopSmokeTarget = "DesktopSmoke";
const string allTarget = "All";
const string kanataV1_11_0Revision =
    "4e6bec4d52d044bd13cfa01cea4e02dc2d246c65";

var target = Argument("target", allTarget);

Task(installTarget)
    .Does(() =>
{
    var destination = MakeAbsolute(
        Directory("./artifacts/tools/kanata-sim"));
    var exitCode = StartProcess(
        "cargo",
        new ProcessSettings
        {
            Arguments = new ProcessArgumentBuilder()
                .Append("install")
                .Append("--git")
                .Append("https://github.com/jtroo/kanata.git")
                .Append("--rev")
                .Append(kanataV1_11_0Revision)
                .Append("--locked")
                .Append("--root")
                .AppendQuoted(destination.FullPath)
                .Append("kanata-sim"),
        });

    if (exitCode != 0)
    {
        throw new InvalidOperationException(
            $"Kanata simulator installation failed with exit code {exitCode}.");
    }

    var simulator = destination.CombineWithFilePath(
        "bin/kanata_simulated_input.exe");
    if (!FileExists(simulator))
    {
        throw new InvalidOperationException(
            $"Kanata simulator was not installed at '{simulator}'.");
    }

    Information("Kanata simulator: {0}", simulator);
});

Task(testTarget)
    .IsDependentOn(installTarget)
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
                .Append("Release"),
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
    var resultsDirectory = MakeAbsolute(Directory("./artifacts/desktop-smoke"));
    EnsureDirectoryExists(resultsDirectory);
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
                .Append("--report-xunit")
                .Append("--report-xunit-filename").AppendQuoted("results.xml"),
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