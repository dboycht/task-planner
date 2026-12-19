using TaskPlanner.Sync;

namespace TaskPlanner.Acceptance;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        try
        {
            var options = AcceptanceOptions.Parse(args);
            await RunAsync(options);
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
        var firstA = await sessionA.RefreshAsync();
        var firstB = await sessionB.RefreshAsync();
        Assert(firstA.Cursor == firstB.Cursor, "A、B 初始游标应一致");
        Assert(sessionA.Tasks.Count == 0 && sessionB.Tasks.Count == 0, "全新测试库初始任务应为空");
        Console.WriteLine($"[1/8] 两个独立会话登录并同步：cursor={firstA.Cursor}");

        var title = "Windows 验收任务 " + runId[..8];
        const string description = "由验收会话 A 创建";
        var created = await sessionA.CreateAsync(title, description);
        Assert(created.Version == 1 && created.Status == "TODO", "新建任务应为 v1 / TODO");
        Assert(sessionA.Tasks.ContainsKey(created.Id), "A 本地应立即保存新建任务");
        Assert(!sessionB.Tasks.ContainsKey(created.Id), "B 刷新前不应看到 A 新建的任务");

        await sessionB.RefreshAsync();
        var taskB = Require(sessionB, created.Id);
        Assert(taskB.Title == title && taskB.Description == description, "B 刷新后应看到 A 新建任务");
        Console.WriteLine("[2/8] A 新建 -> B 刷新可见");

        var doneByB = await sessionB.CompleteAsync(taskB);
        Assert(doneByB.Version == 2 && doneByB.Status == "DONE" && doneByB.CompletedAt is not null,
            "B 完成应得到 v2 / DONE 且带完成时间");

        var staleA = Require(sessionA, created.Id);
        Assert(staleA.Version == 1, "A 未刷新时本地仍是 v1");
        ApiException? conflict = null;
        try
        {
            await sessionA.CompleteAsync(staleA);
        }
        catch (ApiException ex) when (ex.StatusCode == 409)
        {
            conflict = ex;
        }
        Assert(conflict is not null, "A 用旧版本完成应得到 409");
        Assert(conflict!.Current is { Version: 2, Status: "DONE" }, "409 应携带当前 v2 / DONE 快照");
        Console.WriteLine("[3/8] 旧版本写入得到 409 并返回当前版本");

        await sessionA.RefreshAsync();
        var doneA = Require(sessionA, created.Id);
        Assert(doneA.Status == "DONE" && doneA.CompletedAt is not null, "A 刷新后应看到完成状态");
        Console.WriteLine("[4/8] B 完成 -> A 刷新可见");

        var taskBForDelete = Require(sessionB, created.Id);
        await sessionB.DeleteAsync(taskBForDelete);
        Assert(!sessionB.Tasks.ContainsKey(created.Id), "B 删除后本地应立即移除");

        await sessionA.RefreshAsync();
        Assert(!sessionA.Tasks.ContainsKey(created.Id), "A 刷新后应看不到已删除任务");
        await sessionB.RefreshAsync();
        Assert(!sessionB.Tasks.ContainsKey(created.Id), "B 再刷新仍应看不到已删除任务");
        Console.WriteLine("[5/8] B 删除 -> A 刷新消失");

        using var bob = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-bob"));
        await bob.LoginAsync(options.OtherAccount, options.Password);
        await bob.RefreshAsync();
        Assert(bob.Tasks.Count == 0, "另一个账号不应看到 alice 的任务");
        var bobPage = await bob.Api.GetChangesAsync(0);
        Assert(bobPage.Changes.Count == 0 && bobPage.Cursor == 0, "另一个账号的变更流应为空");
        var alicePage = await sessionA.Api.GetChangesAsync(0);
        Assert(alicePage.Changes.Any(change => change.Id == created.Id && change.Deleted),
            "alice 的变更流应包含该任务的删除标记");
        Console.WriteLine("[6/8] 另一账号隔离：列表与变更流均不含该任务");

        for (var i = 0; i < 105; i++)
        {
            await sessionA.CreateAsync($"分页任务 {runId[..6]}-{i:D3}", "");
        }
        Assert(sessionA.Tasks.Count == 105, "A 本地应有 105 条分页任务");
        Console.WriteLine("[7/8] A 连续创建 105 条任务");

        using var pager = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-pager"));
        await pager.LoginAsync(options.Account, options.Password);
        var pageResult = await pager.RefreshAsync();
        Assert(pageResult.Pages >= 2, $"应分页拉取（实际 {pageResult.Pages} 页）");
        Assert(pageResult.Applied == 108, $"应应用 108 条变更（实际 {pageResult.Applied}）");
        Assert(pager.Tasks.Keys.ToHashSet().SetEquals(sessionA.Tasks.Keys),
            "分页拉取后的任务集合应与 A 一致");
        Console.WriteLine($"[8/8] 分页拉取 {pageResult.Pages} 页 / {pageResult.Applied} 条变更，任务集合一致");

        var followUp = await pager.RefreshAsync();
        Assert(followUp.Pages == 1 && followUp.Applied == 0, "游标推进后再次刷新应无新变更");
        var cursorAfter = pager.Cursor;

        using var pagerRestart = new SyncSession(options.ServerUrl, Path.Combine(runDir, "client-pager"));
        await pagerRestart.LoginAsync(options.Account, options.Password);
        Assert(pagerRestart.Cursor == cursorAfter, "重启后应恢复已保存的游标");
        var afterRestart = await pagerRestart.RefreshAsync();
        Assert(afterRestart.Applied == 0 && pagerRestart.Tasks.Count == pager.Tasks.Count,
            "重启后的增量刷新应无重复变更");

        var sharedDirectory = Path.Combine(runDir, "client-shared");
        using var shared = new SyncSession(options.ServerUrl, sharedDirectory);
        await shared.LoginAsync(options.Account, options.Password);
        await shared.RefreshAsync();
        Assert(shared.Tasks.Count == pager.Tasks.Count, "共享目录首次登录应拉到相同任务集合");
        var aliceCursorInShared = shared.Cursor;

        shared.Logout();
        await shared.LoginAsync(options.OtherAccount, options.Password);
        await shared.RefreshAsync();
        Assert(shared.Tasks.Count == 0 && shared.Cursor == 0, "同一目录切换账号后游标与任务应各自独立");

        shared.Logout();
        await shared.LoginAsync(options.Account, options.Password);
        Assert(shared.Tasks.Count == pager.Tasks.Count, "切回账号应恢复该账号的任务缓存");
        Assert(shared.Cursor == aliceCursorInShared, "切回账号应恢复该账号的游标");

        Console.WriteLine("PASS: Windows 最小客户端验收（双会话同步、409 冲突、账号隔离、游标持久化与分页）");
    }

    private static TaskDto Require(SyncSession session, string id)
    {
        return session.Tasks.TryGetValue(id, out var task)
            ? task
            : throw new InvalidOperationException($"本地状态缺少任务 {id}");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException("断言失败：" + message);
        }
    }
}
