using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using TaskPlanner.Sync;

namespace TaskPlanner.Acceptance;

internal static class SessionRefreshChecks
{
    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    public static async Task Run(string workDirectory)
    {
        var root = Path.Combine(workDirectory, "session-refresh-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        await PreExpiryRotationAndRestoreAsync(Path.Combine(root, "rotation"));
        await Business401RefreshAndReplayAsync(Path.Combine(root, "replay"));
        await RefreshRejectedClearsCredentialOnlyAsync(Path.Combine(root, "reject"));
        await TransientRefreshFailuresRetryAsync(Path.Combine(root, "transient"));
        await ScopeMismatchClearsCredentialAsync(Path.Combine(root, "scope"));
        await ConcurrentRefreshIsSingleAsync(Path.Combine(root, "concurrent"));
        await LogoutDuringRefreshDoesNotResurrectAsync(Path.Combine(root, "epoch"));
        await LegacyRecordWithoutRefreshTokenStillWorksAsync(Path.Combine(root, "legacy"));
        Console.WriteLine(
            "[Q8] Session refresh: pre-expiry rotation and DPAPI restore, 401 refresh-and-replay, "
            + "definitive vs transient errors, scope mismatch, concurrent refresh, logout epoch, legacy record");
    }

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private static async Task PreExpiryRotationAndRestoreAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var refreshBodies = new List<string>();
        var changesTokens = new List<string>();
        var refreshRequests = new List<RefreshHttpRequest>();
        var next = new Dictionary<string, (string Token, long ExpiresAt, string Refresh, string Subject)>
        {
            ["refresh-1"] = ("access-2", Now() + 30, "refresh-2", "subject-alice"),
            ["refresh-2"] = ("access-3", Now() + 30, "refresh-3", "subject-alice"),
            ["refresh-3"] = ("access-4", Now() + 7200, "refresh-4", "subject-alice"),
        };
        await using var server = new MiniHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/login")
            {
                return Task.FromResult(Reply.Json(
                    200, SessionJson("access-1", Now() + 30, "db-1", "refresh-1", "subject-alice")));
            }
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                refreshRequests.Add(request);
                refreshBodies.Add(request.Body);
                using var document = JsonDocument.Parse(request.Body);
                var refreshToken = document.RootElement.GetProperty("refreshToken").GetString() ?? "";
                if (!next.TryGetValue(refreshToken, out var issued))
                {
                    return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                }
                return Task.FromResult(Reply.Json(
                    200, SessionJson(issued.Token, issued.ExpiresAt, "db-1", issued.Refresh, issued.Subject)));
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v1/changes", StringComparison.Ordinal))
            {
                changesTokens.Add(request.Authorization);
                return Task.FromResult(Reply.Json(200, ChangesJson("db-1", 0)));
            }
            return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
        });

        using (var session = new SyncSession(server.Url, directory))
        {
            await session.LoginAsync("alice", "secret");
            Assert(session.HasRefreshToken && session.Subject == "subject-alice",
                "登录后应保存 refreshToken 与 subject");
            Assert(session.TokenExpiresAt <= Now() + 60, "测试登录应处于 60 秒刷新窗口内");
            var result = await session.RefreshAsync();
            Assert(result.Applied == 0, "刷新后增量拉取应为空");
        }
        Assert(refreshBodies.Count == 1, "临近到期时首次同步前应自动刷新一次");
        AssertRefreshBody(refreshBodies[0], "refresh-1");
        Assert(refreshRequests[0].Authorization == "", "刷新请求不应依赖旧访问令牌");
        Assert(changesTokens.SequenceEqual(new[] { "Bearer access-2" }),
            "刷新后的增量请求应使用新的访问令牌");
        NoPlaintext(directory, "access-1", "access-2", "refresh-1", "refresh-2");

        using (var session = new SyncSession(server.Url, directory))
        {
            Assert(session.TryRestoreSavedSession(), "冷启动应恢复新版 DPAPI 会话");
            Assert(session.Account == "alice" && session.Subject == "subject-alice" && session.HasRefreshToken,
                "恢复的会话应含账号、subject 与刷新令牌");
            Assert(session.Api.Token == "access-2", "恢复的会话应使用落盘的最新访问令牌");
            await session.RefreshAsync();
        }
        Assert(refreshBodies.Count == 2, "重启后临近到期应再次刷新");
        AssertRefreshBody(refreshBodies[1], "refresh-2");
        Assert(changesTokens[^1] == "Bearer access-3", "第二次刷新后应使用新访问令牌");

        using (var session = new SyncSession(server.Url, directory))
        {
            Assert(session.TryRestoreSavedSession(), "第二次重启应恢复轮换后的会话");
            Assert(session.Api.Token == "access-3", "重启后应得到上一次轮换并落盘的访问令牌");
            await session.RefreshAsync();
        }
        Assert(refreshBodies.Count == 3, "第三次刷新应使用落盘的最新刷新令牌");
        AssertRefreshBody(refreshBodies[2], "refresh-3");
        Assert(changesTokens[^1] == "Bearer access-4", "第三次刷新应使用 access-4");

        using (var session = new SyncSession(server.Url, directory))
        {
            Assert(session.TryRestoreSavedSession(), "最后一次重启应恢复会话");
            Assert(session.Api.Token == "access-4", "应恢复最终轮换的访问令牌");
            await session.RefreshAsync();
        }
        Assert(refreshBodies.Count == 3, "访问令牌远离到期时不应触发刷新");
        Assert(changesTokens[^1] == "Bearer access-4", "远离到期的同步继续使用当前访问令牌");
        NoPlaintext(directory, "access-3", "access-4", "refresh-3", "refresh-4");
    }

    private static async Task Business401RefreshAndReplayAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var refreshBodies = new List<string>();
        var putBodies = new List<string>();
        var putTokens = new List<string>();
        var changesTokens = new List<string>();
        var refreshCalls = 0;
        var revision = 1;
        var acceptedAccess = "not-yet-valid";
        var acceptedRefresh = "refresh-1";
        var forceChanges401 = false;
        await using var server = new MiniHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/login")
            {
                return Task.FromResult(Reply.Json(
                    200, SessionJson("access-1", Now() + 7200, "db-1", "refresh-1", "subject-alice")));
            }
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                refreshCalls++;
                refreshBodies.Add(request.Body);
                using var document = JsonDocument.Parse(request.Body);
                if (document.RootElement.GetProperty("refreshToken").GetString() != acceptedRefresh)
                {
                    return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                }
                revision++;
                acceptedAccess = "access-" + revision;
                acceptedRefresh = "refresh-" + revision;
                return Task.FromResult(Reply.Json(
                    200, SessionJson(acceptedAccess, Now() + 7200, "db-1", acceptedRefresh, "subject-alice")));
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v1/changes", StringComparison.Ordinal))
            {
                if (forceChanges401)
                {
                    forceChanges401 = false;
                    return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                }
                if (request.Authorization != "Bearer " + acceptedAccess)
                {
                    return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                }
                changesTokens.Add(request.Authorization);
                return Task.FromResult(Reply.Json(200, ChangesJson("db-1", 0)));
            }
            if (request.Method == "PUT" && request.Path.StartsWith("/v1/tasks/", StringComparison.Ordinal))
            {
                putBodies.Add(request.Body);
                putTokens.Add(request.Authorization);
                if (request.Authorization != "Bearer " + acceptedAccess)
                {
                    return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                }
                var taskId = request.Path["/v1/tasks/".Length..];
                return Task.FromResult(Reply.Json(200, PutReply(taskId, request.Body)));
            }
            return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
        });

        using var session = new SyncSession(server.Url, directory);
        await session.LoginAsync("alice", "secret");
        var created = await session.CreateAsync("RefreshReplay", "");
        Assert(session.PendingCount == 0 && session.GetTaskSyncLabel(created.Id) == "已同步",
            "401 后刷新成功应重放原操作并出队");
        Assert(refreshCalls == 1, "业务请求遇 401 应刷新一次");
        Assert(putBodies.Count == 2, "401 后应以同一请求重试一次");
        Assert(putBodies.Distinct().Count() == 1, "重试必须复用原请求内容与原 operationId");
        Assert(putTokens.SequenceEqual(new[] { "Bearer access-1", "Bearer access-2" }),
            "重试应使用刷新后的新访问令牌");
        Assert(session.Api.Token == "access-2", "重放后会话应持有新访问令牌");
        AssertRefreshBody(refreshBodies[0], "refresh-1");
        using (var body = JsonDocument.Parse(putBodies[0]))
        {
            Assert(body.RootElement.GetProperty("operationId").GetString()?.Length == 36,
                "原 operationId 必须保持不变");
        }

        forceChanges401 = true;
        var pulled = await session.RefreshAsync();
        Assert(refreshCalls == 2, "增量请求遇 401 也应刷新一次");
        Assert(pulled.Applied == 0 && session.Api.Token == "access-3", "刷新后的增量请求应使用新令牌");
        Assert(changesTokens.SequenceEqual(new[] { "Bearer access-3" }), "增量请求应重试成功");
        AssertRefreshBody(refreshBodies[1], "refresh-2");
        NoPlaintext(directory, "access-1", "access-2", "access-3", "refresh-1", "refresh-2", "refresh-3");
    }

    private static async Task RefreshRejectedClearsCredentialOnlyAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var refreshCalls = 0;
        await using var server = new MiniHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/login")
            {
                return Task.FromResult(Reply.Json(
                    200, SessionJson("access-1", Now() + 7200, "db-1", "refresh-1", "subject-alice")));
            }
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                refreshCalls++;
                return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v1/changes", StringComparison.Ordinal))
            {
                return request.Authorization == "Bearer access-1"
                    ? Task.FromResult(Reply.Json(200, ChangesJson("db-1", 5)))
                    : Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
            }
            if (request.Method == "PUT" && request.Path.StartsWith("/v1/tasks/", StringComparison.Ordinal))
            {
                return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
            }
            return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
        });

        string operationId;
        using (var session = new SyncSession(server.Url, directory))
        {
            await session.LoginAsync("alice", "secret");
            var pulled = await session.RefreshAsync();
            Assert(pulled.Cursor == 5 && session.Cursor == 5, "刷新失败前应已保存游标");
            try
            {
                await session.CreateAsync("RefreshRejected", "");
                throw new InvalidOperationException("刷新令牌被拒时应报告登录失效");
            }
            catch (ApiException ex) when (ex.StatusCode == 401)
            {
            }
            Assert(refreshCalls == 1, "刷新凭据被拒后不应再次尝试刷新");
            Assert(session.PendingCount == 1, "刷新被拒后待同步队列必须保留");
            Assert(session.Cursor == 5, "刷新被拒后游标必须保留");
            Assert(!File.Exists(Path.Combine(directory, "session.credential")),
                "明确的会话失效应清除 DPAPI 凭据");
            Assert(session.Api.Token is null && !session.HasRefreshToken,
                "内存中的访问令牌与刷新令牌也应清空");
            operationId = ReadSinglePendingOperationId(directory);
            Assert(operationId.Length == 36, "原 operationId 应仍在持久化队列中");
        }

        using (var reopened = new SyncSession(server.Url, directory))
        {
            Assert(!reopened.TryRestoreSavedSession(), "凭据清除后重启不应恢复登录");
            Assert(ReadSinglePendingOperationId(directory) == operationId,
                "凭据清除后队列及原 operationId 仍应保留");
        }
    }

    private static async Task TransientRefreshFailuresRetryAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var modes = new Queue<string>(new[] { "rate", "broken", "drop", "malformed", "success" });
        var refreshCalls = 0;
        var putBodies = new List<string>();
        var putTokens = new List<string>();
        var acceptedAccess = "not-yet-valid";
        const string acceptedRefresh = "refresh-1";
        await using var server = new MiniHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/login")
            {
                return Task.FromResult(Reply.Json(
                    200, SessionJson("access-1", Now() + 7200, "db-1", "refresh-1", "subject-alice")));
            }
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                refreshCalls++;
                using (var document = JsonDocument.Parse(request.Body))
                {
                    if (document.RootElement.GetProperty("refreshToken").GetString() != acceptedRefresh)
                    {
                        return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                    }
                }
                var mode = modes.Dequeue();
                switch (mode)
                {
                    case "rate":
                        return Task.FromResult(Reply.Json(429, "{\"error\":\"rate_limited\"}"));
                    case "broken":
                        return Task.FromResult(Reply.Json(500, "{\"error\":\"upstream_unavailable\"}"));
                    case "drop":
                        return Task.FromResult(Reply.DropConnection());
                    case "malformed":
                        return Task.FromResult(Reply.Json(
                            200,
                            JsonSerializer.Serialize(new
                            {
                                token = "access-bad",
                                expiresAt = Now() + 7200,
                                databaseId = "db-1",
                                subject = "subject-alice",
                            }, WebJson)));
                    default:
                        acceptedAccess = "access-2";
                        return Task.FromResult(Reply.Json(
                            200, SessionJson("access-2", Now() + 7200, "db-1", "refresh-2", "subject-alice")));
                }
            }
            if (request.Method == "PUT" && request.Path.StartsWith("/v1/tasks/", StringComparison.Ordinal))
            {
                putBodies.Add(request.Body);
                putTokens.Add(request.Authorization);
                if (request.Authorization != "Bearer " + acceptedAccess)
                {
                    return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
                }
                var taskId = request.Path["/v1/tasks/".Length..];
                return Task.FromResult(Reply.Json(200, PutReply(taskId, request.Body)));
            }
            return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
        });

        using var session = new SyncSession(server.Url, directory);
        await session.LoginAsync("alice", "secret");
        var created = await session.CreateAsync("TransientRefresh", "");
        Assert(session.PendingCount == 1 && session.Api.Token == "access-1",
            "刷新失败为暂时性时保留队列与旧访问令牌");
        Assert(File.Exists(Path.Combine(directory, "session.credential")),
            "暂时性刷新失败不得清除凭据");
        Assert(created.Title == "TransientRefresh", "本地任务应已保存");

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await session.FlushAsync(force: true);
            Assert(result.TransientFailure && !result.AuthExpired && result.Pending == 1,
                "429/5xx/断连/畸形响应应保持可重试语义");
            Assert(session.PendingCount == 1 && session.Api.Token == "access-1",
                "暂时性刷新失败后应保留队列和旧会话");
            Assert(File.Exists(Path.Combine(directory, "session.credential")),
                "暂时性刷新失败后应保留 DPAPI 凭据");
        }

        var succeeded = await session.FlushAsync(force: true);
        Assert(succeeded.Completed == 1 && succeeded.Pending == 0 && !succeeded.TransientFailure,
            "暂时性失败后下一次刷新成功应补传原操作");
        Assert(refreshCalls == 5, "4 次暂时性刷新失败 + 1 次成功");
        Assert(session.Api.Token == "access-2", "成功刷新后应使用新访问令牌");
        Assert(putBodies.Distinct().Count() == 1 && putTokens[^1] == "Bearer access-2",
            "补传应复用同一请求体并使用新令牌");
        Assert(session.Subject == "subject-alice", "subject 应保持不变");
        NoPlaintext(directory, "access-1", "access-2", "refresh-1", "refresh-2");
    }

    private static async Task ScopeMismatchClearsCredentialAsync(string directory)
    {
        foreach (var mismatch in new[] { "subject", "database" })
        {
            var subdirectory = Path.Combine(directory, mismatch);
            Directory.CreateDirectory(subdirectory);
            var refreshCalls = 0;
            await using var server = new MiniHttpServer(request =>
            {
                if (request.Method == "POST" && request.Path == "/v1/login")
                {
                    return Task.FromResult(Reply.Json(
                        200, SessionJson("access-1", Now() + 30, "db-1", "refresh-1", "subject-alice")));
                }
                if (request.Method == "POST" && request.Path == "/v1/session/refresh")
                {
                    refreshCalls++;
                    var subject = mismatch == "subject" ? "subject-other" : "subject-alice";
                    var databaseId = mismatch == "database" ? "db-other" : "db-1";
                    return Task.FromResult(Reply.Json(
                        200, SessionJson("access-2", Now() + 3600, databaseId, "refresh-2", subject)));
                }
                if (request.Method == "PUT" && request.Path.StartsWith("/v1/tasks/", StringComparison.Ordinal))
                {
                    return Task.FromResult(Reply.Json(200, PutReply(request.Path["/v1/tasks/".Length..], request.Body)));
                }
                return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
            });

            using (var session = new SyncSession(server.Url, subdirectory))
            {
                await session.LoginAsync("alice", "secret");
                try
                {
                    await session.CreateAsync("ScopeMismatch", "");
                    throw new InvalidOperationException("刷新返回不同 subject/databaseId 必须拒绝");
                }
                catch (ApiException ex) when (ex.StatusCode == 401)
                {
                }
                Assert(refreshCalls == 1, "scope 不符时应只尝试一次刷新");
                Assert(session.PendingCount == 1 && session.Cursor == 0,
                    "scope 不符时待同步队列与游标应保留");
                Assert(File.Exists(Path.Combine(subdirectory, "state.json"))
                       && ReadSinglePendingOperationId(subdirectory).Length == 36,
                    "scope 不符时原 operationId 应仍在持久化队列中");
                Assert(!File.Exists(Path.Combine(subdirectory, "session.credential")),
                    "scope 不符应清除 DPAPI 凭据");
                Assert(session.Api.Token is null && !session.HasRefreshToken && session.Subject == "",
                    "scope 不符应清空内存中的会话凭据");
            }
            using (var reopened = new SyncSession(server.Url, subdirectory))
            {
                Assert(!reopened.TryRestoreSavedSession(), "scope 不符清除凭据后重启不应恢复登录");
                Assert(ReadSinglePendingOperationId(subdirectory).Length == 36,
                    "scope 不符后原队列仍应保留");
            }
        }
    }

    private static async Task ConcurrentRefreshIsSingleAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var refreshCalls = 0;
        var changesTokens = new List<string>();
        await using var server = new MiniHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/login")
            {
                return Task.FromResult(Reply.Json(
                    200, SessionJson("access-1", Now() + 30, "db-1", "refresh-1", "subject-alice")));
            }
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                refreshCalls++;
                return Task.FromResult(Reply.Json(
                    200, SessionJson("access-2", Now() + 3600, "db-1", "refresh-2", "subject-alice")));
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v1/changes", StringComparison.Ordinal))
            {
                changesTokens.Add(request.Authorization);
                return request.Authorization == "Bearer access-2"
                    ? Task.FromResult(Reply.Json(200, ChangesJson("db-1", 0)))
                    : Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
            }
            return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
        });

        using var session = new SyncSession(server.Url, directory);
        await session.LoginAsync("alice", "secret");
        var results = await Task.WhenAll(session.RefreshAsync(), session.RefreshAsync());
        Assert(results.All(result => result.Applied == 0), "并发刷新请求应都成功");
        Assert(refreshCalls == 1, "并发同步请求应等待并复用同一次刷新");
        Assert(changesTokens.SequenceEqual(new[] { "Bearer access-2", "Bearer access-2" }),
            "等待刷新的请求应先等新令牌落盘再放行");
        Assert(session.Api.Token == "access-2" && session.HasRefreshToken, "会话应持有轮换后的令牌");
    }

    private static async Task LogoutDuringRefreshDoesNotResurrectAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var seen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCalls = 0;
        await using var server = new MiniHttpServer(async request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/login")
            {
                return Reply.Json(
                    200, SessionJson("access-1", Now() + 30, "db-1", "refresh-1", "subject-alice"));
            }
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                Interlocked.Increment(ref refreshCalls);
                seen.TrySetResult();
                await release.Task;
                return Reply.Json(
                    200, SessionJson("access-2", Now() + 3600, "db-1", "refresh-2", "subject-alice"));
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v1/changes", StringComparison.Ordinal))
            {
                return Reply.Json(200, ChangesJson("db-1", 0));
            }
            return Reply.Json(404, "{\"error\":\"route_not_found\"}");
        });

        var session = new SyncSession(server.Url, directory);
        try
        {
            await session.LoginAsync("alice", "secret");
            var pendingRefresh = session.RefreshAsync();
            await seen.Task.WaitAsync(TimeSpan.FromSeconds(5));
            session.Logout();
            Assert(!session.IsLoggedIn, "退出后不应保持登录状态");
            Assert(!File.Exists(Path.Combine(directory, "session.credential")),
                "退出后应立即清除 DPAPI 凭据");
            release.TrySetResult();

            Exception? error = null;
            try
            {
                await pendingRefresh;
            }
            catch (Exception ex)
            {
                error = ex;
            }
            Assert(error is OperationCanceledException,
                "退出后晚到的刷新工作应被取消，实际：" + (error?.GetType().Name ?? "completed"));
            Assert(!File.Exists(Path.Combine(directory, "session.credential")),
                "晚到的刷新结果不得在新会话代次中重建凭据");
            Assert(!session.IsLoggedIn, "退出后不应因晚到结果重新登录");
            Assert(refreshCalls == 1, "刷新请求应只发出一次");
        }
        finally
        {
            release.TrySetResult();
            session.Dispose();
        }
    }

    private static async Task LegacyRecordWithoutRefreshTokenStillWorksAsync(string directory)
    {
        Directory.CreateDirectory(directory);
        var refreshCalls = 0;
        await using var server = new MiniHttpServer(request =>
        {
            if (request.Method == "POST" && request.Path == "/v1/session/refresh")
            {
                refreshCalls++;
                return Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
            }
            if (request.Method == "GET" && request.Path.StartsWith("/v1/changes", StringComparison.Ordinal))
            {
                return request.Authorization == "Bearer legacy-access"
                    ? Task.FromResult(Reply.Json(200, ChangesJson("db-1", 3)))
                    : Task.FromResult(Reply.Json(401, "{\"error\":\"invalid_session\"}"));
            }
            return Task.FromResult(Reply.Json(404, "{\"error\":\"route_not_found\"}"));
        });

        using (var store = new LocalStateStore(directory))
        {
            store.SaveSessionRecord(new SessionRecord
            {
                Version = 1,
                ServerUrl = server.Url,
                Account = "alice",
                DatabaseId = "db-1",
                Token = "legacy-access",
                ExpiresAt = Now() + 3600,
            });
        }
        using (var session = new SyncSession(server.Url, directory))
        {
            Assert(session.TryRestoreSavedSession(), "无刷新令牌的旧凭据记录在有效期内应可恢复");
            Assert(!session.HasRefreshToken && session.Subject == "",
                "旧凭据记录不应凭空获得刷新令牌或 subject");
            var result = await session.RefreshAsync();
            Assert(result.Cursor == 3 && session.Cursor == 3, "旧凭据在有效期内应继续同步");
            Assert(refreshCalls == 0, "没有刷新令牌时不应调用刷新接口");
        }
    }

    private static string SessionJson(string token, long expiresAt, string databaseId, string refreshToken, string subject) =>
        JsonSerializer.Serialize(new { token, expiresAt, databaseId, refreshToken, subject }, WebJson);

    private static string ChangesJson(string databaseId, long cursor) =>
        JsonSerializer.Serialize(new
        {
            changes = Array.Empty<object>(),
            cursor,
            hasMore = false,
            databaseId,
        }, WebJson);

    private static string PutReply(string taskId, string requestBody)
    {
        using var document = JsonDocument.Parse(requestBody);
        var root = document.RootElement;
        var baseVersion = root.TryGetProperty("baseVersion", out var versionElement) ? versionElement.GetInt64() : 0L;
        var title = "";
        var description = "";
        if (root.TryGetProperty("patch", out var patch) && patch.ValueKind == JsonValueKind.Object)
        {
            if (patch.TryGetProperty("title", out var titleElement)) title = titleElement.GetString() ?? "";
            if (patch.TryGetProperty("description", out var descriptionElement)) description = descriptionElement.GetString() ?? "";
        }
        return JsonSerializer.Serialize(new
        {
            id = taskId,
            title,
            description,
            status = "TODO",
            priority = 50,
            tags = Array.Empty<string>(),
            reminderPolicy = Array.Empty<object>(),
            version = baseVersion + 1,
            updatedAt = 1L,
            createdAt = 1L,
            deleted = false,
            completedAt = (long?)null,
        }, WebJson);
    }

    private static void AssertRefreshBody(string body, string expectedRefreshToken)
    {
        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        Assert(root.EnumerateObject().Count() == 1, "刷新请求体只能含 refreshToken");
        Assert(root.GetProperty("refreshToken").GetString() == expectedRefreshToken,
            "刷新请求应使用当前保存的 refreshToken");
    }

    private static string ReadSinglePendingOperationId(string directory)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "state.json")));
        foreach (var account in document.RootElement.GetProperty("accounts").EnumerateObject())
        {
            var pending = account.Value.GetProperty("pending");
            if (pending.GetArrayLength() == 0)
            {
                continue;
            }
            Assert(pending.GetArrayLength() == 1, "应保留且仅保留一条原待同步操作");
            return pending[0].GetProperty("operationId").GetString() ?? "";
        }
        throw new InvalidOperationException("未找到待同步操作");
    }

    private static void NoPlaintext(string directory, params string[] secrets)
    {
        foreach (var file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
        {
            if (Path.GetFileName(file) == "state.lock")
            {
                continue;
            }
            var text = Encoding.UTF8.GetString(File.ReadAllBytes(file));
            foreach (var secret in secrets)
            {
                Assert(!text.Contains(secret, StringComparison.Ordinal),
                    $"明文令牌/刷新令牌不得出现在 {Path.GetFileName(file)}");
            }
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("断言失败：" + message);
        }
    }

    private sealed record RefreshHttpRequest(string Method, string Path, string Authorization, string Body);

    private sealed record Reply(int Status, string Body, bool Drop = false)
    {
        public static Reply Json(int status, string body) => new(status, body);

        public static Reply DropConnection() => new(0, "", true);
    }

    private sealed class MiniHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Func<RefreshHttpRequest, Task<Reply>> _handler;
        private readonly Task _loop;

        public MiniHttpServer(Func<RefreshHttpRequest, Task<Reply>> handler)
        {
            _handler = handler;
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public string Url => $"http://127.0.0.1:{Port}";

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
                        var request = await ReadRequestAsync(stream, _cts.Token);
                        Reply reply;
                        try
                        {
                            reply = await _handler(request);
                        }
                        catch
                        {
                            reply = Reply.Json(500, "{\"error\":\"fake_handler_failed\"}");
                        }
                        if (reply.Drop)
                        {
                            continue;
                        }
                        var body = Encoding.UTF8.GetBytes(reply.Body);
                        var header = Encoding.ASCII.GetBytes(
                            $"HTTP/1.1 {reply.Status} {(reply.Status == 200 ? "OK" : "Error")}\r\n"
                            + "Content-Type: application/json\r\n"
                            + $"Content-Length: {body.Length}\r\n"
                            + "Connection: close\r\n\r\n");
                        await stream.WriteAsync(header, _cts.Token);
                        await stream.WriteAsync(body, _cts.Token);
                        await stream.FlushAsync(_cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (IOException)
                    {
                    }
                    catch (SocketException)
                    {
                    }
                }
            }
        }

        private static async Task<RefreshHttpRequest> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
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
            var parts = requestLine.Split(' ');
            var method = parts.Length > 0 ? parts[0] : "";
            var path = parts.Length > 1 ? parts[1] : "";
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
            return new RefreshHttpRequest(method, path, authorization, Encoding.UTF8.GetString(body, 0, have));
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
