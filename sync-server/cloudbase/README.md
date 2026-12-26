# CloudBase 同步后端

HTTP 云函数沿用客户端的 `/v1` 接口。登录由 CloudBase Auth 校验用户名和密码，并返回会话、到期时间、刷新令牌、用户 ID 和数据库实例 ID。任务读取、写入和增量拉取由 PostgreSQL 函数执行，数据库按登录身份和测试账号白名单限制访问。

| 接口 | 说明 |
| --- | --- |
| `POST /v1/login` | 请求 `account`、`password`。返回 `token`、`expiresAt`（UTC Unix 秒）、`databaseId`，并新增 `refreshToken`、`subject`。 |
| `POST /v1/session/refresh` | 请求体只能含 `refreshToken`，不依赖旧访问令牌。调用 CloudBase Auth `/auth/v1/token` 的 `grant_type=refresh_token`（与登录同一默认应用标识），重新核对账号白名单和数据库实例，返回与登录相同的五个字段。CloudBase 刷新会轮换令牌。 |
| `GET /v1/changes`、`GET/PUT/DELETE /v1/tasks/{uuid}` | 沿用原有 Bearer 访问令牌和增量同步协议。 |

刷新错误映射：上游确认 `invalid_grant`、`INVALID_REFRESH_TOKEN`、`REFRESH_TOKEN_EXPIRED`、`REFRESH_TOKEN_DISABLED`、`REFRESH_TOKEN_EXHAUSTED`，或账号已撤销，返回 `401 invalid_session`；**实测 CloudBase 对已轮换掉的 refreshToken 返回 `404 {"error":"not_found","error_code":5}`，同样映射为 `401 invalid_session`**（兼容仅有 `error_code:5`）。限流返回 `429 rate_limited`；超时、网络错误、5xx 返回 `502 upstream_unavailable`；未确认的上游 4xx 返回 `502 upstream_auth_error`，不当作会话失效；上游响应缺字段返回 `502 unexpected_auth_response`。全部响应带 `Cache-Control: no-store`。令牌和请求体不写入日志。

CloudBase 控制台「身份认证 → Token 管理」应配置：访问令牌 2 小时、刷新令牌 30 天、最大会话数 3（同账号手机和 Windows 两端）。第三方部署环境须核对版本和当前配置，本机无部署权限时不能代替上线核对。

开发检查：在项目根执行 `node --check sync-server/cloudbase/index.js` 与 `node sync-server/cloudbase/check.js`。检查使用进程内假上游，不接触线上凭据。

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
