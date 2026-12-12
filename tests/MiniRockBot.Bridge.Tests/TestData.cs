using Microsoft.Data.Sqlite;

namespace MiniRockBot.Bridge.Tests;

/// <summary>A data directory per test, so no two bridges share approvals or tokens.</summary>
internal static class TestData
{
    public static string NewDirectory() =>
        Path.Combine(Path.GetTempPath(), "minirockbot-bridge-tests", Guid.NewGuid().ToString("N"));

    public static void Delete(string directory)
    {
        // Pooled connections keep the database file open.
        SqliteConnection.ClearAllPools();
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (IOException)
        {
            // Another test's pool may still hold it; the temp folder is cleaned up later.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
