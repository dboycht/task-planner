using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TaskPlanner.Sync;

public sealed class AccountState
{
    public long Cursor { get; set; }
    public Dictionary<string, TaskDto> Tasks { get; set; } = new();
    public List<PendingOperation> Pending { get; set; } = new();
    public Dictionary<string, TaskConflict> Conflicts { get; set; } = new();
}

public sealed class SavedSession
{
    public string ServerUrl { get; set; } = "";
    public string Account { get; set; } = "";
    public string DatabaseId { get; set; } = "";
    public long ExpiresAt { get; set; }
}

public sealed class LocalState
{
    public Dictionary<string, AccountState> Accounts { get; set; } = new();
    public SavedSession? LastSession { get; set; }
}

public sealed class DataDirectoryInUseException : Exception
{
    public string DataDirectory { get; }

    public DataDirectoryInUseException(string dataDirectory, Exception innerException)
        : base($"数据目录正被另一个 Task Planner 窗口占用：{dataDirectory}。请关闭其他窗口，或用 --data-dir 指定独立目录。", innerException)
    {
        DataDirectory = dataDirectory;
    }
}

public sealed class LocalStateStore : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private static readonly UTF8Encoding Utf8NoBom = new(false);
    private static readonly byte[] CredentialEntropy = Encoding.UTF8.GetBytes("TaskPlanner.Windows.Session.v1");

    private readonly string _path;
    private readonly string _credentialPath;
    private readonly FileStream _lockStream;
    private bool _disposed;

    public LocalState State { get; private set; }

    public bool HasSessionCredential => File.Exists(_credentialPath);

    public LocalStateStore(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("数据目录不能为空", nameof(dataDirectory));
        Directory.CreateDirectory(dataDirectory);
        try
        {
            _lockStream = new FileStream(
                Path.Combine(dataDirectory, "state.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1,
                FileOptions.None);
        }
        catch (IOException ex)
        {
            throw new DataDirectoryInUseException(dataDirectory, ex);
        }
        _path = Path.Combine(dataDirectory, "state.json");
        _credentialPath = Path.Combine(dataDirectory, "session.credential");
        State = Load(out var legacyPlaintext);
        if (legacyPlaintext)
        {
            // Plaintext sessions from older builds must not be reused; accounts/cursors/queues stay.
            State.LastSession = null;
            Save();
            ClearSessionCredential();
        }
    }

    public AccountState GetAccount(string key)
    {
        if (!State.Accounts.TryGetValue(key, out var account))
        {
            account = new AccountState();
            State.Accounts[key] = account;
        }
        return account;
    }

    public void Save()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(State, JsonOptions), Utf8NoBom);
        File.Move(tempPath, _path, overwrite: true);
    }

    public void SaveSessionCredential(string token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            ClearSessionCredential();
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("会话凭据需要 Windows DPAPI（CurrentUser）。");
        }
        var plain = Encoding.UTF8.GetBytes(token);
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(plain, CredentialEntropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            Array.Clear(plain, 0, plain.Length);
        }
        var tempPath = _credentialPath + ".tmp";
        File.WriteAllBytes(tempPath, protectedBytes);
        File.Move(tempPath, _credentialPath, overwrite: true);
    }

    public string? TryReadSessionCredential()
    {
        if (!File.Exists(_credentialPath))
        {
            return null;
        }
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            var protectedBytes = File.ReadAllBytes(_credentialPath);
            var plain = ProtectedData.Unprotect(protectedBytes, CredentialEntropy, DataProtectionScope.CurrentUser);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    public void ClearSessionCredential()
    {
        TryDelete(_credentialPath);
        TryDelete(_credentialPath + ".tmp");
    }

    public void ClearSavedSession()
    {
        State.LastSession = null;
        Save();
        ClearSessionCredential();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _lockStream.Dispose();
    }

    private LocalState Load(out bool legacyPlaintext)
    {
        legacyPlaintext = false;
        if (!File.Exists(_path))
        {
            return new LocalState();
        }
        try
        {
            var text = File.ReadAllText(_path, Encoding.UTF8);
            using (var document = JsonDocument.Parse(text))
            {
                if (document.RootElement.TryGetProperty("lastSession", out var lastSession)
                    && lastSession.ValueKind == JsonValueKind.Object
                    && lastSession.TryGetProperty("token", out var legacyToken)
                    && legacyToken.ValueKind == JsonValueKind.String
                    && !string.IsNullOrEmpty(legacyToken.GetString()))
                {
                    legacyPlaintext = true;
                }
            }
            return JsonSerializer.Deserialize<LocalState>(text, JsonOptions) ?? new LocalState();
        }
        catch (JsonException)
        {
            return new LocalState();
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
