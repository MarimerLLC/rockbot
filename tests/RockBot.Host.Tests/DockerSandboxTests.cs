using System.Diagnostics;
using System.Security.Cryptography;
using RockBot.Kernel.Workspace;

namespace RockBot.Host.Tests;

/// <summary>
/// The real sandbox image, started here as Compose would start it, and used through the kernel's
/// client. Inconclusive without Docker.
/// </summary>
[TestClass]
[DoNotParallelize]
public sealed class DockerSandboxTests
{
    private const string Image = "rockbot-sandbox:test";

    private static string? _skip;
    private static string _workspace = null!;
    private static string? _container;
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

        var build = await RunAsync("docker", "build", "-q", "-t", Image, "-f", Path.Combine(root, "src", "RockBot.Sandbox", "Dockerfile"), root);
        Assert.AreEqual(0, build.ExitCode, build.Output);

        _workspace = Path.Combine(Path.GetTempPath(), "rockbot-docker-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_workspace);
        _container = "rockbot-sandbox-test-" + Guid.NewGuid().ToString("N")[..8];
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        List<string> run = ["run", "-d", "--name", _container, "-p", "127.0.0.1::8080", "-v", $"{_workspace}:/work", "-e", "Sandbox__Token"];
        if (OperatingSystem.IsLinux())
        {
            // A bind mount keeps the host's owner, so run as the test's user (CI runs as non-root).
            var user = (await RunAsync("id", "-u")).Output.Trim();
            var group = (await RunAsync("id", "-g")).Output.Trim();
            run.AddRange(["--user", $"{user}:{group}", "-e", "HOME=/tmp"]);
        }
        run.Add(Image);
        // The token travels in the docker CLI's environment, not on its command line.
        var started = await RunAsync("docker", [.. run], ("Sandbox__Token", token));
        Assert.AreEqual(0, started.ExitCode, started.Output);

        var port = (await RunAsync("docker", "port", _container, "8080/tcp")).Output
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .First(l => l.StartsWith("127.0.0.1:", StringComparison.Ordinal));
        var connection = new SandboxConnection { BaseAddress = new Uri($"http://{port}/"), Token = token };
        _sandbox = new SandboxClient(new HttpClient(), connection);

        using var http = new HttpClient();
        for (var i = 0; ; i++)
        {
            try
            {
                if ((await http.GetAsync(new Uri(connection.BaseAddress, "health"))).IsSuccessStatusCode)
                    break;
            }
            catch (HttpRequestException)
            {
            }
            if (i >= 120)
                Assert.Fail("The sandbox did not become healthy in 30 seconds.");
            await Task.Delay(250);
        }
    }

    [ClassCleanup]
    public static async Task StopAsync()
    {
        if (_container is not null)
            await RunAsync("docker", "rm", "-f", _container);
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
        Assert.DoesNotContain("ROCKBOT_COMMAND", env.Stdout);
        var args = await _sandbox.ExecAsync("echo \"[$#][$1][$2]\"", null, 30, CancellationToken.None);
        Assert.AreEqual("[0][][]\n", args.Stdout);
        await Assert.ThrowsExactlyAsync<SandboxException>(() => _sandbox.ReadFileAsync("../etc/passwd", CancellationToken.None));
    }

    [TestMethod]
    public async Task APdfPage_RendersToAPng()
    {
        await _sandbox.WriteFileAsync("render.py", """
            from reportlab.pdfgen.canvas import Canvas
            import pypdfium2
            canvas = Canvas("page.pdf", pagesize=(612, 792))
            canvas.setFillColorRGB(1, 0, 0)
            canvas.rect(100, 100, 400, 500, stroke=0, fill=1)
            canvas.save()
            page = pypdfium2.PdfDocument("page.pdf")[0]
            image = page.render(scale=1500 / max(page.get_size())).to_pil()
            image.save("page.png")
            print(image.size, image.convert("RGB").getpixel((image.width // 2, image.height // 2)))
            """, CancellationToken.None);

        var result = await _sandbox.ExecAsync("python3 render.py && file page.png", null, 60, CancellationToken.None);

        Assert.AreEqual(0, result.ExitCode, result.Stderr);
        StringAssert.Contains(result.Stdout, "1500) (255, 0, 0)");
        StringAssert.Contains(result.Stdout, "PNG image data");
    }

