using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TaskPlanner.Sync;

namespace TaskPlanner.Acceptance;

internal static class SessionRecoveryChecks
{
    public static async Task Run(string workDirectory)
    {
        var root = Path.Combine(workDirectory, "session-recovery-" + Guid.NewGuid().ToString("N")[..8]);
        var directory = Path.Combine(root, "client");
        Directory.CreateDirectory(directory);
        var title = "Recovery-A-" + Guid.NewGuid().ToString("N")[..8];
        string taskId;
        string operationId;

        await using var server = new ScriptedServer(
            Reply.Json(200, LoginJson("tok-a1", "db-recovery")),
            Reply.Json(200, ChangesJson("db-recovery", "", 0)),
            Reply.DropConnection(),
            Reply.Json(401, "{\"error\":\"invalid_session\"}"),
            Reply.Json(401, "{\"error\":\"invalid_credentials\"}"),
            Reply.Json(200, LoginJson("tok-b1", "db-recovery")),
            Reply.Json(200, ChangesJson("db-recovery", "", 0)),
            Reply.Json(200, LoginJson("tok-a2", "db-recovery")),
            Reply.Json(200, "{}"),
            Reply.Json(200, "{}"),
            Reply.Json(200, ChangesJson("db-recovery", "", 1)));
        var url = $"http://127.0.0.1:{server.Port}";

        using (var initial = new SyncSession(url, directory))
        {
            await initial.LoginAsync("alice", "secret");
            await initial.RefreshAsync();
            var created = await initial.CreateAsync(title, "");
            taskId = created.Id;
            Assert(initial.PendingCount == 1, "离线新建后应保留 1 笔待同步操作");
            Assert(initial.Tasks.TryGetValue(taskId, out var local) && local.Title == title,
                "离线新建的任务应保存在本地缓存");
            operationId = ReadSinglePendingOperationId(directory, "alice");
            Assert(operationId.Length > 0, "待同步操作应带 operationId");
        }
        server.SetReply(8, Reply.Json(200, TaskJson(taskId, title)));
        server.SetReply(9, Reply.Json(200, ChangesJson("db-recovery", TaskJson(taskId, title), 1)));

        using (var restarted = new SyncSession(url, directory))
        {
            Assert(restarted.TryRestoreSavedSession(), "离线重启应恢复上次会话");
            Assert(restarted.Account == "alice" && restarted.PendingCount == 1,
                "离线重启后应保留账号 A 的待同步操作");
            Assert(restarted.Tasks.ContainsKey(taskId), "离线重启后待办应仍可见");
            var expired = await restarted.FlushAsync(force: true);
            Assert(expired.AuthExpired && expired.Completed == 0 && restarted.PendingCount == 1,
                "服务端 401 应报告登录失效且不丢弃待同步操作");
            Assert(ReadSinglePendingOperationId(directory, "alice") == operationId,
                "401 后原 operationId 应保持不变");
            restarted.Logout();
            Assert(!restarted.IsLoggedIn, "退出后不应保持登录态");
            Assert(!File.Exists(Path.Combine(directory, "session.credential")),
                "退出后应清除 DPAPI 会话凭据");
            Assert(ReadSinglePendingOperationId(directory, "alice") == operationId,
                "退出后账号 A 的待同步操作应保留");
        }

        using (var wrong = new SyncSession(url, directory))
        {
            try
            {
                await wrong.LoginAsync("alice", "wrong-secret");
                throw new InvalidOperationException("错误密码应被服务端拒绝");
            }
            catch (ApiException ex) when (ex.ErrorCode == "invalid_credentials")
            {
            }
            Assert(!wrong.IsLoggedIn, "错误密码登录失败后不应保持登录态");
        }
        Assert(ReadSinglePendingOperationId(directory, "alice") == operationId,
            "错误密码登录后账号 A 的待同步操作应保留");

        using (var other = new SyncSession(url, directory))
        {
            await other.LoginAsync("bob", "secret");
            Assert(other.PendingCount == 0 && other.Tasks.Count == 0,
                "账号 B 应有独立的空缓存与空队列");
            await other.RefreshAsync();
            var beforeFlush = server.Count;
            await other.FlushAsync(force: true);
            Assert(server.Count == beforeFlush, "账号 B 登录后不得重放账号 A 的待同步操作");
            Assert(other.PendingCount == 0, "账号 B 的队列应保持为空");
            Assert(ReadSinglePendingOperationId(directory, "alice") == operationId,
                "账号 B 登录后账号 A 的待同步操作应保留");
            Assert(server.Requests.Where(request => request.Authorization == "Bearer tok-b1")
                    .All(request => request.RequestLine.StartsWith("GET /v1/changes", StringComparison.Ordinal)),
                "账号 B 的令牌不得用于发送账号 A 的任务写入");
            other.Logout();
        }

        using (var relogin = new SyncSession(url, directory))
        {
            await relogin.LoginAsync("alice", "secret");
            Assert(relogin.PendingCount == 1 && relogin.Tasks.ContainsKey(taskId),
                "同一账号重新登录后应恢复待办与原待同步操作");
            var replayed = await relogin.FlushAsync(force: true);
            Assert(replayed.Completed == 1 && replayed.Pending == 0 && relogin.PendingCount == 0,
                "重新登录后应只补传一次原待同步操作");
            var put = server.Requests.Last(request => request.RequestLine.StartsWith("PUT ", StringComparison.Ordinal));
            using var body = JsonDocument.Parse(put.Body);
            Assert(body.RootElement.GetProperty("operationId").GetString() == operationId,
                "重新登录后补传必须复用原 operationId");
            Assert(put.Authorization == "Bearer tok-a2", "重登后补传应使用账号 A 的新会话令牌");

            var refreshed = await relogin.RefreshAsync();
            Assert(refreshed.Applied == 1 && relogin.Tasks.Count == 1,
                "云端回执与增量拉取应只有这一条任务");
            var beforeSecond = server.Count;
            await relogin.FlushAsync(force: true);
            Assert(server.Count == beforeSecond, "待同步队列已空，再次同步不应发出任务写入");
            var secondRefresh = await relogin.RefreshAsync();
            Assert(secondRefresh.Applied == 0 && relogin.Tasks.Count == 1,
                "再次增量刷新不应产生重复");
        }

        Assert(server.Count == server.ScriptedCount, "测试脚本中的响应应全部被消费");
        Console.WriteLine("[Q7] Session recovery: offline queue survives 401, wrong password and account switch; same-account re-login replays original operationId once");
    }

