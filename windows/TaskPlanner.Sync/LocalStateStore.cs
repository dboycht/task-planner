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

public sealed class SessionRecord
{
    public int Version { get; set; } = 2;
    public string ServerUrl { get; set; } = "";
    public string Account { get; set; } = "";
    public string DatabaseId { get; set; } = "";
    public string Token { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public string Subject { get; set; } = "";
    public long ExpiresAt { get; set; }
}

public sealed class LocalState
{
    public Dictionary<string, AccountState> Accounts { get; set; } = new();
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
        try
        {
            State = Load(out var legacySession);
            if (legacySession)
            {
                // Keep the migration marker until both credential files are gone.
                File.Delete(_credentialPath);
                File.Delete(_credentialPath + ".tmp");
                Save();
            }
        }
        catch
        {
            _lockStream.Dispose();
            throw;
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

    public void SaveSessionRecord(SessionRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("会话凭据需要 Windows DPAPI（CurrentUser）。");
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        byte[] protectedBytes;
        try
        {
            protectedBytes = ProtectedData.Protect(plain, CredentialEntropy, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
        var tempPath = _credentialPath + ".tmp";
        File.WriteAllBytes(tempPath, protectedBytes);
        File.Move(tempPath, _credentialPath, overwrite: true);
    }

    public SessionRecord? TryReadSessionRecord()
    {
        if (!File.Exists(_credentialPath) || !OperatingSystem.IsWindows())
        {
            return null;
        }
        try
        {
            var protectedBytes = File.ReadAllBytes(_credentialPath);
            var plain = ProtectedData.Unprotect(protectedBytes, CredentialEntropy, DataProtectionScope.CurrentUser);
            try
            {
                var record = JsonSerializer.Deserialize<SessionRecord>(plain, JsonOptions);
                if (record is null
                    || string.IsNullOrWhiteSpace(record.ServerUrl)
                    || string.IsNullOrWhiteSpace(record.Account)
                    || string.IsNullOrWhiteSpace(record.DatabaseId)
                    || string.IsNullOrWhiteSpace(record.Token))
                {
                    return null;
                }
                return record;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (CryptographicException)
        {
            return null;
        }
        catch (JsonException)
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _lockStream.Dispose();
    }

    private LocalState Load(out bool legacySession)
    {
        legacySession = false;
        if (!File.Exists(_path))
        {
            return new LocalState();
        }
        try
        {
            var text = File.ReadAllText(_path, Encoding.UTF8);
            using (var document = JsonDocument.Parse(text))
            {
                var root = document.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("lastSession", out var lastSession)
                    && lastSession.ValueKind != JsonValueKind.Null)
                {
                    legacySession = true;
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
