# CloudBase 同步后端

HTTP 云函数沿用客户端的 `/v1` 接口。登录由 CloudBase Auth 校验用户名和密码，并返回会话、到期时间和数据库实例 ID。任务读取、写入和增量拉取由 PostgreSQL 函数执行，数据库按登录身份和测试账号白名单限制访问。

| 文件 | 职责 |
| --- | --- |
| `schema.sql` | 创建同步表和 RPC，按账号维护游标，在事务内处理版本、重复写入和删除标记。 |
| `index.js` | 接收登录、增量拉取与任务请求，调用 CloudBase Auth 和 PostgreSQL RPC，返回客户端约定的响应。 |
| `scf_bootstrap` | 启动 Node.js HTTP 服务，监听 9000 端口。 |

## 测试环境部署

1. 在 CloudBase PostgreSQL SQL 编辑器执行 `schema.sql`。
2. 在身份认证中准备专用测试账号，并将对应的 Auth 用户 ID 登记到 `task_planner.accounts.owner_id`。
3. 将 `index.js` 和可执行的 `scf_bootstrap` 放在 ZIP 根目录，部署为 Node.js 24 HTTP 云函数。函数名为 `task-planner-sync`，环境变量 `TASK_PLANNER_CLOUDBASE_ENV` 填该环境 ID。
4. 在 HTTPS 网关将 `/task-planner` 路由绑定到该函数。客户端使用含这个路径的 HTTPS 基础地址，请求由函数处理登录和会话鉴权。

## 验收结果

云端 HTTPS 接口测试通过登录、同账号的独立会话共享数据、账号隔离、任务写入、增量拉取、完成、重复提交、版本冲突和删除。

实机验收沿用 `276dfcc` 的 Windows 客户端和安卓调试 APK。OPPO PKS110 运行 Android 16，关闭 Wi-Fi 后使用移动数据。Windows 11 使用独立 Wi-Fi，直接连接 CloudBase。

| 项目 | 结果 |
| --- | --- |
| 安卓离线新建 | PASS。断网时任务 A 在安卓可见，Windows 在线刷新后无 A。 |
| 恢复移动数据后补传 | PASS。Windows 只收到一条 A，再次同步无新增变更。 |
| 完成状态双向同步 | PASS。Windows 完成 A 后安卓收到。Windows 新建 B，安卓完成后 Windows 收到。 |

三项均无失败或同步报错。两条验收任务保留在测试账号下，均已完成。逐步实机记录见私有协作仓提交 `3c26cbd` 的 `task-planner/DAILY.md`。
