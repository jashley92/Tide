using System.Diagnostics;
using AwesomeAssertions;

namespace Tide.UnitTests;

/// <summary>
/// tools/new-migration.ps1 and its .sh twin add a migration to both sets (SQLite, SQL Server) under one name, with
/// TIDE_MIGRATIONS_PROVIDER set for the SQL Server one only, then run CI's "no un-migrated model changes" check. Run here
/// against a stand-in dotnet on the PATH that records each call and the variable it saw.
/// </summary>
public class NewMigrationScriptTests
{
    private static string Tools => Path.Combine(DeployScriptTests.RepoRoot(), "tools");

    private const string SqliteAdd = "ef migrations add AddFlash --project src/Tide.Infrastructure --startup-project src/Tide.Web --context AppDbContext --output-dir Persistence/Migrations";
    private const string SqlServerAdd = "ef migrations add AddFlash --project src/Tide.Migrations.SqlServer --startup-project src/Tide.Web --context AppDbContext --output-dir Migrations";
    private const string SqlServerCheck = "ef migrations has-pending-model-changes --no-build --project src/Tide.Migrations.SqlServer --startup-project src/Tide.Web --context AppDbContext";
    private const string SqliteCheck = "ef migrations has-pending-model-changes --no-build --project src/Tide.Infrastructure --startup-project src/Tide.Web --context AppDbContext";

    // Each call as "<TIDE_MIGRATIONS_PROVIDER>;<arguments>".
    private static readonly string[] Expected =
    [
        ";tool restore",
        ";" + SqliteAdd,
        "SqlServer;" + SqlServerAdd,
        "SqlServer;" + SqlServerCheck,
        ";" + SqliteCheck,
    ];

    /// <summary>A folder holding a stand-in dotnet that appends each call to calls.log, and fails a call naming
    /// <paramref name="failOn"/>.</summary>
    private static string FakeDotnet(string? failOn = null)
    {
        var dir = Directory.CreateTempSubdirectory("tide-new-migration-").FullName;
        var log = Path.Combine(dir, "calls.log");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(Path.Combine(dir, "dotnet.cmd"),
                "@echo off\r\n" +
                "if defined TIDE_MIGRATIONS_PROVIDER (set \"p=%TIDE_MIGRATIONS_PROVIDER%\") else (set \"p=\")\r\n" +
                $">>\"{log}\" echo %p%;%*\r\n" +
                (failOn is null ? "" : $"echo %*| findstr /c:\"{failOn}\" >nul && exit /b 1\r\n") +
                "exit /b 0\r\n");
        }
        else
        {
            var file = Path.Combine(dir, "dotnet");
            File.WriteAllText(file,
                "#!/bin/sh\n" +
                $"echo \"${{TIDE_MIGRATIONS_PROVIDER:-}};$*\" >> '{log}'\n" +
                (failOn is null ? "" : $"case \"$*\" in *'{failOn}'*) exit 1;; esac\n") +
                "exit 0\n");
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return dir;
    }

    private static string[] Calls(string dir) =>
        File.Exists(Path.Combine(dir, "calls.log")) ? [.. File.ReadAllLines(Path.Combine(dir, "calls.log")).Select(l => l.Trim())] : [];

    /// <summary>Runs <paramref name="command"/> in PowerShell with the stand-in first on the PATH and the variable set
    /// beforehand (a leftover the script must not use for the SQLite set).</summary>
    private static (int Exit, string Output) RunPowerShell(string fake, string command)
    {
        var shell = OperatingSystem.IsWindows() ? "powershell.exe" : "pwsh";
        var psi = new ProcessStartInfo(shell, ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command])
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            WorkingDirectory = Path.GetTempPath(),
        };
        psi.Environment["PATH"] = fake + Path.PathSeparator + psi.Environment["PATH"];
        psi.Environment["TIDE_MIGRATIONS_PROVIDER"] = "SqlServer";
        using var p = Process.Start(psi)!;
        var stderr = p.StandardError.ReadToEndAsync();
        var stdout = p.StandardOutput.ReadToEnd();
        p.WaitForExit(120_000).Should().BeTrue();
        return (p.ExitCode, stdout + stderr.Result);
    }

    private static string Script => Path.Combine(Tools, "new-migration.ps1").Replace("'", "''");

    [Fact]
    public void ThePowerShellScript_AddsBothMigrations_ThenChecks_AndLeavesTheVariableCleared()
    {
        var fake = FakeDotnet();
        var (exit, output) = RunPowerShell(fake, $"& '{Script}' -Name AddFlash; \"exit=$LASTEXITCODE\"; \"left=[$env:TIDE_MIGRATIONS_PROVIDER]\"");

        exit.Should().Be(0, output);
        Calls(fake).Should().Equal(Expected, "the SQLite set without the variable (even one left set), the SQL Server set with it");
        output.Should().Contain("exit=0").And.Contain("left=[]", "the variable doesn't outlive the script in the caller's session");
    }

    [Fact]
    public void ThePowerShellScript_StopsAtAFailedStep_AndStillClearsTheVariable()
    {
        var fake = FakeDotnet(failOn: "src/Tide.Migrations.SqlServer --startup-project src/Tide.Web --context AppDbContext --output-dir");
        var (_, output) = RunPowerShell(fake, $"try {{ & '{Script}' -Name AddFlash }} catch {{ \"failed: $_\" }}; \"left=[$env:TIDE_MIGRATIONS_PROVIDER]\"");

        output.Should().Contain("failed:").And.Contain("left=[]");
        Calls(fake).Should().Equal(Expected.Take(3), "nothing runs after the step that failed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Add Flash")]
    [InlineData("1stMigration")]
    [InlineData("Add;Flash")]
    public void ThePowerShellScript_RefusesANameThatIsntAClassName_BeforeRunningAnything(string name)
    {
        var fake = FakeDotnet();
        var (_, output) = RunPowerShell(fake, $"try {{ & '{Script}' -Name '{name}' }} catch {{ \"failed: $_\" }}");

        output.Should().Contain("failed:");
        Calls(fake).Should().BeEmpty();
    }

    [Fact]
    public void TheShellScript_RunsTheSameCalls_AndRefusesABadName()
    {
        // The .sh twin runs where bash is the shell: CI's Linux runner, a Mac.
        if (OperatingSystem.IsWindows()) return;
        var script = Path.Combine(Tools, "new-migration.sh");

        (int, string) Bash(string fake, string name)
        {
            var psi = new ProcessStartInfo("bash", [script, name]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            psi.Environment["PATH"] = fake + Path.PathSeparator + psi.Environment["PATH"];
            psi.Environment["TIDE_MIGRATIONS_PROVIDER"] = "SqlServer";
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(120_000).Should().BeTrue();
            return (p.ExitCode, output);
        }

        var fake = FakeDotnet();
        var (exit, output) = Bash(fake, "AddFlash");
        exit.Should().Be(0, output);
        Calls(fake).Should().Equal(Expected);

        var refused = FakeDotnet();
        Bash(refused, "Add Flash").Item1.Should().NotBe(0);
        Calls(refused).Should().BeEmpty();

        var failing = FakeDotnet(failOn: "src/Tide.Migrations.SqlServer --startup-project src/Tide.Web --context AppDbContext --output-dir");
        Bash(failing, "AddFlash").Item1.Should().NotBe(0);
        Calls(failing).Should().Equal(Expected.Take(3));
    }
}
