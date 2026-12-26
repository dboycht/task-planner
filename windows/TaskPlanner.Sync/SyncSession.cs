using System.Net.Sockets;
using System.Text.Json;

namespace TaskPlanner.Sync;

public sealed class RefreshResult
{
    public int Pages { get; init; }
    public int Applied { get; init; }
    public long Cursor { get; init; }
}

public sealed class FlushResult
{
    public int Attempted { get; init; }
    public int Completed { get; init; }
    public int Pending { get; init; }
    public int Conflicts { get; init; }
    public bool TransientFailure { get; init; }
    public bool AuthExpired { get; init; }
    public bool SkippedForBackoff { get; init; }
    public DateTimeOffset? NextRetryAt { get; init; }
}

public sealed class SyncSession : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly int[] BackoffSeconds = { 2, 5, 10, 30, 60 };
    private const long RefreshAheadSeconds = 60;

    private readonly LocalStateStore _store;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private AccountState? _state;
    private string _accountKey = "";
    private string _refreshToken = "";
    private string _subject = "";
    private int _generation;
    private CancellationTokenSource _epochCts = new();
    private int _consecutiveTransientFailures;
    private DateTimeOffset _nextRetryUtc = DateTimeOffset.MinValue;
    private bool _disposed;

    public ApiClient Api { get; private set; }
    public string ServerUrl { get; private set; }
    public string Account { get; private set; } = "";
    public string DatabaseId { get; private set; } = "";
    public long TokenExpiresAt { get; private set; }
    public string Subject => _subject;
    public bool HasRefreshToken => !string.IsNullOrEmpty(_refreshToken);

    public SyncSession(string serverUrl, string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new ArgumentException("服务器地址不能为空", nameof(serverUrl));
        ServerUrl = serverUrl.Trim().TrimEnd('/');
        Api = new ApiClient(ServerUrl);
        try
        {
            _store = new LocalStateStore(dataDirectory);
        }
        catch
        {
            Api.Dispose();
            throw;
        }
    }

    public bool IsLoggedIn => _state is not null && !string.IsNullOrEmpty(Account);

    public bool TokenExpired => TokenExpiresAt > 0 && TokenExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    public long Cursor => RequireState().Cursor;

    public IReadOnlyDictionary<string, TaskDto> Tasks => RequireState().Tasks;

    public int PendingCount => RequireState().Pending.Count;

    public int ConflictCount => RequireState().Conflicts.Count;

    public bool HasRunnablePending
    {
        get
        {
            var state = RequireState();
            return state.Pending.Any(op => !state.Conflicts.ContainsKey(op.TaskId));
        }
    }

    public DateTimeOffset NextRetryUtc => _nextRetryUtc;

    public IReadOnlyList<TaskDto> ActiveTasks
    {
        get
        {
            var state = RequireState();
            return state.Tasks.Values
                .Where(task => !task.Deleted || HasPendingOrConflict(state, task.Id))
                .OrderBy(task => task.Deleted ? 2 : task.Status == "DONE" ? 1 : 0)
                .ThenByDescending(task => task.UpdatedAt)
                .ThenBy(task => task.Title, StringComparer.Ordinal)
                .ToList();
        }
    }

    public int RetainedPendingCount
    {
        get
        {
            if (string.IsNullOrEmpty(Account))
            {
                return 0;
            }
            var prefix = ServerUrl + "|";
            var suffix = "|" + Account;
            return _store.State.Accounts
                .Where(pair => pair.Key != _accountKey
                    && pair.Key.StartsWith(prefix, StringComparison.Ordinal)
                    && pair.Key.EndsWith(suffix, StringComparison.Ordinal))
                .Sum(pair => pair.Value.Pending.Count);
        }
    }

    public async Task LoginAsync(string account, string password, CancellationToken ct = default)
    {
        var trimmed = account.Trim();
        if (trimmed.Length == 0)
            throw new ArgumentException("账号不能为空", nameof(account));
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("密码不能为空", nameof(password));
        await _gate.WaitAsync(ct);
        try
        {
            var login = await Api.LoginAsync(trimmed, password, ct);
            if (string.IsNullOrWhiteSpace(login.DatabaseId))
            {
                Api.Token = null;
                throw new ApiException(0, "missing_database_id");
            }
            BeginNewEpoch();
            Account = trimmed;
            DatabaseId = login.DatabaseId;
            TokenExpiresAt = login.ExpiresAt;
            _refreshToken = login.RefreshToken ?? "";
            _subject = login.Subject ?? "";
            _accountKey = BuildKey(trimmed, DatabaseId);
            _state = _store.GetAccount(_accountKey);
            _store.Save();
            PersistSessionCredential();
            ResetBackoff();
        }
        finally
        {
            _gate.Release();
        }
    }

    public bool TryRestoreSavedSession()
    {
        var record = _store.TryReadSessionRecord();
        if (record is null)
        {
            _store.ClearSessionCredential();
            return false;
        }

        var normalized = record.ServerUrl.Trim().TrimEnd('/');
        if (!string.Equals(normalized, ServerUrl, StringComparison.OrdinalIgnoreCase))
        {
            ApiClient candidate;
            try
            {
                candidate = new ApiClient(normalized);
            }
            catch (ArgumentException)
            {
                _store.ClearSessionCredential();
                return false;
            }
            Api.Dispose();
            Api = candidate;
            ServerUrl = normalized;
        }

        Api.Token = record.Token;
        Account = record.Account;
        DatabaseId = record.DatabaseId;
        TokenExpiresAt = record.ExpiresAt;
        _refreshToken = record.RefreshToken ?? "";
        _subject = record.Subject ?? "";
        _accountKey = BuildKey(Account, DatabaseId);
        _state = _store.GetAccount(_accountKey);
        ResetBackoff();
        return true;
    }

    public void Logout()
    {
        BeginNewEpoch();
        Api.Token = null;
        Account = "";
        DatabaseId = "";
        TokenExpiresAt = 0;
        _refreshToken = "";
        _subject = "";
        _state = null;
        _accountKey = "";
        _store.ClearSessionCredential();
        ResetBackoff();
    }

    public async Task<RefreshResult> RefreshAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await RefreshCoreAsync(ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<FlushResult> FlushAsync(bool force = false, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            return await FlushCoreAsync(force, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TaskDto> CreateAsync(string title, string description, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = RequireState();
            var trimmed = title.Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("标题不能为空", nameof(title));
            var now = NowMs();
            var id = Guid.NewGuid().ToString();
            var operationId = Guid.NewGuid().ToString();
            var descriptionValue = description ?? "";
            var requestJson = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["operationId"] = operationId,
                ["baseVersion"] = 0L,
                ["patch"] = new Dictionary<string, object?>
                {
                    ["title"] = trimmed,
                    ["description"] = descriptionValue,
                },
            }, JsonOptions);
            var local = new TaskDto
            {
                Id = id,
                Title = trimmed,
                Description = descriptionValue,
                Status = "TODO",
                Priority = 50,
                Version = 1,
                CreatedAt = now,
                UpdatedAt = now,
            };
            state.Tasks[id] = local;
            state.Pending.Add(new PendingOperation
            {
                OperationId = operationId,
                TaskId = id,
                Method = "PUT",
                BaseVersion = 0,
                RequestJson = requestJson,
                CreatedAt = now,
            });
            _store.Save();
            var result = await FlushCoreAsync(false, ct);
            if (result.AuthExpired)
                throw new ApiException(401, "invalid_session");
            return state.Tasks.TryGetValue(id, out var current) ? current : local;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<TaskDto> CompleteAsync(TaskDto task, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = RequireState();
            var local = RequireLocalTask(state, task.Id);
            if (local.Deleted)
                throw new InvalidOperationException("已标记删除的任务不能再完成");
            if (local.Status == "DONE")
                return local;
            var now = NowMs();
            var operationId = Guid.NewGuid().ToString();
            var baseVersion = local.Version;
            var requestJson = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["operationId"] = operationId,
                ["baseVersion"] = baseVersion,
                ["patch"] = new Dictionary<string, object?> { ["status"] = "DONE" },
            }, JsonOptions);
            local.Version = baseVersion + 1;
            local.Status = "DONE";
            local.CompletedAt = now;
            local.UpdatedAt = now;
            state.Pending.Add(new PendingOperation
            {
                OperationId = operationId,
                TaskId = task.Id,
                Method = "PUT",
                BaseVersion = baseVersion,
                RequestJson = requestJson,
                CreatedAt = now,
            });
            _store.Save();
            var result = await FlushCoreAsync(false, ct);
            if (result.AuthExpired)
                throw new ApiException(401, "invalid_session");
            return state.Tasks.TryGetValue(task.Id, out var current) ? current : local;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task DeleteAsync(TaskDto task, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = RequireState();
            var local = RequireLocalTask(state, task.Id);
            if (local.Deleted)
                return;
            var now = NowMs();
            var operationId = Guid.NewGuid().ToString();
            var baseVersion = local.Version;
            var requestJson = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["operationId"] = operationId,
                ["baseVersion"] = baseVersion,
            }, JsonOptions);
            local.Version = baseVersion + 1;
            local.Deleted = true;
            local.UpdatedAt = now;
            state.Pending.Add(new PendingOperation
            {
                OperationId = operationId,
                TaskId = task.Id,
                Method = "DELETE",
                BaseVersion = baseVersion,
                RequestJson = requestJson,
                CreatedAt = now,
            });
            _store.Save();
            var result = await FlushCoreAsync(false, ct);
            if (result.AuthExpired)
                throw new ApiException(401, "invalid_session");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ResolveConflictWithRemoteAsync(string taskId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var state = RequireState();
            if (!state.Conflicts.Remove(taskId, out var conflict))
            {
                return;
            }
            var operations = state.Pending.Where(op => op.TaskId == taskId).ToList();
            var startedLocal = operations.Count > 0 && operations[0].BaseVersion == 0;
            state.Pending.RemoveAll(op => op.TaskId == taskId);
            if (conflict.Remote is not null)
            {
                if (conflict.Remote.Deleted)
                    state.Tasks.Remove(taskId);
                else
                    state.Tasks[taskId] = conflict.Remote;
            }
            else if (startedLocal)
            {
                state.Tasks.Remove(taskId);
            }
            _store.Save();
        }
        finally
        {
            _gate.Release();
        }
    }

    public TaskConflict? GetConflict(string taskId) =>
        RequireState().Conflicts.TryGetValue(taskId, out var conflict) ? conflict : null;

    public int CountPendingForTask(string taskId) =>
        RequireState().Pending.Count(op => op.TaskId == taskId);

    public string GetTaskSyncLabel(string taskId)
    {
        var state = RequireState();
        if (state.Conflicts.TryGetValue(taskId, out var conflict))
        {
            return conflict.Reason switch
            {
                "version_conflict" => "冲突",
                "remote_deleted" => "远端已删除",
                "task_not_found" => "远端不存在",
                _ => "同步失败",
            };
        }
        if (state.Pending.Any(op => op.TaskId == taskId))
        {
            return state.Tasks.TryGetValue(taskId, out var local) && local.Deleted
                ? "待同步删除"
                : "待同步";
        }
        return "已同步";
    }

    private async Task<T> CallAuthorizedAsync<T>(
        Func<CancellationToken, Task<T>> request,
        CancellationToken ct)
    {
        var generation = _generation;
        var epoch = _epochCts;
        ThrowIfSessionEnded(generation, epoch);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, epoch.Token);
        var requestCt = linked.Token;
        await EnsureFreshBeforeRequestAsync(generation, requestCt);
        try
        {
            var result = await request(requestCt);
            ThrowIfSessionEnded(generation, epoch);
            return result;
        }
        catch (ApiException ex) when (ex.StatusCode == 401)
        {
            ThrowIfSessionEnded(generation, epoch);
            if (string.IsNullOrEmpty(_refreshToken))
            {
                InvalidateSession(generation);
                throw new ApiException(401, "invalid_session");
            }
            await RefreshAccessTokenAsync(generation, requestCt);
            try
            {
                var result = await request(requestCt);
                ThrowIfSessionEnded(generation, epoch);
                return result;
            }
            catch (ApiException retry) when (retry.StatusCode == 401)
            {
                InvalidateSession(generation);
                throw new ApiException(401, "invalid_session");
            }
        }
    }

    private async Task EnsureFreshBeforeRequestAsync(int generation, CancellationToken ct)
    {
        if (generation != _generation)
        {
            throw new OperationCanceledException("会话已结束");
        }
        if (string.IsNullOrEmpty(_refreshToken))
        {
            return;
        }
        if (TokenExpiresAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + RefreshAheadSeconds)
        {
            return;
        }
        await RefreshAccessTokenAsync(generation, ct);
    }

    private async Task RefreshAccessTokenAsync(int generation, CancellationToken ct)
    {
        if (generation != _generation)
        {
            throw new OperationCanceledException("会话已结束");
        }
        if (string.IsNullOrEmpty(_refreshToken))
        {
            throw new ApiException(401, "invalid_session");
        }

        LoginResult refreshed;
        try
        {
            refreshed = await Api.RefreshSessionAsync(_refreshToken, ct);
        }
        catch (ApiException ex) when (ex.StatusCode == 401 || ex.ErrorCode == "account_not_enabled")
        {
            InvalidateSession(generation);
            throw new ApiException(401, "invalid_session");
        }

        if (generation != _generation)
        {
            throw new OperationCanceledException("会话已结束");
        }
        if (string.IsNullOrWhiteSpace(refreshed.Token)
            || string.IsNullOrWhiteSpace(refreshed.RefreshToken)
            || string.IsNullOrWhiteSpace(refreshed.Subject)
            || string.IsNullOrWhiteSpace(refreshed.DatabaseId)
            || refreshed.ExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds())
        {
            throw new ApiException(502, "unexpected_auth_response");
        }
        if ((!string.IsNullOrEmpty(_subject)
                && !string.Equals(refreshed.Subject, _subject, StringComparison.Ordinal))
            || !string.Equals(refreshed.DatabaseId, DatabaseId, StringComparison.Ordinal))
        {
            InvalidateSession(generation);
            throw new ApiException(401, "session_scope_changed");
        }

        Api.Token = refreshed.Token;
        TokenExpiresAt = refreshed.ExpiresAt;
        _refreshToken = refreshed.RefreshToken;
        _subject = refreshed.Subject;
        PersistSessionCredential();
    }

    private void PersistSessionCredential()
    {
        _store.SaveSessionRecord(new SessionRecord
        {
            ServerUrl = ServerUrl,
            Account = Account,
            DatabaseId = DatabaseId,
            ExpiresAt = TokenExpiresAt,
            Token = Api.Token ?? "",
            RefreshToken = _refreshToken,
            Subject = _subject,
        });
    }

    private void InvalidateSession(int generation)
    {
        if (generation != _generation)
        {
            return;
        }
        Api.Token = null;
        TokenExpiresAt = 0;
        _refreshToken = "";
        _subject = "";
        _store.ClearSessionCredential();
        ResetBackoff();
    }

    private void BeginNewEpoch()
    {
        _generation++;
        var previous = _epochCts;
        _epochCts = new CancellationTokenSource();
        previous.Cancel();
    }

    private void ThrowIfSessionEnded(int generation, CancellationTokenSource epoch)
    {
        if (generation != _generation || epoch.IsCancellationRequested)
        {
            throw new OperationCanceledException("会话已结束");
        }
    }

    private async Task<RefreshResult> RefreshCoreAsync(CancellationToken ct)
    {
        var state = RequireState();
        var pages = 0;
        var applied = 0;
        var confirmations = new HashSet<string>();
        while (true)
        {
            var page = await CallAuthorizedAsync(token => Api.GetChangesAsync(state.Cursor, token), ct);
            if (string.IsNullOrWhiteSpace(page.DatabaseId))
            {
                throw new ApiException(0, "missing_database_id");
            }
            if (!string.Equals(page.DatabaseId, DatabaseId, StringComparison.Ordinal))
            {
                // The server's SQLite database was rebuilt/replaced under the same address.
                // The old bucket (including its pending queue) is kept for later handling;
                // the live view switches to the new database instance and fetches from cursor 0.
                DatabaseId = page.DatabaseId;
                _accountKey = BuildKey(Account, DatabaseId);
                _state = _store.GetAccount(_accountKey);
                PersistSessionCredential();
                state = _state;
                pages = 0;
                applied = 0;
                confirmations.Clear();
                ResetBackoff();
                continue;
            }
            pages++;
            foreach (var change in page.Changes)
            {
                applied++;
                if (ApplyRemoteChange(state, change))
                {
                    confirmations.Add(change.Id);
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
        var confirmationTransient = false;
        foreach (var taskId in confirmations)
        {
            confirmationTransient |= await ConfirmRemoteDeletionAsync(state, taskId, ct);
        }
        if (!confirmationTransient)
        {
            ResetBackoff();
        }
        return new RefreshResult { Pages = pages, Applied = applied, Cursor = state.Cursor };
    }

    private bool ApplyRemoteChange(AccountState state, TaskDto change)
    {
        var hasPending = state.Pending.Any(op => op.TaskId == change.Id);
        state.Conflicts.TryGetValue(change.Id, out var conflict);
        if (hasPending || conflict is not null)
        {
            if (change.Deleted)
            {
                if (hasPending && conflict is null)
                {
                    // The deletion marker may be the receipt of our own DELETE whose response
                    // was lost. Confirm with the persisted operation request before treating
                    // it as a remote conflict.
                    return true;
                }
                state.Conflicts[change.Id] = new TaskConflict
                {
                    TaskId = change.Id,
                    Reason = "remote_deleted",
                    Message = "任务已在其他客户端删除；本地待同步内容已保留，未再重放。",
                    Remote = change,
                    RecordedAt = NowMs(),
                };
                _store.Save();
                return false;
            }
            else if (conflict is not null
                && conflict.Reason != "remote_deleted"
                && (conflict.Remote is null || change.Version > conflict.Remote.Version))
            {
                conflict.Remote = change;
            }
            return false;
        }

        if (change.Deleted)
            state.Tasks.Remove(change.Id);
        else
            state.Tasks[change.Id] = change;
        return false;
    }

    private async Task<bool> ConfirmRemoteDeletionAsync(
        AccountState state,
        string taskId,
        CancellationToken ct)
    {
        while (true)
        {
            if (state.Conflicts.ContainsKey(taskId))
            {
                return false;
            }
            var operation = state.Pending.FirstOrDefault(op => op.TaskId == taskId);
            if (operation is null)
            {
                return false;
            }
            try
            {
                TaskDto envelope;
                if (operation.Method == "PUT")
                    envelope = await CallAuthorizedAsync(
                        token => Api.PutTaskJsonAsync(operation.TaskId, operation.RequestJson, token), ct);
                else if (operation.Method == "DELETE")
                    envelope = await CallAuthorizedAsync(
                        token => Api.DeleteTaskJsonAsync(operation.TaskId, operation.RequestJson, token), ct);
                else
                    throw new InvalidOperationException("未知的待同步操作类型：" + operation.Method);

                state.Pending.Remove(operation);
                var hasRemaining = state.Pending.Any(op => op.TaskId == taskId);
                if (!hasRemaining)
                {
                    if (envelope.Deleted)
                        state.Tasks.Remove(taskId);
                    else
                        state.Tasks[taskId] = envelope;
                    state.Conflicts.Remove(taskId);
                }
                _store.Save();
                ResetBackoff();
                if (!hasRemaining)
                {
                    return false;
                }
            }
            catch (ApiException ex) when (ex.StatusCode == 401)
            {
                throw;
            }
            catch (ApiException ex) when (ex.StatusCode == 409)
            {
                var version = ex.Current?.Version.ToString() ?? "?";
                RecordConflict(
                    state,
                    taskId,
                    "version_conflict",
                    $"任务已被其他客户端修改（云端版本 v{version}）；本地待同步操作已保留。",
                    ex.Current);
                return false;
            }
            catch (ApiException ex) when (ex.StatusCode == 410)
            {
                RecordConflict(
                    state,
                    taskId,
                    "remote_deleted",
                    "任务已在其他客户端删除（410）；本地待同步内容已保留，已停止重放。",
                    ex.Current);
                return false;
            }
            catch (ApiException ex) when (ex.StatusCode == 404)
            {
                RecordConflict(
                    state,
                    taskId,
                    "task_not_found",
                    "远端找不到该任务（404）；本地待同步内容已保留，已停止重放。",
                    null);
                return false;
            }
            catch (ApiException ex) when (ex.StatusCode == 429 || ex.StatusCode >= 500)
            {
                MarkTransientFailure();
                return true;
            }
            catch (ApiException ex)
            {
                RecordConflict(
                    state,
                    taskId,
                    "rejected",
                    $"服务端拒绝了该操作（{ex.StatusCode} {ex.ErrorCode}）；本地待同步内容已保留。",
                    null);
                return false;
            }
            catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested)
            {
                MarkTransientFailure();
                return true;
            }
        }
    }

    private async Task<FlushResult> FlushCoreAsync(bool force, CancellationToken ct)
    {
        var state = RequireState();
        if (state.Pending.Count == 0)
        {
            ResetBackoff();
            return new FlushResult { Pending = 0, Conflicts = state.Conflicts.Count };
        }
        if (!force && DateTimeOffset.UtcNow < _nextRetryUtc)
        {
            return new FlushResult
            {
                SkippedForBackoff = true,
                Pending = state.Pending.Count,
                Conflicts = state.Conflicts.Count,
                NextRetryAt = _nextRetryUtc,
            };
        }

        var attempted = 0;
        var completed = 0;
        var transientFailure = false;
        var authExpired = false;
        var taskIds = state.Pending.Select(op => op.TaskId).Distinct().ToList();
        foreach (var taskId in taskIds)
        {
            while (true)
            {
                var operation = state.Pending.FirstOrDefault(op => op.TaskId == taskId);
                if (operation is null || state.Conflicts.ContainsKey(taskId))
                {
                    break;
                }
                attempted++;
                try
                {
                    TaskDto envelope;
                    if (operation.Method == "PUT")
                        envelope = await CallAuthorizedAsync(
                            token => Api.PutTaskJsonAsync(operation.TaskId, operation.RequestJson, token), ct);
                    else if (operation.Method == "DELETE")
                        envelope = await CallAuthorizedAsync(
                            token => Api.DeleteTaskJsonAsync(operation.TaskId, operation.RequestJson, token), ct);
                    else
                        throw new InvalidOperationException("未知的待同步操作类型：" + operation.Method);

                    state.Pending.Remove(operation);
                    completed++;
                    var hasRemaining = state.Pending.Any(op => op.TaskId == taskId);
                    if (!hasRemaining)
                    {
                        if (envelope.Deleted)
                            state.Tasks.Remove(taskId);
                        else
                            state.Tasks[taskId] = envelope;
                        state.Conflicts.Remove(taskId);
                    }
                    _store.Save();
                    ResetBackoff();
                }
                catch (ApiException ex) when (ex.StatusCode == 401)
                {
                    authExpired = true;
                    break;
                }
                catch (ApiException ex) when (ex.StatusCode == 409)
                {
                    var version = ex.Current?.Version.ToString() ?? "?";
                    RecordConflict(
                        state,
                        taskId,
                        "version_conflict",
                        $"任务已被其他客户端修改（云端版本 v{version}）；本地待同步操作已保留。",
                        ex.Current);
                    break;
                }
                catch (ApiException ex) when (ex.StatusCode == 410)
                {
                    RecordConflict(
                        state,
                        taskId,
                        "remote_deleted",
                        "任务已在其他客户端删除（410）；本地待同步内容已保留，已停止重放。",
                        ex.Current);
                    break;
                }
                catch (ApiException ex) when (ex.StatusCode == 404)
                {
                    RecordConflict(
                        state,
                        taskId,
                        "task_not_found",
                        "远端找不到该任务（404）；本地待同步内容已保留，已停止重放。",
                        null);
                    break;
                }
                catch (ApiException ex) when (ex.StatusCode == 429 || ex.StatusCode >= 500)
                {
                    transientFailure = true;
                    break;
                }
                catch (ApiException ex)
                {
                    RecordConflict(
                        state,
                        taskId,
                        "rejected",
                        $"服务端拒绝了该操作（{ex.StatusCode} {ex.ErrorCode}）；本地待同步内容已保留。",
                        null);
                    break;
                }
                catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested)
                {
                    transientFailure = true;
                    break;
                }
            }
            if (transientFailure || authExpired)
            {
                break;
            }
        }

        if (transientFailure)
        {
            MarkTransientFailure();
        }
        else
        {
            ResetBackoff();
        }

        return new FlushResult
        {
            Attempted = attempted,
            Completed = completed,
            Pending = state.Pending.Count,
            Conflicts = state.Conflicts.Count,
            TransientFailure = transientFailure,
            AuthExpired = authExpired,
            NextRetryAt = transientFailure ? _nextRetryUtc : null,
        };
    }

    private void RecordConflict(
        AccountState state,
        string taskId,
        string reason,
        string message,
        TaskDto? remote)
    {
        state.Conflicts[taskId] = new TaskConflict
        {
            TaskId = taskId,
            Reason = reason,
            Message = message,
            Remote = remote,
            RecordedAt = NowMs(),
        };
        _store.Save();
    }

    private void MarkTransientFailure()
    {
        _consecutiveTransientFailures++;
        var index = Math.Min(_consecutiveTransientFailures - 1, BackoffSeconds.Length - 1);
        _nextRetryUtc = DateTimeOffset.UtcNow.AddSeconds(BackoffSeconds[index]);
    }

    private void ResetBackoff()
    {
        _consecutiveTransientFailures = 0;
        _nextRetryUtc = DateTimeOffset.MinValue;
    }

    private static bool IsTransient(Exception ex)
    {
        if (ex is HttpRequestException or IOException or SocketException or TaskCanceledException or TimeoutException)
        {
            return true;
        }
        return ex.InnerException is not null && IsTransient(ex.InnerException);
    }

    private static bool HasPendingOrConflict(AccountState state, string taskId) =>
        state.Pending.Any(op => op.TaskId == taskId) || state.Conflicts.ContainsKey(taskId);

    private static TaskDto RequireLocalTask(AccountState state, string taskId) =>
        state.Tasks.TryGetValue(taskId, out var task)
            ? task
            : throw new InvalidOperationException("任务不在本地缓存中：" + taskId);

    private string BuildKey(string account, string databaseId) => $"{ServerUrl}|{databaseId}|{account}";

    private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private AccountState RequireState() => _state ?? throw new InvalidOperationException("请先登录");

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _generation++;
        _epochCts.Cancel();
        Api.Dispose();
        _store.Dispose();
        // An auto-sync task may still be unwinding after logout; it checks the
        // generation before touching state and releases the gate last.
    }
}
