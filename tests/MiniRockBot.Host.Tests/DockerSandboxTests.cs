using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using MiniRockBot.Kernel;
using MiniRockBot.Kernel.Workspace;

namespace MiniRockBot.Host.Tests;

/// <summary>
/// The real sandbox image, started by the launcher and used through the kernel's client.
/// Inconclusive without Docker.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class DockerSandboxTests
{
    private const string Image = "minirockbot-sandbox:test";

    private static string? _skip;
    private static string _workspace = null!;
    private static SandboxLauncher _launcher = null!;
    private static SandboxClient _sandbox = null!;

    [ClassInitialize]
    public static async Task StartAsync(TestContext context)
    {
        var root = FindRepositoryRoot();
        if ((await RunAsync("docker", "version")).ExitCode != 0)
        {
            _skip = "Docker is not available.";
            return;
        }

        var build = await RunAsync("docker", "build", "-q", "-t", Image, "-f", Path.Combine(root, "src", "MiniRockBot.Sandbox", "Dockerfile"), root);
        Assert.AreEqual(0, build.ExitCode, build.Output);

        _workspace = Path.Combine(Path.GetTempPath(), "minirockbot-docker-tests", Guid.NewGuid().ToString("N"));
        var connection = new SandboxConnection();
        _launcher = new SandboxLauncher(
            new SandboxSettings { Image = Image, ContainerName = "minirockbot-sandbox-test-" + Guid.NewGuid().ToString("N")[..8], WorkspaceDirectory = _workspace },
            new KernelOptions(),
            connection,
            NullLogger<SandboxLauncher>.Instance);
        await _launcher.StartAsync(CancellationToken.None);
        _sandbox = new SandboxClient(new HttpClient(), connection);
    }

    [ClassCleanup]
    public static async Task StopAsync()
    {
        if (_launcher is not null)
            await _launcher.StopAsync(CancellationToken.None);
    }

    [TestInitialize]
    public void Init()
    {
        if (_skip is not null)
            Assert.Inconclusive(_skip);
    }

    [TestMethod]
    public async Task Commands_RunAsANonRootUser_WithTheExpectedTools()
    {
        var result = await _sandbox.ExecAsync("id -u; python3 --version; git --version; pwd", null, 30, CancellationToken.None);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        var lines = result.Stdout.Split('\n');
        Assert.AreNotEqual("0", lines[0]);
        StringAssert.StartsWith(lines[1], "Python 3");
        Assert.AreEqual("/work", lines[3]);
    }

    [TestMethod]
    public async Task AFileWrittenThroughTheApi_IsInTheHostWorkspace_AndVisibleToCommands()
    {
        await _sandbox.WriteFileAsync("memory/fact.md", "blue\n", CancellationToken.None);

        var result = await _sandbox.ExecAsync("cat memory/fact.md", null, 30, CancellationToken.None);

        Assert.AreEqual("blue\n", result.Stdout);
        Assert.AreEqual("blue\n", await File.ReadAllTextAsync(Path.Combine(_workspace, "memory", "fact.md")));
        Assert.AreEqual("blue\n", await _sandbox.ReadFileAsync("/work/memory/fact.md", CancellationToken.None));
    }

    [TestMethod]
    public async Task TimeoutsAndLongOutput_WorkInTheContainer()
    {
        var slow = await _sandbox.ExecAsync("sleep 30", null, 1, CancellationToken.None);
        var loud = await _sandbox.ExecAsync("seq 1 20000", null, 30, CancellationToken.None);

        Assert.IsTrue(slow.TimedOut);
        Assert.IsNotNull(loud.StdoutPath);
        StringAssert.EndsWith(loud.Stdout, "20000\n");
    }

    [TestMethod]
    public async Task CommandsCannotSeeTheToken_AndTheApiRefusesEscapes()
    {
        var env = await _sandbox.ExecAsync("env", null, 30, CancellationToken.None);

        Assert.DoesNotContain("Sandbox__Token", env.Stdout);
        Assert.DoesNotContain("MINIROCKBOT_COMMAND", env.Stdout);
        var args = await _sandbox.ExecAsync("echo \"[$#][$1][$2]\"", null, 30, CancellationToken.None);
        Assert.AreEqual("[0][][]\n", args.Stdout);
        await Assert.ThrowsExactlyAsync<SandboxException>(() => _sandbox.ReadFileAsync("../etc/passwd", CancellationToken.None));
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "MiniRockBot.slnx")))
                return dir.FullName;
        }
        throw new InvalidOperationException("The repository root was not found.");
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string file, params string[] args)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        try
        {
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            return (process.ExitCode, await output + await error);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}
