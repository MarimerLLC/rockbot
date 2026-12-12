using RockBot.Agent.McpBridge.Attachments;

namespace RockBot.Agent.Tests.Attachments;

/// <summary>
/// Containment tests for the write path.
/// </summary>
/// <remarks>
/// Binary capture names saved files from the <c>name</c> field of an MCP server's response,
/// which is to say from a remote party. That makes the leaf-only sanitising in
/// <see cref="AttachmentStorage"/> a security property rather than a tidiness one, and worth
/// pinning: a refactor that "simplified" it into a <c>Path.Combine</c> would let a hostile
/// server write anywhere the agent can reach.
/// </remarks>
[TestClass]
public class AttachmentStorageTests
{
    private string _root = null!;
    private AttachmentStorage _storage = null!;

    [TestInitialize]
    public void Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "rockbot-attachment-storage-tests", Guid.NewGuid().ToString("N"));
        _storage = new AttachmentStorage(_root);
    }

    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }

    [DataTestMethod]
    [DataRow("../escaped.png")]
    [DataRow("../../../../etc/passwd")]
    [DataRow("subdir/nested.png")]
    [DataRow("/etc/shadow")]
    public async Task WriteAsync_TraversalInName_StaysInsideTheBaseDirectory(string hostileName)
    {
        var written = await _storage.WriteAsync(hostileName, [1, 2, 3], CancellationToken.None);

        var basePath = Path.GetFullPath(_root);
        var parent = Path.GetDirectoryName(Path.GetFullPath(written));
        Assert.AreEqual(basePath, parent, $"'{hostileName}' escaped the attachments directory");
        Assert.IsTrue(File.Exists(written));
    }

    [TestMethod]
    public async Task WriteAsync_EmptyName_FallsBackToADefault()
    {
        var written = await _storage.WriteAsync("   ", [1], CancellationToken.None);

        Assert.AreEqual(Path.GetFullPath(_root), Path.GetDirectoryName(Path.GetFullPath(written)));
        Assert.IsTrue(File.Exists(written));
    }

    [TestMethod]
    public async Task WriteAsync_SameNameTwice_DoesNotOverwrite()
    {
        var first = await _storage.WriteAsync("chart.png", [1], CancellationToken.None);
        var second = await _storage.WriteAsync("chart.png", [2], CancellationToken.None);

        Assert.AreNotEqual(first, second);
        CollectionAssert.AreEqual(new byte[] { 1 }, await File.ReadAllBytesAsync(first));
        CollectionAssert.AreEqual(new byte[] { 2 }, await File.ReadAllBytesAsync(second));
    }

    [TestMethod]
    public async Task ReadAsync_RelativeAndAbsolutePathsInsideTheBase_AreRead()
    {
        var written = await _storage.WriteAsync("report.pdf", [7, 8], CancellationToken.None);

        CollectionAssert.AreEqual(new byte[] { 7, 8 }, await _storage.ReadAsync("report.pdf", CancellationToken.None));
        CollectionAssert.AreEqual(new byte[] { 7, 8 }, await _storage.ReadAsync(written, CancellationToken.None));
    }

    // The read path is named by model-controlled tool arguments, and the bridge sends the file to
    // an MCP server, so leaving the base directory here is exfiltration, not a tidiness bug (#956).
    [DataTestMethod]
    [DataRow("../outside.txt")]
    [DataRow("sub/../../outside.txt")]
    [DataRow("attachments/../../outside.txt")]
    public async Task ReadAsync_RelativeTraversal_IsRejected(string hostilePath)
    {
        var outside = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_root))!, "outside.txt");
        await File.WriteAllTextAsync(outside, "secret");

        try
        {
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(
                () => _storage.ReadAsync(hostilePath, CancellationToken.None));
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [TestMethod]
    public async Task ReadAsync_SiblingDirectorySharingTheBasePrefix_IsRejected()
    {
        // `<base>-evil/x` starts with `<base>` as a string but is not inside it.
        var sibling = Path.GetFullPath(_root) + "-evil";
        Directory.CreateDirectory(sibling);
        var target = Path.Combine(sibling, "token.json");
        await File.WriteAllTextAsync(target, "secret");

        try
        {
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(
                () => _storage.ReadAsync(target, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(sibling, recursive: true);
        }
    }

    [TestMethod]
    public async Task ReadAsync_FileReachedThroughASymbolicLink_IsRejected()
    {
        // Script pods write to the same volume, so a link planted in the attachments directory
        // could point at the agent's own files.
        var outside = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(outside, "secret");

        try
        {
            Link(() => File.CreateSymbolicLink(Path.Combine(_root, "innocent.png"), outside));

            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(
                () => _storage.ReadAsync("innocent.png", CancellationToken.None));
        }
        finally
        {
            File.Delete(outside);
        }
    }

    [TestMethod]
    public async Task ReadAsync_FileBelowALinkedDirectory_IsRejected()
    {
        var outsideDir = Path.Combine(Path.GetTempPath(), $"outside-dir-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outsideDir);
        await File.WriteAllTextAsync(Path.Combine(outsideDir, "mcp.json"), "secret");

        try
        {
            Link(() => Directory.CreateSymbolicLink(Path.Combine(_root, "linked"), outsideDir));

            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(
                () => _storage.ReadAsync("linked/mcp.json", CancellationToken.None));
        }
        finally
        {
            Directory.Delete(outsideDir, recursive: true);
        }
    }

    private static void Link(Action create)
    {
        try
        {
            create();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Creating links needs a privilege on Windows (Developer Mode or admin).
            Assert.Inconclusive($"Cannot create a symbolic link here: {ex.Message}");
        }
    }

    [TestMethod]
    public async Task ReadAsync_PathOutsideTheBase_IsRejected()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"outside-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(outside, "secret");

        try
        {
            await Assert.ThrowsExactlyAsync<UnauthorizedAccessException>(
                () => _storage.ReadAsync(outside, CancellationToken.None));
        }
        finally
        {
            File.Delete(outside);
        }
    }
}
