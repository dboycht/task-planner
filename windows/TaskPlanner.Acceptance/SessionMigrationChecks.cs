using System.Text.Json;
using TaskPlanner.Sync;

namespace TaskPlanner.Acceptance;

internal static class SessionMigrationChecks
{
    public static void Run(string workDirectory)
    {
        string root = Path.Combine(workDirectory, "session-migration-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            CheckInterruptedMigration(root, "session.credential");
            CheckInterruptedMigration(root, "session.credential.tmp");
            CheckInterruptedMigration(root, "state.json.tmp");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
        Console.WriteLine("[Q6] Session migration retries after credential cleanup or state replacement fails");
    }

    private static void CheckInterruptedMigration(string root, string obstruction)
    {
        const string server = "http://127.0.0.1:8765";
        string directory = Path.Combine(root, obstruction);
        Directory.CreateDirectory(directory);
        string statePath = Path.Combine(directory, "state.json");
        string credentialPath = Path.Combine(directory, "session.credential");
        string blockedPath = Path.Combine(directory, obstruction);
        const string legacyState = """
            {"accounts":{"alice":{"cursor":8,"tasks":{"task":{"id":"task"}},"pending":[{"operationId":"queued"}]}},"lastSession":{"account":"alice"}}
            """;
        File.WriteAllText(statePath, legacyState);
        if (blockedPath != credentialPath)
        {
            File.WriteAllText(credentialPath, "credential fixture");
        }
        Directory.CreateDirectory(blockedPath);

        try
        {
            using var store = new LocalStateStore(directory);
            throw new InvalidOperationException("Obstruction should prevent migration");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The blocked file operation is expected to fail.
        }

        if (File.ReadAllText(statePath) != legacyState || File.Exists(credentialPath))
            throw new InvalidOperationException("Interrupted migration changed the legacy state or left a credential after cleanup");

        Directory.Delete(blockedPath);
        using (var session = new SyncSession(server, directory))
        {
            if (session.TryRestoreSavedSession())
                throw new InvalidOperationException("Migrated session must require login");
        }
        using var state = JsonDocument.Parse(File.ReadAllText(statePath));
        var account = state.RootElement.GetProperty("accounts").GetProperty("alice");
        if (state.RootElement.TryGetProperty("lastSession", out _)
            || account.GetProperty("cursor").GetInt64() != 8
            || account.GetProperty("tasks").GetProperty("task").GetProperty("id").GetString() != "task"
            || account.GetProperty("pending")[0].GetProperty("operationId").GetString() != "queued")
        {
            throw new InvalidOperationException("Migration must clear legacy session metadata and preserve account data");
        }
    }
}
