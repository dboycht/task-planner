# Task Planner Windows 客户端

Windows 最小客户端：C# + WinForms（.NET 9），复用项目根 `sync-server/` 的本地同步 API。
本轮范围：账号登录、待办列表、创建、完成、删除、手动刷新、按账号保存增量游标、
分页拉取、409/410 冲突提示、数据库实例隔离、数据目录独占、HTTPS/重定向安全、
持久化待上传队列、离线浏览与操作、离线重启恢复、联网自动补传与冲突处理。
后台通知与云端部署不在本轮。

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
同时保存每账号的待同步操作队列与冲突记录。登录只使用会话凭据（本地保存以便离线重启恢复
上次会话），密码不落盘。会话凭据通过 Windows DPAPI（CurrentUser）加密保存在
`session.credential`，记录内包含服务地址、账号、数据库实例、过期时间、token、refreshToken
与 subject，单文件原子替换；
`state.json` 只保存任务/游标/队列，不含任何会话元数据或 token，临时文件也不含明文 token。
退出登录会清除保存的会话凭据，但保留待同步队列。旧版明文格式与旧双文件格式（`state.json`
的 `lastSession` + `session.credential`）没有可靠绑定，加载时清除会话 metadata 与凭据并要求
重新登录（任务/游标/队列保留）；受保护凭据不可读或来自不同账号的错配文件同样拒绝恢复，
不触发网络请求且保留各账号数据。客户端独占数据目录（`state.lock`）：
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
- 409：记录冲突并保留本地待同步操作，由用户在「处理冲突」入口选择是否采用云端版本。
- 410/404：停止重放对应任务并保留待处理内容，界面显示冲突/远端已删除提示。
- 401：提示重新登录。会话过期时弹出「登录失效」并退回登录页，本地任务与待同步队列保留；
  登录页回填原账号并显示过期说明。同账号重新登录后按原 operationId 只补传一次；
  错误密码提示「账号或密码错误，请重新输入。」，改用其他账号不会重放前一账号的队列。

## 自动续期

- 登录响应新增 `refreshToken` 与 `subject`（服务器确认的用户 ID）。客户端只把它们写入
  DPAPI 加密的 `session.credential`；`state.json` 仍只放任务、游标、队列与冲突。
- 每次同步请求前，若访问令牌已过期或距到期 60 秒以内，先用 `POST /v1/session/refresh`
  刷新（请求体只含 `refreshToken`，不带旧访问令牌）。业务请求收到 401 时最多刷新一次，
  再用同一 `operationId` 与原请求体重试一次；重试仍 401 则判定会话失效。
- 刷新响应必须含新的访问令牌、轮换后的 refreshToken、expiresAt、subject 与 databaseId，
  且 subject（若旧记录有）和 databaseId 必须与当前会话一致。刷新成功后先原子落盘新令牌，
  再放行被串行等待的同步请求；并发同步等待同一次刷新。
- 明确失效（刷新接口 401，例如 `invalid_grant`/`REFRESH_TOKEN_EXPIRED`/`REFRESH_TOKEN_DISABLED`/
  `REFRESH_TOKEN_EXHAUSTED`，或账号被撤销）只清除会话凭据并要求重新登录，任务、游标、队列
  与原 operationId 保留。断网、超时、429、5xx 等暂时失败保留凭据和队列并退避重试；网络恢复
  回调与既有 2 秒定时器触发同一自动同步入口，补传成功后继续增量拉取。
- 退出登录、切换账号/服务时取消旧会话代次的工作；晚到的刷新结果不会重建已清除的凭据或
  覆盖新会话。没有 `refreshToken` 的旧凭据记录在访问令牌有效期内继续可用，到期后重新登录
  一次取得新会话（旧 DPAPI 记录仍可恢复，任务/队列不变）。
- 启动恢复会话后立即同步；运行期间定时器与系统联网回调（`NetworkAvailabilityChanged` /
  `NetworkAddressChanged`）触发同一自动同步入口。手动「刷新」仍强制补传并拉取变更。

## 离线队列与自动补传

- 新建、完成、删除先写入本地状态并立即显示（新建/完成显示「待同步」，删除保留为「待同步删除」），
  再尝试上传；网络不可用时操作留在持久化队列，重启后可恢复。
- 每笔待同步操作在入队时生成并持久化 `operationId` 与完整请求 JSON；每次尝试都使用同一份
  请求内容，收到成功回执后才出队。同一任务的操作按版本依赖顺序重放；不同任务互相独立，
  一个任务冲突不会阻塞其他任务。
- 409 记录云端当前版本与快照，保留本地操作，任务显示「冲突」；选中该任务后点「处理冲突」可
  选择放弃本地待同步操作并采用云端状态，或保留本地稍后处理。刷新遇到删除标记或写入收到
  410 时停止重放对应任务，保留待处理内容并显示「远端已删除」提示。刷新遇到删除标记时，
  客户端先用该任务已持久化的原请求向服务端确认：若是本机已提交但响应丢失的删除，则直接
  取出同一 operationId 的成功回执并出队；确认是其他端删除（410 等）才记录冲突并停止重放。
- 网络暂时失败进入退避重试（2/5/10/30/60 秒），界面定时器自动补传；「刷新」按钮强制补传并
  拉取云端变更。401 提示重新登录，队列与缓存保留，重新登录同账号后继续补传。
- 账号或数据库实例切换时队列/缓存/游标严格隔离；同地址重建数据库后旧实例的队列仍保留在
  `state.json` 中，不会发送到新库，界面会提示旧实例尚有 N 笔待同步操作。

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
缺少 `databaseId` 明确报错、按 `databaseId` 隔离缓存与换库后从 0 重拉，
以及离线队列持久化/重启恢复、409 冲突不阻塞独立任务、删除标记与 410 停止重放、
会话过期 401 后原队列/操作 ID 保留、错误密码与换账号不丢队列、同账号重登只补传一次（Q7），
以及自动续期 Q8（临近到期刷新与轮换落盘、冷启动恢复、401 刷新后原请求重试、明确失效与
暂时失败、subject/databaseId 不符、并发只刷新一次、退出代次取消、旧凭据兼容）。
每次运行使用全新随机运行目录，但服务端测试库应是新建的（初始无任务/变更）。
