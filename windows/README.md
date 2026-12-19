# Task Planner Windows 客户端

Windows 最小客户端：C# + WinForms（.NET 9），复用项目根 `sync-server/` 的本地同步 API。
本轮范围：账号登录、待办列表、创建、完成、删除、手动刷新、按账号保存增量游标、
分页拉取、409/410 冲突提示。离线队列、自动补传、后台通知与云端部署不在本轮。

## 目录

- `TaskPlanner.Sync/`：API 客户端、本地缓存与游标、登录会话（可单测/复用的类库）
- `TaskPlanner.Windows/`：WinForms 客户端
- `TaskPlanner.Acceptance/`：双会话验收控制台（独立数据目录，模拟两台设备）

## 构建

在项目根执行（需要 .NET SDK 9）：

```sh
dotnet build windows/TaskPlanner.Windows/TaskPlanner.Windows.csproj -c Release
dotnet build windows/TaskPlanner.Acceptance/TaskPlanner.Acceptance.csproj -c Release
```

## 启动本地服务与客户端

```sh
python -B sync-server/server.py --db .tmp/sync.sqlite add-account alice
python -B sync-server/server.py --db .tmp/sync.sqlite serve
dotnet run --project windows/TaskPlanner.Windows -c Release
```

客户端默认连接 `http://127.0.0.1:8765`，默认数据目录为
`%LOCALAPPDATA%\TaskPlanner\WindowsClient`。可用参数覆盖：

```sh
TaskPlanner.Windows.exe --server http://127.0.0.1:8765 --data-dir D:\path\to\data
```

本地状态 `state.json` 以「服务器地址 + 账号」为键，分别保存增量游标和任务缓存；
登录只使用会话 token（内存中），密码不落盘。

## 行为约定

- 刷新：按当前账号游标调用 `GET /v1/changes?after=...`；一页全部应用完才推进并保存
  游标，`hasMore=true` 时继续拉取下一页。
- 创建：新 UUID + 新 `operationId` + `baseVersion=0`，标题必填、描述可选。
- 完成：`PUT` 补丁 `{status: "DONE"}`。
- 删除：`DELETE` 后写删除标记；本地立即移除，变更流里保留删除标记。
- 409：提示其他客户端已修改，保留表单输入，由用户点「刷新」获取最新版本。
- 410/404：提示任务已被删除/不存在，刷新后更新列表。
- 401：提示重新登录。

## 验收

准备独立测试库（两个账号），启动服务后运行：

```sh
dotnet run --project windows/TaskPlanner.Acceptance -c Release -- \
  --server http://127.0.0.1:8765 --account alice --other-account bob \
  --password "测试密码" --work-dir .tmp/acceptance
```

验收覆盖：两个独立会话（独立数据目录）创建/刷新/完成/删除、旧版本 409、
另一账号隔离、105 条任务跨页拉取、游标持久化与同目录多账号游标隔离。
每次运行使用全新随机运行目录，但服务端测试库应是新建的（初始无任务/变更）。
