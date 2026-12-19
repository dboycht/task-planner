# Task Planner Windows 客户端

Windows 最小客户端：C# + WinForms（.NET 9），复用项目根 `sync-server/` 的本地同步 API。
本轮范围：账号登录、待办列表、创建、完成、删除、手动刷新、按账号保存增量游标、
分页拉取、409/410 冲突提示、数据库实例隔离、数据目录独占、HTTPS/重定向安全。
离线队列、自动补传、后台通知与云端部署不在本轮。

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

本地状态 `state.json` 以「服务器地址 + 数据库实例标识 + 账号」为键，分别保存增量游标和任务缓存；
登录只使用会话 token（内存中），密码不落盘。客户端独占数据目录（`state.lock`）：
第二个进程使用同一目录时会提示被占用并拒绝写入，需关闭其他窗口或用 `--data-dir` 指定独立目录。

## 行为约定

- 传输安全：仅本机回环地址（`localhost`、`127.0.0.0/8`、`::1`）允许 `http://`；
  其他地址必须使用 `https://`，在发送账号密码或令牌前拒绝。禁用自动重定向，
  同源可安全跟随；拒绝 HTTPS→HTTP 降级、非回环 HTTP 目标及跨源重定向。
- 数据库实例：登录响应与变更响应带 `databaseId`。同一 SQLite 文件重启后保持不变，
  重建/替换数据库后变化；缓存与游标按 `databaseId` 隔离。会话中检测到实例变化会
  丢弃旧页、清空旧视图并从游标 0 重拉。后端缺少 `databaseId` 时明确报版本过旧。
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
另一账号隔离、105 条任务跨页拉取、游标持久化与同目录多账号游标隔离、
数据目录独占锁、非回环 HTTP 拒绝、重定向降级/跨源拒绝与同源跟随、
缺少 `databaseId` 明确报错、按 `databaseId` 隔离缓存与换库后从 0 重拉。
每次运行使用全新随机运行目录，但服务端测试库应是新建的（初始无任务/变更）。
