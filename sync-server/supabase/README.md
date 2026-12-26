# Supabase 同步网关

与 CloudBase 后端提供同一组 `/v1` 契约，但认证与数据面改用 Supabase Auth + PostgREST + PostgreSQL RPC。客户端只用现有接口，不需要改协议。

| 文件 | 作用 |
| --- | --- |
| `functions/task-planner-sync/index.js` | Supabase Edge Function。登录、刷新令牌、`/v1/changes`、`/v1/tasks/{uuid}` 路由；Auth 用 `/auth/v1/token`，数据用 `/rest/v1/rpc/task_planner_sync_v1`。 |
| `schema.sql` | 与 CloudBase 相同的 `task_planner` 表、`auth.uid()` 账号白名单与 `changes` RPC。在 Supabase SQL Editor 执行一次。 |
| `check.js` | 离线契约检查（假 Supabase upstream，不访问真实项目，不需要凭据）。 |
| `live-check.mjs` | 待有真实凭据/部署后的双会话实测脚本；不回显令牌。 |

## 接口约定

- `POST /v1/login`：客户端仍发 `{account,password}`；网关把 `account` 作为 Supabase Auth 的 `email`，调用 `/auth/v1/token?grant_type=password`。返回 `{token, expiresAt, databaseId, refreshToken, subject}`；`subject` 为 `user.id`。登录后立刻用返回的 access token 调 RPC 的 `changes(after=0)` 核验 `task_planner.accounts` 白名单并取 `databaseId`。
- `POST /v1/session/refresh`：请求体只能含 `refreshToken`；网关调 `/auth/v1/token?grant_type=refresh_token`（`refresh_token` 在 body），再调 RPC 复核账号与数据库实例，返回同样的五字段。
- 业务接口沿用 `Authorization: Bearer <Supabase access token>`；网关把该 token 透传给 PostgREST RPC，使 `auth.uid()`/`request.jwt.claims` 生效。
- 所有响应 `Cache-Control: no-store`；不记录令牌或请求体。错误映射：密码登录 4xx→401 `invalid_credentials`；刷新时 `refresh_token_not_found` / `refresh_token_already_used` / `validation_failed`（当前 GoTrue 对格式错误或从未签发的 refreshToken 的先验校验错误）/ `session_expired` / `invalid_grant` / `invalid_refresh_token` / `user_banned` 等确认码→401 `invalid_session`；未知认证 4xx→502 `upstream_auth_error`；429→429；超时/网络/5xx→502 `upstream_unavailable`；RPC 缺失（PGRST202/找不到函数）→502 `sync_function_missing`。
- Supabase Auth 计时：`expires_at` 直接用；缺失时 `expires_in` 加当前秒。刷新令牌按 Supabase 单次使用/轮换规则处理，客户端始终先落盘新 `refreshToken`。

## 部署（需要 Supabase CLI 登录或有权限的一方执行）

在 `sync-server/supabase/` 下（本目录含 `functions/task-planner-sync/`）：

```sh
supabase functions deploy task-planner-sync --project-ref ozcvsqfuxlfrklyfwipm --no-verify-jwt
```

- `--no-verify-jwt`/平台 `verify_jwt=false` 是必需的：客户端在登录前没有 Authorization header，业务请求只带 Supabase user JWT（不带 `apikey`）；公开调用点由函数内部执行 Supabase Auth 校验。若使用 CLI 配置，等价于 `[functions.task-planner-sync] verify_jwt = false`。
- 函数运行时从 Supabase 注入的环境读取 `SUPABASE_URL` 与 `SUPABASE_PUBLISHABLE_KEYS`（`default` 键）；兼容 `SUPABASE_ANON_KEY`/`SUPABASE_PUBLISHABLE_KEY`。不要设置 `SUPABASE_` 开头的手工 secret；项目 publishable key 不需写入仓库。若需要兼容老项目，可只设置 legacy anon key。
- 在 SQL Editor 执行 `schema.sql`；然后登记专用测试账号（密码不入仓；`<test-account-email>` 是用户在 Supabase Auth 注册的测试邮箱）：
  ```sql
  INSERT INTO task_planner.accounts(owner_id)
  SELECT id::text FROM auth.users WHERE email = '<test-account-email>'
  ON CONFLICT (owner_id) DO NOTHING;
  ```
  仅当该邮箱已注册且已确认后插入。`accounts` 为空时登录会被 RPC 以 `403 account_not_enabled` 拒绝（保持白名单约束）。
- 网关基地址（客户端 `--server`/服务地址）：
  `https://ozcvsqfuxlfrklyfwipm.supabase.co/functions/v1/task-planner-sync`
  Windows 用 `--server <基地址>`；Android 设置里填同一地址（账号填 Supabase 邮箱）。
- 本地部署测试：`supabase functions serve task-planner-sync --no-verify-jwt`（本地需 `supabase start`；不默认启用，避免把测试数据写进真实项目）。

## 检查与当前阻塞

- 本地假上游：在任务仓根执行 `node --check sync-server/supabase/functions/task-planner-sync/index.js`、`node --check sync-server/supabase/check.js`、`node sync-server/supabase/live-check.mjs`、`node sync-server/supabase/check.js`。检查覆盖 login 五字段、密码错误、白名单拒绝、refresh 只用 refreshToken、有效期换算、含畸形 v2 refreshToken 的确认/未知/限流/瞬时错误分类、RPC 401/白名单撤销/函数缺失、路由与请求体拒绝、Edge env key 解析。
- **真实部署与联调进度（2026-12-25）**：mac 已执行 `schema.sql`、部署 `/functions/v1/task-planner-sync` 并登记 `test1@example.com`。win 已探活：无 token `/v1/changes`→401 `authentication_required`，空 login→400，错误凭据→401 `invalid_credentials`；当前 GoTrue 对部分畸形 refreshToken 返回上游 `validation_failed`（已加入 401 `invalid_session` 映射，待 mac 重部署）。真实双会话登录/轮换续期及 Windows/Android 同账号双向同步尚**未验证**。
- 有权限方部署并把测试邮箱/用户 ID 登记后，用户输入测试密码（不写日志/仓库）：
  ```sh
  TP_SUPABASE_SYNC_URL=https://ozcvsqfuxlfrklyfwipm.supabase.co/functions/v1/task-planner-sync \
  TP_SUPABASE_ACCOUNT='<test-account-email>' \
  TP_SUPABASE_PASSWORD='<user-held>' \
  node sync-server/supabase/live-check.mjs
  ```
  Windows PowerShell 可用 `$env:...`。脚本做两个独立登录、两边各自 refresh 一次再用新 refresh 做下一次 refresh、每次用新 access 拉 changes，只输出状态/布尔/耗时。
- 官方参考：[Edge Function 环境变量](https://supabase.com/docs/guides/functions/secrets)、[Edge Function Authorization headers](https://supabase.com/docs/guides/functions/auth-headers)、[Supabase 用户会话/refresh token 旋转与复用间隔](https://supabase.com/docs/guides/auth/sessions)、[Supabase Auth token 端点](https://supabase.com/docs/guides/auth)。