    private static string ReadSinglePendingOperationId(string directory, string account)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "state.json")));
        foreach (var entry in document.RootElement.GetProperty("accounts").EnumerateObject())
        {
            if (!entry.Name.EndsWith("|" + account, StringComparison.Ordinal))
            {
                continue;
            }
            Assert(entry.Name.Contains("|db-recovery|", StringComparison.Ordinal),
                "本地缓存键应包含数据库实例与账号");
            var pending = entry.Value.GetProperty("pending");
            Assert(pending.GetArrayLength() == 1, "账号 A 应保留且仅保留原待同步操作");
            var operationId = pending[0].GetProperty("operationId").GetString() ?? "";
            Assert(entry.Value.GetProperty("tasks").TryGetProperty(
                    pending[0].GetProperty("taskId").GetString() ?? "", out _),
                "账号 A 的本地任务缓存应保留");
            return operationId;
        }
        throw new InvalidOperationException("未找到账号 " + account + " 的本地状态");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("断言失败：" + message);
        }
    }

    private static string LoginJson(string token, string databaseId) =>
        "{\"token\":\"" + token + "\",\"expiresAt\":9999999999,\"databaseId\":\"" + databaseId + "\"}";

    private static string ChangesJson(string databaseId, string changes, long cursor) =>
        "{\"changes\":[" + changes + "],\"cursor\":" + cursor.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + ",\"hasMore\":false,\"databaseId\":\"" + databaseId + "\"}";

    private static string TaskJson(string id, string title) =>
        JsonSerializer.Serialize(new
        {
            id,
            title,
            description = "",
            status = "TODO",
            priority = 50,
            tags = Array.Empty<string>(),
            reminderPolicy = Array.Empty<object>(),
            version = 1,
            updatedAt = 1L,
            createdAt = 1L,
            deleted = false,
            completedAt = (long?)null,
        });

    private sealed record Reply(int Status, string Body, bool Drop = false)
    {
        public static Reply Json(int status, string body) => new(status, body);

        public static Reply DropConnection() => new(0, "", true);

        public byte[] ToBytes()
        {
            var bodyBytes = Encoding.UTF8.GetBytes(Body);
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {Status} {(Status == 200 ? "OK" : "Error")}\r\n"
                + "Content-Type: application/json\r\n"
                + $"Content-Length: {bodyBytes.Length}\r\n"
                + "Connection: close\r\n\r\n");
            var result = new byte[headers.Length + bodyBytes.Length];
            Buffer.BlockCopy(headers, 0, result, 0, headers.Length);
            Buffer.BlockCopy(bodyBytes, 0, result, headers.Length, bodyBytes.Length);
            return result;
        }
    }

    private sealed record CapturedRequest(string RequestLine, string Authorization, string Body);

    private sealed class ScriptedServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly List<Reply> _replies = new();
        private readonly List<CapturedRequest> _requests = new();
        private readonly object _gate = new();
        private readonly Task _loop;
        private int _replyIndex;

        public ScriptedServer(params Reply[] replies)
        {
            foreach (var reply in replies)
            {
                _replies.Add(reply);
            }
            ScriptedCount = replies.Length;
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int ScriptedCount { get; }

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _requests.Count;
                }
            }
        }

        public IReadOnlyList<CapturedRequest> Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests.ToArray();
                }
            }
        }

        public void SetReply(int index, Reply reply)
        {
            lock (_gate)
            {
                _replies[index] = reply;
            }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (SocketException)
                {
                    break;
                }
                using (client)
                {
                    try
                    {
                        using var stream = client.GetStream();
                        var captured = await ReadRequestAsync(stream, _cts.Token);
                        Reply? reply = null;
                        lock (_gate)
                        {
                            _requests.Add(captured);
                            if (_replyIndex < _replies.Count)
                            {
                                reply = _replies[_replyIndex++];
                            }
                        }
                        if (reply is null)
                        {
                            reply = Reply.Json(500, "{\"error\":\"unexpected_request\"}");
                        }
                        if (reply.Drop)
                        {
                            continue;
                        }
                        await stream.WriteAsync(reply.ToBytes(), _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch (IOException)
                    {
                    }
                }
            }
        }

        private static async Task<CapturedRequest> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
        {
            var buffer = new List<byte>();
            var chunk = new byte[4096];
            var headerEnd = -1;
            while (headerEnd < 0)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct);
                if (read == 0)
                {
                    throw new IOException("request ended before headers");
                }
                for (var i = 0; i < read; i++)
                {
                    buffer.Add(chunk[i]);
                }
                var searchFrom = Math.Max(0, buffer.Count - read - 3);
                for (var i = searchFrom; i + 3 < buffer.Count; i++)
                {
                    if (buffer[i] == (byte)'\r' && buffer[i + 1] == (byte)'\n'
                        && buffer[i + 2] == (byte)'\r' && buffer[i + 3] == (byte)'\n')
                    {
                        headerEnd = i + 4;
                        break;
                    }
                }
            }

            var headerText = Encoding.ASCII.GetString(buffer.ToArray(), 0, headerEnd);
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var requestLine = lines.Length > 0 ? lines[0] : "";
            var authorization = "";
            var contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase))
                {
                    authorization = line["Authorization:".Length..].Trim();
                }
                else if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength);
                }
            }
            var body = new byte[contentLength];
            var have = Math.Min(contentLength, Math.Max(0, buffer.Count - headerEnd));
            if (have > 0)
            {
                buffer.CopyTo(headerEnd, body, 0, have);
            }
            while (have < contentLength)
            {
                var read = await stream.ReadAsync(body.AsMemory(have, contentLength - have), ct);
                if (read == 0)
                {
                    break;
                }
                have += read;
            }
            return new CapturedRequest(requestLine, authorization, Encoding.UTF8.GetString(body, 0, have));
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try
            {
                await _loop;
            }
            catch (OperationCanceledException)
            {
            }
            catch (SocketException)
            {
            }
            _cts.Dispose();
        }
    }
}
