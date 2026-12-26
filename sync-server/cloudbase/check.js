// Contract checks for the CloudBase refresh endpoint. Runs against an in-process
// fake CloudBase Auth + PostgreSQL RPC upstream; no real credentials are used.
const assert = require("node:assert/strict");
const http = require("node:http");
const { createHandler } = require("./index.js");

function startServer(handler) {
  const server = http.createServer(handler);
  return new Promise((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => resolve({ server, port: server.address().port }));
  });
}

async function readJson(request) {
  const chunks = [];
  for await (const chunk of request) chunks.push(chunk);
  const text = Buffer.concat(chunks).toString("utf8");
  return text ? JSON.parse(text) : null;
}

async function call(port, method, path, body, token) {
  const payload = body === undefined
    ? null
    : Buffer.from(typeof body === "string" ? body : JSON.stringify(body));
  const headers = {};
  if (payload) {
    headers["content-type"] = "application/json";
    headers["content-length"] = payload.length;
  }
  if (token) headers.authorization = `Bearer ${token}`;
  return await new Promise((resolve, reject) => {
    const request = http.request({ host: "127.0.0.1", port, method, path, headers }, (response) => {
      const chunks = [];
      response.on("data", (chunk) => chunks.push(chunk));
      response.on("end", () => {
        const text = Buffer.concat(chunks).toString("utf8");
        let json = null;
        try {
          json = JSON.parse(text);
        } catch {
          // Keep text for diagnostics.
        }
        resolve({ status: response.statusCode, headers: response.headers, text, json });
      });
    });
    request.on("error", reject);
    if (payload) request.write(payload);
    request.end();
  });
}

function fakeUpstream() {
  const state = {
    signins: [],
    tokenRequests: [],
    dispatches: [],
    accessTokens: new Map(),
    refreshTokens: new Map(),
    disabledAccounts: new Set(),
    omitRefresh: false,
    sequence: 0,
  };
  const accounts = { alice: { password: "secret", sub: "user-alice" } };

  function issue(sub) {
    const number = ++state.sequence;
    const access = `access-${number}.payload.sig`;
    const refresh = `refresh-${number}.payload.sig`;
    state.accessTokens.set(access, sub);
    state.refreshTokens.set(refresh, sub);
    return { access, refresh };
  }

  const handler = async (request, response) => {
    const send = (status, payload) => {
      response.writeHead(status, { "content-type": "application/json" });
      response.end(JSON.stringify(payload));
    };
    try {
      const body = await readJson(request);
      if (request.url === "/auth/v1/signin" && request.method === "POST") {
        state.signins.push({ body, authorization: request.headers.authorization });
        const user = accounts[body.username];
        if (!user || user.password !== body.password) {
          return send(400, { error: "invalid_username_or_password" });
        }
        const tokens = issue(user.sub);
        const result = {
          token_type: "Bearer",
          access_token: tokens.access,
          expires_in: 7200,
          sub: user.sub,
        };
        if (!state.omitRefresh) result.refresh_token = tokens.refresh;
        return send(200, result);
      }
      if (request.url === "/auth/v1/token" && request.method === "POST") {
        state.tokenRequests.push({ body, authorization: request.headers.authorization });
        const refreshToken = body.refresh_token;
        if (refreshToken === "rate-limited") return send(429, { error: "too_many_requests" });
        if (refreshToken === "server-broken") return send(500, { error: "internal" });
        if (refreshToken === "unknown-error") {
          return send(400, { error: "invalid_request", error_code: 12345 });
        }
        if (refreshToken === "expired-token") return send(400, { code: "REFRESH_TOKEN_EXPIRED" });
        if (refreshToken === "consumed-token") {
          return send(404, { error: "not_found", error_code: 5, error_description: "token not found" });
        }
        if (refreshToken === "consumed-code-only") return send(404, { error_code: 5 });
        if (refreshToken === "malformed") {
          return send(200, {
            token_type: "Bearer",
            access_token: "access-900.payload.sig",
            expires_in: 7200,
            sub: "user-alice",
          });
        }
        if (refreshToken === "drop") {
          request.socket.destroy();
          return;
        }
        if (refreshToken === "account-off") {
          const tokens = issue("user-alice");
          state.disabledAccounts.add("user-alice");
          return send(200, {
            access_token: tokens.access,
            refresh_token: tokens.refresh,
            expires_in: 7200,
            sub: "user-alice",
          });
        }
        const sub = state.refreshTokens.get(refreshToken);
        if (!sub) {
          return send(400, {
            error: "invalid_grant",
            error_code: 4001,
            error_description: "refresh token invalid or expired",
          });
        }
        state.refreshTokens.delete(refreshToken);
        const tokens = issue(sub);
        return send(200, {
          token_type: "Bearer",
          access_token: tokens.access,
          refresh_token: tokens.refresh,
          expires_in: 7200,
          sub,
        });
      }
      if (request.url === "/v1/rdb/rest/rpc/task_planner_sync_v1") {
        state.dispatches.push({ body, authorization: request.headers.authorization });
        const token = /^Bearer (.+)$/.exec(request.headers.authorization ?? "")?.[1];
        const sub = state.accessTokens.get(token);
        if (!sub) return send(401, { error: "invalid_session" });
        if (state.disabledAccounts.has(sub)) {
          return send(200, { status: 403, body: { error: "account_not_enabled" } });
        }
        return send(200, {
          status: 200,
          body: { changes: [], cursor: 0, hasMore: false, databaseId: "db-test-1" },
        });
      }
      return send(404, { error: "not_found" });
    } catch (error) {
      return send(500, { error: "fake_failure" });
    }
  };
  return { state, handler };
}

