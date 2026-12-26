using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Globalization;
using System.Text.Json;
using TaskPlanner.Sync;

namespace TaskPlanner.Acceptance;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var options = AcceptanceOptions.Parse(args);
            SessionMigrationChecks.Run(options.WorkDirectory);
            await SessionRecoveryChecks.Run(options.WorkDirectory);
            await SessionRefreshChecks.Run(options.WorkDirectory);
            await RunAsync(options);
            await RunFakeBackendChecksAsync(options.WorkDirectory);
            await RunQueueFakeChecksAsync(options.WorkDirectory);
            Console.WriteLine("PASS: Windows 最小客户端验收（双会话同步、409 冲突、账号隔离、游标持久化、分页、目录锁、传输安全、databaseId 隔离与换库、离线队列、冲突/删除停止重放、会话过期重登续传）");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAIL: " + ex.Message);
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    private static async Task RunAsync(AcceptanceOptions options)
    {
        Directory.CreateDirectory(options.WorkDirectory);
        var runId = Guid.NewGuid().ToString("N");
        var runDir = Path.Combine(options.WorkDirectory, "run-" + runId);
        Directory.CreateDirectory(runDir);

        using var sessionA = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-a"));
        using var sessionB = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-b"));

        await sessionA.LoginAsync(options.Account, options.Password);
        await sessionB.LoginAsync(options.Account, options.Password);
        Assert(sessionA.DatabaseId.Length > 0 && sessionA.DatabaseId == sessionB.DatabaseId,
            "登录响应应含相同的 databaseId");
        var firstA = await sessionA.RefreshAsync();
        var firstB = await sessionB.RefreshAsync();
        var stateA = File.ReadAllText(Path.Combine(runDir, "client-a", "state.json"));
        Assert(stateA.Contains(sessionA.DatabaseId) && stateA.Contains($"|{options.Account}"),
            "本地缓存键应包含 databaseId 与账号");
        Assert(firstA.Cursor == firstB.Cursor, "A、B 初始游标应一致");
        Assert(sessionA.Tasks.Count == 0 && sessionB.Tasks.Count == 0, "全新测试库初始任务应为空");
        Console.WriteLine($"[1/13] 两个独立会话登录并同步：cursor={firstA.Cursor} databaseId={sessionA.DatabaseId}");

        var title = "Windows 验收任务 " + runId[..8];
        const string description = "由验收会话 A 创建";
        var created = await sessionA.CreateAsync(title, description);
        Assert(created.Version == 1 && created.Status == "TODO", "新建任务应为 v1 / TODO");
        Assert(sessionA.Tasks.ContainsKey(created.Id), "A 本地应立即保存新建任务");
        Assert(!sessionB.Tasks.ContainsKey(created.Id), "B 刷新前不应看到 A 新建的任务");

        await sessionB.RefreshAsync();
        var taskB = Require(sessionB, created.Id);
        Assert(taskB.Title == title && taskB.Description == description, "B 刷新后应看到 A 新建任务");
        Console.WriteLine("[2/13] A 新建 -> B 刷新可见");

        var doneByB = await sessionB.CompleteAsync(taskB);
        Assert(doneByB.Version == 2 && doneByB.Status == "DONE" && doneByB.CompletedAt is not null,
            "B 完成应得到 v2 / DONE 且带完成时间");

        var staleA = Require(sessionA, created.Id);
        Assert(staleA.Version == 1, "A 未刷新时本地仍是 v1");
        await sessionA.CompleteAsync(staleA);
        var recorded = sessionA.GetConflict(created.Id);
        Assert(recorded is { Reason: "version_conflict", Remote: { Version: 2, Status: "DONE" } },
            "A 旧版本完成应记录版本冲突与云端当前 v2 / DONE");
        Assert(sessionA.CountPendingForTask(created.Id) >= 1, "冲突后应保留本地待同步操作");
        Assert(sessionA.GetTaskSyncLabel(created.Id) == "冲突", "冲突任务应显示冲突状态");
        Console.WriteLine("[3/13] 旧版本写入记录 409 冲突并保留本地待同步操作");

        await sessionA.ResolveConflictWithRemoteAsync(created.Id);
        Assert(sessionA.GetConflict(created.Id) is null && sessionA.CountPendingForTask(created.Id) == 0,
            "按云端处理后应清空该任务待同步与冲突");
        await sessionA.RefreshAsync();
        var doneA = Require(sessionA, created.Id);
        Assert(doneA.Status == "DONE" && doneA.CompletedAt is not null, "A 刷新后应看到完成状态");
        Console.WriteLine("[4/13] 冲突按云端处理后 A 刷新可见完成状态");

        var taskBForDelete = Require(sessionB, created.Id);
        await sessionB.DeleteAsync(taskBForDelete);
        Assert(!sessionB.Tasks.ContainsKey(created.Id), "B 删除后本地应立即移除");

        await sessionA.RefreshAsync();
        Assert(!sessionA.Tasks.ContainsKey(created.Id), "A 刷新后应看不到已删除任务");
        await sessionB.RefreshAsync();
        Assert(!sessionB.Tasks.ContainsKey(created.Id), "B 再刷新仍应看不到已删除任务");
        Console.WriteLine("[5/13] B 删除 -> A 刷新消失");

        using var bob = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-bob"));
        await bob.LoginAsync(options.OtherAccount, options.Password);
        await bob.RefreshAsync();
        Assert(bob.Tasks.Count == 0, "另一个账号不应看到 alice 的任务");
        var bobPage = await bob.Api.GetChangesAsync(0);
        Assert(bobPage.Changes.Count == 0 && bobPage.Cursor == 0, "另一个账号的变更流应为空");
        var alicePage = await sessionA.Api.GetChangesAsync(0);
        Assert(alicePage.Changes.Any(change => change.Id == created.Id && change.Deleted),
            "alice 的变更流应包含该任务的删除标记");
        Console.WriteLine("[6/13] 另一账号隔离：列表与变更流均不含该任务");

        for (var i = 0; i < 105; i++)
        {
            await sessionA.CreateAsync($"分页任务 {runId[..6]}-{i:D3}", "");
        }
        Assert(sessionA.Tasks.Count == 105, "A 本地应有 105 条分页任务");
        Console.WriteLine("[7/13] A 连续创建 105 条任务");

        int pagerTaskCount;
        long cursorAfter;
        using (var pager = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-pager")))
        {
            await pager.LoginAsync(options.Account, options.Password);
            var pageResult = await pager.RefreshAsync();
            Assert(pageResult.Pages >= 2, $"应分页拉取（实际 {pageResult.Pages} 页）");
            Assert(pageResult.Applied == 108, $"应应用 108 条变更（实际 {pageResult.Applied}）");
            Assert(pager.Tasks.Keys.ToHashSet().SetEquals(sessionA.Tasks.Keys),
                "分页拉取后的任务集合应与 A 一致");
            Console.WriteLine($"[8/13] 分页拉取 {pageResult.Pages} 页 / {pageResult.Applied} 条变更，任务集合一致");
            pagerTaskCount = pager.Tasks.Count;

            var followUp = await pager.RefreshAsync();
            Assert(followUp.Pages == 1 && followUp.Applied == 0, "游标推进后再次刷新应无新变更");
            cursorAfter = pager.Cursor;
        }

        using (var pagerRestart = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-pager")))
        {
            await pagerRestart.LoginAsync(options.Account, options.Password);
            Assert(pagerRestart.Cursor == cursorAfter, "重启后应恢复已保存的游标");
            var afterRestart = await pagerRestart.RefreshAsync();
            Assert(afterRestart.Applied == 0 && pagerRestart.Tasks.Count == pagerTaskCount,
                "重启后的增量刷新应无重复变更");
        }

        var sharedDirectory = Path.Combine(runDir, "client-shared");
        using var shared = new SyncSession(options.ServerUrl, sharedDirectory);
        await shared.LoginAsync(options.Account, options.Password);
        await shared.RefreshAsync();
        Assert(shared.Tasks.Count == pagerTaskCount, "共享目录首次登录应拉到相同任务集合");
        var aliceCursorInShared = shared.Cursor;

        shared.Logout();
        await shared.LoginAsync(options.OtherAccount, options.Password);
        await shared.RefreshAsync();
        Assert(shared.Tasks.Count == 0 && shared.Cursor == 0, "同一目录切换账号后游标与任务应各自独立");

        shared.Logout();
        await shared.LoginAsync(options.Account, options.Password);
        Assert(shared.Tasks.Count == pagerTaskCount, "切回账号应恢复该账号的任务缓存");
        Assert(shared.Cursor == aliceCursorInShared, "切回账号应恢复该账号的游标");

        var lockDirectory = Path.Combine(runDir, "client-lock");
        var lockHolder = new SyncSession(options.ServerUrl, lockDirectory);
        try
        {
            ExpectThrows<DataDirectoryInUseException>(
                () => new SyncSession(options.ServerUrl, lockDirectory),
                "同数据目录的第二个会话应被拒绝");
        }
        finally
        {
            lockHolder.Dispose();
        }
        using (var reopened = new SyncSession(options.ServerUrl, lockDirectory))
        {
            Assert(!reopened.IsLoggedIn, "释放锁后的新会话应为未登录状态");
        }
        Console.WriteLine("[9/13] 数据目录独占锁：第二个会话被拒绝，释放后可重开");
    }

    private static async Task RunFakeBackendChecksAsync(string workDirectory)
    {
        Directory.CreateDirectory(workDirectory);
        var root = Path.Combine(workDirectory, "fake-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        ExpectThrows<ArgumentException>(() => new ApiClient("http://example.com"), "非回环 HTTP 应被拒绝");
        ExpectThrows<ArgumentException>(() => new ApiClient("http://192.0.2.10:8765"), "非回环 IP HTTP 应被拒绝");
        using (var loop = new ApiClient("http://127.0.0.1:8765"))
        using (var localhost = new ApiClient("http://localhost:8765"))
        using (var ipv6 = new ApiClient("http://[::1]:8765"))
        using (var https = new ApiClient("https://example.com"))
        {
        }

        var validate = typeof(ApiClient).GetMethod("ValidateRedirect", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("缺少 ValidateRedirect 测试入口");
        void ExpectRedirect(Uri from, Uri to, string? expectedCode)
        {
            try
            {
                validate.Invoke(null, new object[] { from, to });
            }
            catch (TargetInvocationException ex) when (ex.InnerException is ApiException api)
            {
                if (expectedCode is not null && api.ErrorCode == expectedCode)
                {
                    return;
                }
                throw new InvalidOperationException(
                    "重定向策略失败：预期 " + (expectedCode ?? "允许") + "，实际 " + api.ErrorCode);
            }
            catch (TargetInvocationException ex)
            {
                throw new InvalidOperationException("重定向策略抛出非预期异常", ex.InnerException);
            }
            if (expectedCode is not null)
            {
                throw new InvalidOperationException("重定向应被拒绝：" + expectedCode);
            }
        }

        ExpectRedirect(new Uri("https://example.com/v1/login"), new Uri("http://example.com/v1/login"), "insecure_redirect");
        ExpectRedirect(new Uri("https://example.com/v1/login"), new Uri("https://other.example/v1/login"), "redirect_not_allowed");
        ExpectRedirect(new Uri("http://127.0.0.1:8765/v1/login"), new Uri("http://127.0.0.1:9999/v1/login"), "redirect_not_allowed");
        ExpectRedirect(new Uri("http://127.0.0.1:8765/v1/login"), new Uri("http://example.com/v1/login"), "insecure_redirect");
        ExpectRedirect(new Uri("https://example.com/v1/login"), new Uri("https://example.com/v2/login"), null);
        ExpectRedirect(new Uri("http://127.0.0.1:8765/v1/login"), new Uri("https://127.0.0.1:8765/v1/login"), null);

        await using (var redirectServer = new FakeServer(FakeResponse.Redirect("http://example.com/v1/login")))
        {
            using var client = new ApiClient($"http://127.0.0.1:{redirectServer.Port}");
            await ExpectApiErrorAsync(() => client.LoginAsync("alice", "secret"), "insecure_redirect");
            Assert(redirectServer.RequestCount == 1, "不得跟随不安全的重定向");
            Assert(client.Token is null, "被拒绝的重定向不应写入 token");
        }

        await using (var sameOrigin = new FakeServer(
            FakeResponse.Redirect("/v1/login2"),
            FakeResponse.Json(200, "{\"token\":\"tok\",\"expiresAt\":9999999999,\"databaseId\":\"db-x\"}")))
        {
            using var client = new ApiClient($"http://127.0.0.1:{sameOrigin.Port}");
            var login = await client.LoginAsync("alice", "secret");
            Assert(login.Token == "tok" && login.DatabaseId == "db-x", "同源安全重定向应被跟随");
            Assert(sameOrigin.RequestLines.Count == 2 && sameOrigin.RequestLines[1].Contains("/v1/login2"),
                "应重新请求重定向目标");
        }
        Console.WriteLine("[10/13] 传输安全：回环 HTTP 可用、非回环 HTTP 拒绝、重定向降级/跨源拒绝、同源重定向可跟随");

        await using (var oldLogin = new FakeServer(
            FakeResponse.Json(200, "{\"token\":\"tok\",\"expiresAt\":9999999999}")))
        {
            using var session = new SyncSession(
                $"http://127.0.0.1:{oldLogin.Port}", Path.Combine(root, "old-login"));
            await ExpectApiErrorAsync(() => session.LoginAsync("alice", "secret"), "missing_database_id");
            Assert(!session.IsLoggedIn && session.Api.Token is null, "缺少 databaseId 时不应进入登录态");
        }
        await using (var oldChanges = new FakeServer(
            FakeResponse.Json(200, "{\"token\":\"tok\",\"expiresAt\":9999999999,\"databaseId\":\"db-1\"}"),
            FakeResponse.Json(200, "{\"changes\":[],\"cursor\":0,\"hasMore\":false}")))
        {
            using var session = new SyncSession(
                $"http://127.0.0.1:{oldChanges.Port}", Path.Combine(root, "old-changes"));
            await session.LoginAsync("alice", "secret");
            await ExpectApiErrorAsync(() => session.RefreshAsync(), "missing_database_id");
        }
        Console.WriteLine("[11/13] 旧后端缺少 databaseId：登录与刷新均明确报错");

        var oldTask = TaskJson("old-task", "Old DB task");
        var newTask = TaskJson("new-task", "New DB task");
        await using (var isolated = new FakeServer(
            FakeResponse.Json(200, "{\"token\":\"tok1\",\"expiresAt\":9999999999,\"databaseId\":\"db-one\"}"),
            FakeResponse.Json(200, "{\"changes\":[" + oldTask + "],\"cursor\":3,\"hasMore\":false,\"databaseId\":\"db-one\"}"),
            FakeResponse.Json(200, "{\"token\":\"tok2\",\"expiresAt\":9999999999,\"databaseId\":\"db-two\"}"),
            FakeResponse.Json(200, "{\"changes\":[" + newTask + "],\"cursor\":1,\"hasMore\":false,\"databaseId\":\"db-two\"}")))
        {
            var dataDir = Path.Combine(root, "client-isolated");
            using (var first = new SyncSession($"http://127.0.0.1:{isolated.Port}", dataDir))
            {
                await first.LoginAsync("alice", "secret");
                await first.RefreshAsync();
                Assert(first.DatabaseId == "db-one" && first.Cursor == 3, "第一实例应使用 db-one 游标");
                Assert(first.Tasks.ContainsKey("old-task") && !first.Tasks.ContainsKey("new-task"),
                    "第一实例任务视图应来自 db-one");
            }
            using (var second = new SyncSession($"http://127.0.0.1:{isolated.Port}", dataDir))
            {
                await second.LoginAsync("alice", "secret");
                await second.RefreshAsync();
                Assert(second.DatabaseId == "db-two" && second.Cursor == 1, "第二实例应使用 db-two 游标");
                Assert(second.Tasks.ContainsKey("new-task") && !second.Tasks.ContainsKey("old-task"),
                    "新 databaseId 不应沿用旧缓存");
            }
            Assert(isolated.RequestLines.Count == 4 && isolated.RequestLines[3].Contains("after=0"),
                "换库后首次刷新应从 after=0 拉取");
        }
        Console.WriteLine("[12/13] 缓存与游标按 databaseId 隔离：同址/同账号换库不沿用旧视图");

        await using (var changed = new FakeServer(
            FakeResponse.Json(200, "{\"token\":\"tok\",\"expiresAt\":9999999999,\"databaseId\":\"db-one\"}"),
            FakeResponse.Json(200, "{\"changes\":[" + oldTask + "],\"cursor\":5,\"hasMore\":false,\"databaseId\":\"db-one\"}"),
            FakeResponse.Json(200, "{\"changes\":[" + newTask + "],\"cursor\":9,\"hasMore\":false,\"databaseId\":\"db-two\"}"),
            FakeResponse.Json(200, "{\"changes\":[" + newTask + "],\"cursor\":1,\"hasMore\":false,\"databaseId\":\"db-two\"}")))
        {
            using var session = new SyncSession(
                $"http://127.0.0.1:{changed.Port}", Path.Combine(root, "client-changed"));
            await session.LoginAsync("alice", "secret");
            await session.RefreshAsync();
            Assert(session.DatabaseId == "db-one" && session.Tasks.ContainsKey("old-task") && session.Cursor == 5,
                "首次刷新应加载 db-one 视图");
            var second = await session.RefreshAsync();
            Assert(session.DatabaseId == "db-two" && session.Cursor == 1, "实例变化后应切到 db-two 并重置游标");
            Assert(session.Tasks.ContainsKey("new-task") && !session.Tasks.ContainsKey("old-task"),
                "实例变化后应清掉旧任务");
            Assert(second.Applied == 1 && changed.RequestLines.Count == 4
                && changed.RequestLines[3].Contains("after=0"), "实例变化后应从 0 重拉");
        }
        Console.WriteLine("[13/13] 会话中数据库实例变化：丢弃旧页、清空旧视图并从 0 重拉");
    }

    private static async Task RunQueueFakeChecksAsync(string workDirectory)
    {
        Directory.CreateDirectory(workDirectory);
        var root = Path.Combine(workDirectory, "queue-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);

        var t1 = TaskJson("q1-t1", "Q1 Complete");
        var t2 = TaskJson("q1-t2", "Q1 Delete");
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-q1", "db-q1")),
            FakeResponse.Json(200, ChangesJson("db-q1", t1 + "," + t2, 2)),
            FakeResponse.DropConnection(),
            FakeResponse.Json(200, TaskJson("q1-t1", "Q1 Complete", 2, "DONE", false, 111)),
            FakeResponse.Json(200, TaskJson("q1-t2", "", 2, "TODO", true))))
        {
            var url = $"http://127.0.0.1:{server.Port}";
            var dataDir = Path.Combine(root, "q1");
            using (var session = new SyncSession(url, dataDir))
            {
                await session.LoginAsync("alice", "secret");
                await session.RefreshAsync();
                Assert(session.Tasks.Count == 2, "Q1 初始应缓存 2 条任务");
                await session.CompleteAsync(Require(session, "q1-t1"));
                Assert(session.PendingCount == 1, "Q1 响应丢失后完成操作应入队");
                await session.DeleteAsync(Require(session, "q1-t2"));
                Assert(session.PendingCount == 2, "Q1 退避期间删除操作应继续入队");
                Assert(session.GetTaskSyncLabel("q1-t1") == "待同步", "Q1 完成待同步标签");
                Assert(session.GetTaskSyncLabel("q1-t2") == "待同步删除", "Q1 删除待同步标签");
                Assert(session.ActiveTasks.Any(task => task.Id == "q1-t2" && task.Deleted),
                    "Q1 待同步删除任务应保留在本地视图");
            }
            Assert(server.RequestCount == 3, "Q1 退避期间不应继续发送请求");

            using (var restored = new SyncSession(url, dataDir))
            {
                Assert(restored.TryRestoreSavedSession(), "Q1 离线重启应恢复上次会话");
                Assert(restored.IsLoggedIn && restored.PendingCount == 2, "Q1 离线重启应恢复待同步队列");
                Assert(restored.Tasks.ContainsKey("q1-t1") && restored.Tasks.ContainsKey("q1-t2"),
                    "Q1 离线重启应恢复任务缓存");
                var flush = await restored.FlushAsync(force: true);
                Assert(flush.Completed == 2 && flush.Pending == 0 && restored.PendingCount == 0,
                    "Q1 重连后应按序补传 2 笔");
                var t1Done = Require(restored, "q1-t1");
                Assert(t1Done.Status == "DONE" && t1Done.Version == 2, "Q1 完成后应应用服务端回执");
                Assert(!restored.Tasks.ContainsKey("q1-t2"), "Q1 删除成功后应移除本地任务");
                Assert(server.RequestCount == 5, "Q1 补传应分别请求完成与删除");
            }
        }
        Console.WriteLine("[Q1] 模拟离线：完成/删除入队持久化，离线重启恢复，按序补传成功");

        var a1 = TaskJson("q2-a1", "Q2 A1");
        var a2 = TaskJson("q2-a2", "Q2 A2");
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-q2", "db-q2")),
            FakeResponse.Json(200, ChangesJson("db-q2", a1 + "," + a2, 2)),
            FakeResponse.DropConnection(),
            FakeResponse.Json(409, "{\"error\":\"version_conflict\",\"current\":"
                + TaskJson("q2-a1", "Q2 A1", 2, "DONE", false, 111) + "}"),
            FakeResponse.Json(200, TaskJson("q2-a2", "Q2 A2", 2, "DONE", false, 222))))
        {
            using var session = new SyncSession($"http://127.0.0.1:{server.Port}", Path.Combine(root, "q2"));
            await session.LoginAsync("alice", "secret");
            await session.RefreshAsync();
            await session.CompleteAsync(Require(session, "q2-a1"));
            await session.CompleteAsync(Require(session, "q2-a2"));
            Assert(session.PendingCount == 2, "Q2 两笔完成应入队");
            var flush = await session.FlushAsync(force: true);
            var conflict = session.GetConflict("q2-a1");
            Assert(conflict is { Reason: "version_conflict", Remote: { Version: 2, Status: "DONE" } },
                "Q2 冲突应记录云端当前版本");
            Assert(session.CountPendingForTask("q2-a1") == 1 && session.GetTaskSyncLabel("q2-a1") == "冲突",
                "Q2 冲突任务应保留待同步操作并显示冲突");
            Assert(session.CountPendingForTask("q2-a2") == 0 && Require(session, "q2-a2").Status == "DONE"
                && session.GetTaskSyncLabel("q2-a2") == "已同步", "Q2 冲突任务不得阻塞独立任务");
            Assert(flush.Completed == 1 && flush.Conflicts == 1, "Q2 应完成 1 笔并记录 1 个冲突");
            Assert(server.RequestCount == 5, "Q2 应有 5 次请求");
        }
        Console.WriteLine("[Q2] 模拟冲突：409 记录云端版本并保留本地操作，独立任务继续补传");

        var d1 = TaskJson("q3-d1", "Q3 D1");
        var d1Marker = TaskJson("q3-d1", "", 2, "TODO", true);
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-q3a", "db-q3a")),
            FakeResponse.Json(200, ChangesJson("db-q3a", d1, 1)),
            FakeResponse.DropConnection(),
            FakeResponse.Json(200, ChangesJson("db-q3a", d1Marker, 2)),
            FakeResponse.Json(410, "{\"error\":\"task_deleted\",\"current\":" + d1Marker + "}")))
        {
            using var session = new SyncSession($"http://127.0.0.1:{server.Port}", Path.Combine(root, "q3a"));
            await session.LoginAsync("alice", "secret");
            await session.RefreshAsync();
            await session.CompleteAsync(Require(session, "q3-d1"));
            Assert(session.PendingCount == 1, "Q3a 完成操作应入队");
            await session.RefreshAsync();
            var conflict = session.GetConflict("q3-d1");
            Assert(conflict is { Reason: "remote_deleted", Remote: { Deleted: true } },
                "Q3a 删除标记应记录远端已删除");
            Assert(session.Tasks.ContainsKey("q3-d1") && session.CountPendingForTask("q3-d1") == 1,
                "Q3a 应保留本地待处理内容");
            Assert(session.GetTaskSyncLabel("q3-d1") == "远端已删除", "Q3a 应显示远端已删除");
            Assert(server.RequestCount == 5, "Q3a 刷新应先向服务端确认原操作");
            var before = server.RequestCount;
            var flush = await session.FlushAsync(force: true);
            Assert(flush.Attempted == 0 && server.RequestCount == before, "Q3a 远端已删除任务不得再重放");
        }
        Console.WriteLine("[Q3a] 模拟删除标记：刷新收到删除标记后停止重放并保留待处理内容");

        var g1 = TaskJson("q3-g1", "Q3 G1");
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-q3b", "db-q3b")),
            FakeResponse.Json(200, ChangesJson("db-q3b", g1, 1)),
            FakeResponse.DropConnection(),
            FakeResponse.Json(410, "{\"error\":\"task_deleted\",\"current\":"
                + TaskJson("q3-g1", "", 2, "TODO", true) + "}")))
        {
            using var session = new SyncSession($"http://127.0.0.1:{server.Port}", Path.Combine(root, "q3b"));
            await session.LoginAsync("alice", "secret");
            await session.RefreshAsync();
            await session.CompleteAsync(Require(session, "q3-g1"));
            var flush = await session.FlushAsync(force: true);
            var conflict = session.GetConflict("q3-g1");
            Assert(conflict is { Reason: "remote_deleted", Remote: { Deleted: true } },
                "Q3b 410 应记录远端已删除");
            Assert(session.CountPendingForTask("q3-g1") == 1
                && session.GetTaskSyncLabel("q3-g1") == "远端已删除",
                "Q3b 410 后应保留待同步内容并显示远端已删除");
            Assert(flush.Conflicts == 1 && flush.Completed == 0, "Q3b 应记录冲突且未完成操作");
        }
        Console.WriteLine("[Q3b] 模拟 410：记录远端删除并停止重放，保留待同步内容");

        var legacyDir = Path.Combine(root, "q4-legacy");
        Directory.CreateDirectory(legacyDir);
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-legacy-new", "db-legacy"))))
        {
            var url = $"http://127.0.0.1:{server.Port}";
            var key = $"{url}|db-legacy|alice";
            var legacyState = new Dictionary<string, object?>
            {
                ["accounts"] = new Dictionary<string, object?>
                {
                    [key] = new Dictionary<string, object?>
                    {
                        ["cursor"] = 0L,
                        ["tasks"] = new Dictionary<string, object?>(),
                        ["pending"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["operationId"] = "op-legacy",
                                ["taskId"] = "task-legacy",
                                ["method"] = "PUT",
                                ["baseVersion"] = 0L,
                                ["requestJson"] = "{}",
                                ["createdAt"] = 1L,
                            },
                        },
                        ["conflicts"] = new Dictionary<string, object?>(),
                    },
                },
                ["lastSession"] = new Dictionary<string, object?>
                {
                    ["serverUrl"] = url,
                    ["account"] = "alice",
                    ["databaseId"] = "db-legacy",
                    ["token"] = "PLAINTEXT-TOKEN",
                    ["expiresAt"] = 9999999999L,
                },
            };
            File.WriteAllText(
                Path.Combine(legacyDir, "state.json"),
                JsonSerializer.Serialize(legacyState, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            using var session = new SyncSession(url, legacyDir);
            Assert(!session.TryRestoreSavedSession(), "legacy plaintext session must require login");
            var statePath = Path.Combine(legacyDir, "state.json");
            Assert(!File.ReadAllText(statePath).Contains("PLAINTEXT-TOKEN"),
                "legacy plaintext token must be removed");
            Assert(!AnyFileContains(legacyDir, "PLAINTEXT-TOKEN"),
                "no state or temporary file may keep the legacy plaintext token");
            await session.LoginAsync("alice", "secret");
            Assert(session.PendingCount == 1, "legacy queue must survive migration and re-login");
            Assert(!File.ReadAllText(statePath).Contains("tok-legacy-new"),
                "state.json must not contain the new bearer token");
            Assert(!AnyFileContains(legacyDir, "tok-legacy-new"),
                "no state or temporary file may contain the bearer token");
        }
        Console.WriteLine("[Q4a] 旧明文 token 迁移：清除明文并要求重新登录，任务/队列保留");

        var credDir = Path.Combine(root, "q4-credential");
        var credTask = TaskJson("q4-task", "Q4 Task");
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-cred-1", "db-cred")),
            FakeResponse.Json(200, ChangesJson("db-cred", credTask, 1)),
            FakeResponse.DropConnection(),
            FakeResponse.Json(200, LoginJson("tok-cred-2", "db-cred"))))
        {
            var url = $"http://127.0.0.1:{server.Port}";
            string firstToken;
            using (var session = new SyncSession(url, credDir))
            {
                await session.LoginAsync("alice", "secret");
                await session.RefreshAsync();
                firstToken = session.Api.Token ?? "";
                Assert(firstToken.Length > 0, "login token should be available");
                await session.CompleteAsync(Require(session, "q4-task"));
                Assert(session.PendingCount == 1, "response-loss completion should stay queued");
                var stateText = File.ReadAllText(Path.Combine(credDir, "state.json"));
                Assert(!stateText.Contains(firstToken), "state.json must not contain bearer token");
                Assert(File.Exists(Path.Combine(credDir, "session.credential")),
                    "DPAPI credential file should exist");
                Assert(!AnyFileContains(credDir, firstToken),
                    "no state or temporary file may contain the plaintext bearer token");
                Assert(!Directory.GetFiles(credDir, "*.tmp").Any(),
                    "no temporary credential/state files should remain");
            }
            File.WriteAllBytes(Path.Combine(credDir, "session.credential"), new byte[] { 1, 2, 3, 4, 5 });
            using (var session = new SyncSession(url, credDir))
            {
                Assert(!session.TryRestoreSavedSession(),
                    "unreadable protected credential must not restore the session");
                Assert(!File.ReadAllText(Path.Combine(credDir, "state.json")).Contains("tok-cred-1"),
                    "state.json still must not contain the token");
                await session.LoginAsync("alice", "secret");
                Assert(session.PendingCount == 1,
                    "pending queue must survive unreadable credential and re-login");
                Assert(session.Tasks.ContainsKey("q4-task"),
                    "cached task must survive unreadable credential and re-login");
                Assert(!AnyFileContains(credDir, "tok-cred-1") && !AnyFileContains(credDir, "tok-cred-2"),
                    "tokens must stay out of all files");
            }
        }
        Console.WriteLine("[Q4b] DPAPI 凭据保护：状态/临时文件无 token；凭据不可读时重新登录且队列仍在");

        var deleteTask = TaskJson("q4-del", "Q4 Delete");
        var deleteMarker = TaskJson("q4-del", "", 2, "TODO", true);
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-del", "db-del")),
            FakeResponse.Json(200, ChangesJson("db-del", deleteTask, 1)),
            FakeResponse.DropConnection(),
            FakeResponse.Json(200, ChangesJson("db-del", deleteMarker, 2)),
            FakeResponse.Json(200, deleteMarker)))
        {
            using var session = new SyncSession(
                $"http://127.0.0.1:{server.Port}", Path.Combine(root, "q4-del"));
            await session.LoginAsync("alice", "secret");
            await session.RefreshAsync();
            await session.DeleteAsync(Require(session, "q4-del"));
            Assert(session.PendingCount == 1 && session.GetTaskSyncLabel("q4-del") == "待同步删除",
                "Q4c response-loss delete should stay queued");
            await session.RefreshAsync();
            Assert(session.ConflictCount == 0 && session.PendingCount == 0,
                "Q4c refresh must confirm own delete and dequeue without conflict");
            Assert(!session.Tasks.ContainsKey("q4-del"), "Q4c confirmed delete should remove the local task");
            Assert(server.RequestCount == 5, "Q4c should confirm with the persisted DELETE request");
        }
        Console.WriteLine("[Q4c] 本机删除响应丢失：先拉取再确认并出队，不误报远端冲突");

        var mixedDir = Path.Combine(root, "q5-mixed");
        var recordSourceDir = Path.Combine(root, "q5-record-b");
        await using (var server = new FakeServer(
            FakeResponse.Json(200, LoginJson("tok-B", "db-B")),
            FakeResponse.Json(200, LoginJson("tok-A", "db-A"))))
        {
            var url = $"http://127.0.0.1:{server.Port}";
            using (var bSession = new SyncSession(url, recordSourceDir))
            {
                await bSession.LoginAsync("bob", "secret");
            }
            var credentialB = File.ReadAllBytes(Path.Combine(recordSourceDir, "session.credential"));
            Directory.CreateDirectory(mixedDir);
            var keyA = $"{url}|db-A|alice";
            var legacyMixedState = new Dictionary<string, object?>
            {
                ["accounts"] = new Dictionary<string, object?>
                {
                    [keyA] = new Dictionary<string, object?>
                    {
                        ["cursor"] = 0L,
                        ["tasks"] = new Dictionary<string, object?>(),
                        ["pending"] = new object[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["operationId"] = "op-mixed",
                                ["taskId"] = "task-mixed",
                                ["method"] = "PUT",
                                ["baseVersion"] = 0L,
                                ["requestJson"] = "{}",
                                ["createdAt"] = 1L,
                            },
                        },
                        ["conflicts"] = new Dictionary<string, object?>(),
                    },
                },
                ["lastSession"] = new Dictionary<string, object?>
                {
                    ["serverUrl"] = url,
                    ["account"] = "alice",
                    ["databaseId"] = "db-A",
                    ["expiresAt"] = 9999999999L,
                },
            };
            var mixedStatePath = Path.Combine(mixedDir, "state.json");
            File.WriteAllText(
                mixedStatePath,
                JsonSerializer.Serialize(legacyMixedState, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            File.WriteAllBytes(Path.Combine(mixedDir, "session.credential"), credentialB);
            var requestsBefore = server.RequestCount;
            using var session = new SyncSession(url, mixedDir);
            Assert(!session.TryRestoreSavedSession(), "old two-file sessions from different logins must be rejected");
            Assert(server.RequestCount == requestsBefore, "rejected restore must not make network requests");
            Assert(!File.ReadAllText(mixedStatePath).Contains("lastSession"),
                "legacy lastSession metadata must be cleared");
            Assert(!File.Exists(Path.Combine(mixedDir, "session.credential")),
                "mismatched credential must be cleared");
            await session.LoginAsync("alice", "secret");
            Assert(session.PendingCount == 1, "account A queue must remain after clearing mismatched session");
        }
        Console.WriteLine("[Q5] 旧双文件来自不同登录：恢复拒绝、无网络请求，账号 A 队列保留");
    }

    private static string LoginJson(string token, string databaseId) =>
        "{\"token\":\"" + token + "\",\"expiresAt\":9999999999,\"databaseId\":\"" + databaseId + "\"}";

    private static string ChangesJson(string databaseId, string changes, long cursor) =>
        "{\"changes\":[" + changes + "],\"cursor\":" + cursor.ToString(CultureInfo.InvariantCulture)
        + ",\"hasMore\":false,\"databaseId\":\"" + databaseId + "\"}";

    private static string TaskJson(
        string id,
        string title,
        long version = 1,
        string status = "TODO",
        bool deleted = false,
        long completedAt = 0)
    {
        var completed = completedAt > 0 ? completedAt.ToString(CultureInfo.InvariantCulture) : "null";
        return "{\"id\":\"" + id + "\",\"title\":\"" + title
            + "\",\"description\":\"\",\"status\":\"" + status + "\",\"priority\":50,\"tags\":[],\"reminderPolicy\":[],"
            + "\"version\":" + version.ToString(CultureInfo.InvariantCulture)
            + ",\"updatedAt\":1,\"createdAt\":1,\"deleted\":" + (deleted ? "true" : "false")
            + ",\"completedAt\":" + completed + "}";
    }

    private static TaskDto Require(SyncSession session, string id)
    {
        return session.Tasks.TryGetValue(id, out var task)
            ? task
            : throw new InvalidOperationException($"本地状态缺少任务 {id}");
    }

    private static void ExpectThrows<T>(Action action, string what) where T : Exception
    {
        try
        {
            action();
        }
        catch (T)
        {
            return;
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException(what + "：预期 " + typeof(T).Name + "，实际 " + ex.GetType().Name);
        }
        throw new InvalidOperationException(what + "：预期抛出 " + typeof(T).Name);
    }

    private static async Task<ApiException> ExpectApiErrorAsync(Func<Task> action, string expectedCode)
    {
        try
        {
            await action();
        }
        catch (ApiException ex) when (ex.ErrorCode == expectedCode)
        {
            return ex;
        }
        catch (ApiException ex)
        {
            throw new InvalidOperationException($"预期错误码 {expectedCode}，实际 {ex.ErrorCode}：{ex.Message}");
        }
        throw new InvalidOperationException($"预期 ApiException({expectedCode})，但调用成功");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("断言失败：" + message);
        }
    }

    private static bool AnyFileContains(string directory, string text)
    {
        var needle = Encoding.UTF8.GetBytes(text);
        foreach (var file in Directory.GetFiles(directory))
        {
            if (Path.GetFileName(file) == "state.lock")
            {
                continue;
            }
            if (File.ReadAllBytes(file).AsSpan().IndexOf(needle) >= 0)
            {
                return true;
            }
        }
        return false;
    }

    private sealed record FakeResponse(
        int Status,
        string Reason,
        string Body,
        string? Location = null,
        bool Drop = false)
    {
        public static FakeResponse Json(int status, string body) => new(status, "OK", body);

        public static FakeResponse Redirect(string location) => new(302, "Found", "", location);

        public static FakeResponse DropConnection() => new(0, "", "", null, true);

        public byte[] ToBytes()
        {
            var bodyBytes = Encoding.UTF8.GetBytes(Body);
            var builder = new StringBuilder();
            builder.Append($"HTTP/1.1 {Status} {Reason}\r\n");
            builder.Append("Content-Type: application/json\r\n");
            builder.Append($"Content-Length: {bodyBytes.Length}\r\n");
            if (Location is not null)
            {
                builder.Append($"Location: {Location}\r\n");
            }
            builder.Append("Connection: close\r\n\r\n");
            var headers = Encoding.ASCII.GetBytes(builder.ToString());
            var result = new byte[headers.Length + bodyBytes.Length];
            Buffer.BlockCopy(headers, 0, result, 0, headers.Length);
            Buffer.BlockCopy(bodyBytes, 0, result, headers.Length, bodyBytes.Length);
            return result;
        }
    }

    private sealed class FakeServer : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Queue<FakeResponse> _responses = new();
        private readonly List<string> _requestLines = new();
        private readonly object _gate = new();
        private readonly Task _loop;

        public FakeServer(params FakeResponse[] responses)
        {
            foreach (var response in responses)
            {
                _responses.Enqueue(response);
            }
            _listener.Start();
            _loop = Task.Run(AcceptLoopAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public int RequestCount
        {
            get
            {
                lock (_gate)
                {
                    return _requestLines.Count;
                }
            }
        }

        public IReadOnlyList<string> RequestLines
        {
            get
            {
                lock (_gate)
                {
                    return _requestLines.ToArray();
                }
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
                        var requestLine = await ReadRequestAsync(stream, _cts.Token);
                        FakeResponse? response = null;
                        lock (_gate)
                        {
                            _requestLines.Add(requestLine);
                            if (_responses.Count > 0)
                            {
                                response = _responses.Dequeue();
                            }
                        }
                        response ??= new FakeResponse(500, "Internal Server Error", "{\"error\":\"unexpected_request\"}");
                        if (response.Drop)
                        {
                            continue;
                        }
                        await stream.WriteAsync(response.ToBytes(), _cts.Token);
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

        private static async Task<string> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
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
            var contentLength = 0;
            foreach (var line in lines.Skip(1))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    int.TryParse(line.AsSpan("Content-Length:".Length).Trim(), out contentLength);
                }
            }
            var bodyRead = Math.Max(0, buffer.Count - headerEnd);
            while (bodyRead < contentLength)
            {
                var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct);
                if (read == 0)
                {
                    break;
                }
                bodyRead += read;
            }
            return requestLine;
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