    [TestMethod]
    public async Task PagesOfAPdf_AreTakenOutForTheModel()
    {
        await _sandbox.WriteFileAsync("long.py", """
            import random
            from PIL import Image
            from reportlab.lib.pdfencrypt import StandardEncryption
            from reportlab.lib.utils import ImageReader
            from reportlab.pdfgen.canvas import Canvas
            # Encrypted, but it opens without a password, as a PDF that may not be printed does.
            canvas = Canvas("it's long.pdf", pagesize=(612, 792), encrypt=StandardEncryption("", "owner", canPrint=0, strength=128))
            for n in range(1, 61):
                canvas.bookmarkPage(f"p{n}")
                canvas.drawString(100, 700, f"This is page {n}.")
                # Each page links to the next, which must not bring that page along, and all are over 8 MB.
                if n < 60:
                    canvas.linkRect("", f"p{n + 1}", (100, 100, 200, 120))
                noise = Image.frombytes("RGB", (250, 250), random.randbytes(250 * 250 * 3))
                canvas.drawImage(ImageReader(noise), 100, 200, 300, 300)
                canvas.showPage()
            canvas.save()
            """, CancellationToken.None);
        Assert.AreEqual(0, (await _sandbox.ExecAsync("python3 long.py", null, 60, CancellationToken.None)).ExitCode);
        var read = Kernel.Workspace.WorkspaceTools.Create(_sandbox, new Kernel.ModelCatalog(
            [new Kernel.ModelEntry("test", null!, 100_000, Inputs: Kernel.ModelInputs.Pdfs)])).Single(t => t.Name == "read");
        var attached = new List<Kernel.ToolAttachment>();
        async Task<string> Read(string? pages) => (await read.InvokeAsync(new Microsoft.Extensions.AI.AIFunctionArguments(
            new Dictionary<string, object?> { ["path"] = "it's long.pdf", ["pages"] = pages })
        {
            Context = new Dictionary<object, object?>
            {
                [Kernel.ToolSet.SessionKey] = new Kernel.Store.SessionInfo("s1", "user", null, "test", DateTimeOffset.UtcNow, null),
                [Kernel.ToolSet.AttachmentsKey] = attached,
            },
        }))!.ToString()!;

        StringAssert.StartsWith(await Read(null), "it's long.pdf is a PDF of 60 pages, and you can look at 12 at a time.");
        StringAssert.Contains(await Read("58-70,2"), "pages 2,58-60 of 60");

        Assert.IsLessThan(2_000_000, attached.Single().Bytes.Length, "four pages, not the pages they link to");
        await _sandbox.WriteBytesAsync("part.pdf", attached.Single().Bytes, CancellationToken.None);
        var text = await _sandbox.ExecAsync(
            "python3 -c 'import pypdf; print([p.extract_text().strip() for p in pypdf.PdfReader(\"part.pdf\").pages])'; ls .out/pages-* 2>/dev/null",
            null, 60, CancellationToken.None);
        Assert.AreEqual("['This is page 2.', 'This is page 58.', 'This is page 59.', 'This is page 60.']", text.Stdout.Trim());
    }

    [TestMethod]
    public async Task OldOfficeFiles_ConvertToOnesTheLibrariesRead_AndToPdf_SeveralAtOnce()
    {
        await _sandbox.WriteFileAsync("office.py", """
            import docx, openpyxl, pptx
            document = docx.Document(); document.add_paragraph("from Word"); document.save("a.docx")
            book = openpyxl.Workbook(); book.active["A1"] = "from Excel"; book.save("b.xlsx")
            deck = pptx.Presentation(); deck.slides.add_slide(deck.slide_layouts[0]).shapes.title.text = "from PowerPoint"; deck.save("c.pptx")
            """, CancellationToken.None);
        var made = await _sandbox.ExecAsync(
            "python3 office.py && soffice --headless --convert-to doc a.docx && soffice --headless --convert-to xls b.xlsx && " +
            "soffice --headless --convert-to ppt c.pptx && rm a.docx b.xlsx c.pptx", null, 120, CancellationToken.None);
        Assert.AreEqual(0, made.ExitCode, made.Stderr);

        // At once, as the model's parallel tool calls run them.
        var results = await Task.WhenAll(new[] { "docx a.doc", "xlsx b.xls", "pptx c.ppt", "pdf a.doc", "pdf c.ppt" }
            .Select(c => _sandbox.ExecAsync($"soffice --headless --convert-to {c}", null, 120, CancellationToken.None)));

        foreach (var result in results)
            Assert.AreEqual(0, result.ExitCode, result.Stdout + result.Stderr);
        var read = await _sandbox.ExecAsync("""
            python3 -c '
            import docx, openpyxl, pptx, pypdf
            print(docx.Document("a.docx").paragraphs[0].text)
            print(openpyxl.load_workbook("b.xlsx").active["A1"].value)
            print(pptx.Presentation("c.pptx").slides[0].shapes.title.text)
            print(len(pypdf.PdfReader("a.pdf").pages), len(pypdf.PdfReader("c.pdf").pages))'
            ls /tmp | grep -c soffice
            """, null, 60, CancellationToken.None);
        Assert.AreEqual("from Word\nfrom Excel\nfrom PowerPoint\n1 1\n0\n", read.Stdout, read.Stderr);
    }

    private static string FindRepositoryRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "RockBot.slnx")))
                return dir.FullName;
        }
        throw new InvalidOperationException("The repository root was not found.");
    }

    private static Task<(int ExitCode, string Output)> RunAsync(string file, params string[] args) => RunAsync(file, args, null);

    private static async Task<(int ExitCode, string Output)> RunAsync(string file, string[] args, (string Name, string Value)? environment)
    {
        var start = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);
        if (environment is { } env)
            start.Environment[env.Name] = env.Value;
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