async function main() {
  const upstream = fakeUpstream();
  const fake = await startServer(upstream.handler);
  const app = await startServer(createHandler({ origin: `http://127.0.0.1:${fake.port}` }));
  const port = app.port;
  const state = upstream.state;
  try {
    const login = await call(port, "POST", "/v1/login", {
      account: "alice",
      password: "secret",
    });
    assert.equal(login.status, 200);
    assert.equal(login.headers["cache-control"], "no-store");
    assert.equal(login.json.subject, "user-alice");
    assert.equal(login.json.databaseId, "db-test-1");
    assert.ok(login.json.refreshToken.startsWith("refresh-"));
    assert.ok(login.json.token.startsWith("access-"));
    const now = Math.floor(Date.now() / 1000);
    assert.ok(login.json.expiresAt >= now + 7190 && login.json.expiresAt <= now + 7210);
    assert.equal(state.signins.at(-1).body.username, "alice");
    assert.equal(state.signins.at(-1).body.password, "secret");
    assert.equal(state.dispatches.at(-1).authorization, `Bearer ${login.json.token}`);
    console.log("PASS: login returns token/expiresAt/databaseId plus refreshToken and subject");

    const wrong = await call(port, "POST", "/v1/login", {
      account: "alice",
      password: "wrong-secret",
    });
    assert.equal(wrong.status, 401);
    assert.equal(wrong.json.error, "invalid_credentials");
    console.log("PASS: invalid password still maps to invalid_credentials");

    state.omitRefresh = true;
    const missingRefresh = await call(port, "POST", "/v1/login", {
      account: "alice",
      password: "secret",
    });
    state.omitRefresh = false;
    assert.equal(missingRefresh.status, 502);
    assert.equal(missingRefresh.json.error, "unexpected_auth_response");
    console.log("PASS: login without refresh credentials is rejected as unexpected upstream response");

    const originalRefresh = login.json.refreshToken;
    const refreshed = await call(port, "POST", "/v1/session/refresh", {
      refreshToken: originalRefresh,
    });
    assert.equal(refreshed.status, 200);
    assert.equal(refreshed.headers["cache-control"], "no-store");
    assert.notEqual(refreshed.json.token, login.json.token);
    assert.notEqual(refreshed.json.refreshToken, originalRefresh);
    assert.equal(refreshed.json.subject, "user-alice");
    assert.equal(refreshed.json.databaseId, "db-test-1");
    assert.ok(refreshed.json.expiresAt > Math.floor(Date.now() / 1000));
    const sent = state.tokenRequests.at(-1);
    assert.deepEqual(sent.body, {
      grant_type: "refresh_token",
      refresh_token: originalRefresh,
    });
    assert.equal(sent.authorization, undefined);
    assert.equal(state.dispatches.at(-1).authorization, `Bearer ${refreshed.json.token}`);
    console.log("PASS: refresh rotates tokens with refreshToken-only body and rechecks account/database");

    const replay = await call(port, "POST", "/v1/session/refresh", {
      refreshToken: originalRefresh,
    });
    assert.equal(replay.status, 401);
    assert.equal(replay.json.error, "invalid_session");
    console.log("PASS: rotated-out refresh token is rejected as invalid_session");

    for (const [token, expectedStatus, expectedError] of [
      ["expired-token", 401, "invalid_session"],
      ["consumed-token", 401, "invalid_session"],
      ["consumed-code-only", 401, "invalid_session"],
      ["unknown-error", 502, "upstream_auth_error"],
      ["rate-limited", 429, "rate_limited"],
      ["server-broken", 502, "upstream_unavailable"],
      ["malformed", 502, "unexpected_auth_response"],
      ["drop", 502, "upstream_unavailable"],
      ["account-off", 401, "invalid_session"],
    ]) {
      const result = await call(port, "POST", "/v1/session/refresh", { refreshToken: token });
      assert.equal(result.status, expectedStatus, `${token}: ${result.text}`);
      assert.equal(result.json.error, expectedError, token);
      state.disabledAccounts.clear();
    }
    console.log("PASS: definitive invalidation, unknown 4xx, malformed response and transient failures are distinct");

    const beforeInvalid = state.tokenRequests.length;
    for (const body of [
      { refreshToken: refreshed.json.refreshToken, extra: true },
      {},
      { refreshToken: "" },
      { refreshToken: 123 },
      [],
      "not-json",
    ]) {
      const result = await call(port, "POST", "/v1/session/refresh", body);
      assert.equal(result.status, 400, `${JSON.stringify(body)}: ${result.text}`);
      assert.ok(["invalid_request", "object_required"].includes(result.json.error));
    }
    assert.equal(state.tokenRequests.length, beforeInvalid);
    console.log("PASS: refresh body must contain only a non-empty refreshToken");

    console.log("PASS: CloudBase refresh contract checks");
  } finally {
    app.server.closeAllConnections();
    await new Promise((resolve) => app.server.close(resolve));
    fake.server.closeAllConnections();
    await new Promise((resolve) => fake.server.close(resolve));
  }
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
