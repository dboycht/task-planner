namespace TaskPlanner.Sync;

public sealed class RefreshResult
{
    public int Pages { get; init; }
    public int Applied { get; init; }
    public long Cursor { get; init; }
}

public sealed class SyncSession : IDisposable
{
    private readonly LocalStateStore _store;
    private AccountState? _state;
    private string _accountKey = "";

    public ApiClient Api { get; }
    public string ServerUrl { get; }
    public string Account { get; private set; } = "";
    public string DatabaseId { get; private set; } = "";

    public SyncSession(string serverUrl, string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new ArgumentException("服务器地址不能为空", nameof(serverUrl));
        ServerUrl = serverUrl.Trim().TrimEnd('/');
        Api = new ApiClient(ServerUrl);
        _store = new LocalStateStore(dataDirectory);
    }

    public bool IsLoggedIn => _state is not null && !string.IsNullOrEmpty(Account);

    public long Cursor => RequireState().Cursor;

    public IReadOnlyDictionary<string, TaskDto> Tasks => RequireState().Tasks;

    public IReadOnlyList<TaskDto> ActiveTasks => RequireState().Tasks.Values
        .Where(task => !task.Deleted)
        .OrderBy(task => task.Status == "DONE" ? 1 : 0)
        .ThenByDescending(task => task.UpdatedAt)
        .ThenBy(task => task.Title, StringComparer.Ordinal)
        .ToList();

    public async Task LoginAsync(string account, string password, CancellationToken ct = default)
    {
        var trimmed = account.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("账号不能为空", nameof(account));
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("密码不能为空", nameof(password));
        var login = await Api.LoginAsync(trimmed, password, ct);
        if (string.IsNullOrWhiteSpace(login.DatabaseId))
        {
            Api.Token = null;
            throw new ApiException(0, "missing_database_id");
        }
        Account = trimmed;
        DatabaseId = login.DatabaseId;
        _accountKey = $"{ServerUrl}|{DatabaseId}|{trimmed}";
        _state = _store.GetAccount(_accountKey);
    }

    public void Logout()
    {
        Api.Token = null;
        Account = "";
        DatabaseId = "";
        _state = null;
        _accountKey = "";
    }

    public async Task<RefreshResult> RefreshAsync(CancellationToken ct = default)
    {
        var state = RequireState();
        var pages = 0;
        var applied = 0;
        while (true)
        {
            var page = await Api.GetChangesAsync(state.Cursor, ct);
            if (string.IsNullOrWhiteSpace(page.DatabaseId))
            {
                throw new ApiException(0, "missing_database_id");
            }
            if (!string.Equals(page.DatabaseId, DatabaseId, StringComparison.Ordinal))
            {
                // The server's SQLite database was rebuilt/replaced under the same address.
                // Drop the old view and cursor and restart under the new instance's namespace.
                DatabaseId = page.DatabaseId;
                _accountKey = $"{ServerUrl}|{DatabaseId}|{Account}";
                _state = _store.GetAccount(_accountKey);
                state = _state;
                continue;
            }
            pages++;
            foreach (var change in page.Changes)
            {
                applied++;
                if (change.Deleted)
                {
                    state.Tasks.Remove(change.Id);
                }
                else
                {
                    state.Tasks[change.Id] = change;
                }
            }
            // Advance and persist the cursor only after the whole page has been applied.
            state.Cursor = page.Cursor;
            _store.Save();
            if (!page.HasMore)
            {
                break;
            }
        }
        return new RefreshResult { Pages = pages, Applied = applied, Cursor = state.Cursor };
    }

    public async Task<TaskDto> CreateAsync(string title, string description, CancellationToken ct = default)
    {
        var state = RequireState();
        var trimmed = title.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("标题不能为空", nameof(title));
        var id = Guid.NewGuid().ToString();
        var created = await Api.PutTaskAsync(
            id,
            Guid.NewGuid().ToString(),
            0,
            new Dictionary<string, object?>
            {
                ["title"] = trimmed,
                ["description"] = description ?? "",
            },
            ct);
        state.Tasks[created.Id] = created;
        _store.Save();
        return created;
    }

    public async Task<TaskDto> CompleteAsync(TaskDto task, CancellationToken ct = default)
    {
        var state = RequireState();
        var updated = await Api.PutTaskAsync(
            task.Id,
            Guid.NewGuid().ToString(),
            task.Version,
            new Dictionary<string, object?> { ["status"] = "DONE" },
            ct);
        state.Tasks[updated.Id] = updated;
        _store.Save();
        return updated;
    }

    public async Task DeleteAsync(TaskDto task, CancellationToken ct = default)
    {
        var state = RequireState();
        var marker = await Api.DeleteTaskAsync(task.Id, Guid.NewGuid().ToString(), task.Version, ct);
        state.Tasks.Remove(marker.Id);
        _store.Save();
    }

    private AccountState RequireState() => _state ?? throw new InvalidOperationException("请先登录");

    public void Dispose()
    {
        Api.Dispose();
        _store.Dispose();
    }
}
