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
    public string Token { get; set; } = "";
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

    private readonly string _path;
    private readonly FileStream _lockStream;
    private bool _disposed;

    public LocalState State { get; private set; }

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
        State = Load();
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _lockStream.Dispose();
    }

    private LocalState Load()
    {
        if (!File.Exists(_path))
        {
            return new LocalState();
        }
        try
        {
            var text = File.ReadAllText(_path, Encoding.UTF8);
            return JsonSerializer.Deserialize<LocalState>(text, JsonOptions) ?? new LocalState();
        }
        catch (JsonException)
        {
            return new LocalState();
        }
    }
}
