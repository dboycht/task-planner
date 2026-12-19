using System.Text;
using System.Text.Json;

namespace TaskPlanner.Sync;

public sealed class AccountState
{
    public long Cursor { get; set; }
    public Dictionary<string, TaskDto> Tasks { get; set; } = new();
}

public sealed class LocalState
{
    public Dictionary<string, AccountState> Accounts { get; set; } = new();
}

public sealed class LocalStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };
    private static readonly UTF8Encoding Utf8NoBom = new(false);

    private readonly string _path;

    public LocalState State { get; private set; }

    public LocalStateStore(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
            throw new ArgumentException("数据目录不能为空", nameof(dataDirectory));
        Directory.CreateDirectory(dataDirectory);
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
        var tempPath = _path + ".tmp";
        File.WriteAllText(tempPath, JsonSerializer.Serialize(State, JsonOptions), Utf8NoBom);
        File.Move(tempPath, _path, overwrite: true);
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
