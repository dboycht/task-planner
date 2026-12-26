const http = require("node:http");

const MAX_BODY = 65_536;
const MAX_REFRESH_TOKEN_LENGTH = 4096;
const INVALID_REFRESH_CODES = new Set([
  "INVALID_GRANT",
  "INVALID_TOKEN",
  "NOT_FOUND",
  "INVALID_REFRESH_TOKEN",
  "REFRESH_TOKEN_NOT_FOUND",
  "REFRESH_TOKEN_EXPIRED",
  "REFRESH_TOKEN_DISABLED",
  "REFRESH_TOKEN_EXHAUSTED",
  "TOKEN_NOT_FOUND",
]);

class RequestError extends Error {
  constructor(status, code) {
    super(code);
    this.status = status;
  }
}

function errorCodes(payload) {
  if (payload === null || typeof payload !== "object" || Array.isArray(payload)) return [];
  const codes = [];
  for (const field of ["error", "code", "errorCode", "error_code"]) {
    const value = payload[field];
    if (typeof value === "string") codes.push(value.toUpperCase());
  }
  return codes;
}

function createHandler(options = {}) {
  const fetchImpl = options.fetch ?? globalThis.fetch;
  const nowSeconds = options.now ?? (() => Math.floor(Date.now() / 1000));
  let origin = options.origin;
  if (!origin) {
    const envId = process.env.TASK_PLANNER_CLOUDBASE_ENV;
    if (!envId || !/^[a-z0-9-]+$/.test(envId)) throw new Error("Set TASK_PLANNER_CLOUDBASE_ENV");
    origin = `https://${envId}.api.tcloudbasegateway.com`;
  }

  async function readObject(request) {
    const chunks = [];
    let bytes = 0;
    for await (const chunk of request) {
      bytes += chunk.length;
      if (bytes > MAX_BODY) throw new RequestError(400, "invalid_body_size");
      chunks.push(chunk);
    }
    let body;
    try {
      body = JSON.parse(Buffer.concat(chunks).toString("utf8"));
    } catch {
      throw new RequestError(400, "invalid_request");
    }
    if (body === null || typeof body !== "object" || Array.isArray(body)) {
      throw new RequestError(400, "object_required");
    }
    return body;
  }

  async function readErrorBody(response) {
    try {
      const text = await response.text();
      if (!text) return null;
      try {
        return JSON.parse(text);
      } catch {
        return null;
      }
    } catch {
      return null;
    }
  }

  async function upstream(path, body, token) {
    const headers = { "Content-Type": "application/json", Accept: "application/json" };
    if (token) headers.Authorization = `Bearer ${token}`;
    let response;
    try {
      response = await fetchImpl(origin + path, {
        method: "POST", headers, body: JSON.stringify(body),
        redirect: "error", signal: AbortSignal.timeout(2400),
      });
    } catch {
      throw new RequestError(502, "upstream_unavailable");
    }
    if (response.ok) {
      try {
        const parsed = await response.json();
        if (parsed !== null && typeof parsed === "object" && !Array.isArray(parsed)) return parsed;
      } catch {
        // Fall through to the shared malformed-response error below.
      }
      throw new RequestError(502, "unexpected_upstream_response");
    }

    if (response.status === 429) {
      await response.body?.cancel();
      throw new RequestError(429, "rate_limited");
    }
    if (path === "/auth/v1/token") {
      const payload = await readErrorBody(response);
      if (errorCodes(payload).some((code) => INVALID_REFRESH_CODES.has(code))
          || payload?.error_code === 5) {
        throw new RequestError(401, "invalid_session");
      }
      if (response.status >= 500 || response.status === 408 || response.status === 425) {
        throw new RequestError(502, "upstream_unavailable");
      }
      // Unknown auth failures are not proof that the refresh token is dead.
      throw new RequestError(502, "upstream_auth_error");
    }
    await response.body?.cancel();
    if (path === "/auth/v1/signin" && [400, 401, 403, 422].includes(response.status)) {
      throw new RequestError(401, "invalid_credentials");
    }
    if (response.status === 401 || response.status === 403) {
      throw new RequestError(401, "invalid_session");
    }
    throw new RequestError(502, "upstream_unavailable");
  }

  async function dispatch(action, args, token) {
    const result = await upstream("/v1/rdb/rest/rpc/task_planner_sync_v1", { action, args }, token);
    if (!Number.isInteger(result?.status) || result.status < 200 || result.status > 599
        || !result.body || typeof result.body !== "object") {
      throw new RequestError(502, "unexpected_database_response");
    }
    return result;
  }

  function bearer(value) {
    const match = /^Bearer ([A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)$/i.exec(value ?? "");
    if (!match) throw new RequestError(401, "authentication_required");
    return match[1];
  }

  function readTokens(auth) {
    const token = bearer(`Bearer ${auth.access_token ?? ""}`);
    const expiresIn = Number(auth.expires_in);
    const expiresAt = Number(auth.expires_at ?? (Number.isFinite(expiresIn) ? nowSeconds() + expiresIn : NaN));
    if (!Number.isSafeInteger(expiresAt) || expiresAt <= nowSeconds()) {
      throw new RequestError(502, "unexpected_auth_response");
    }
    if (typeof auth.refresh_token !== "string" || !auth.refresh_token
        || auth.refresh_token.length > MAX_REFRESH_TOKEN_LENGTH
        || typeof auth.sub !== "string" || !auth.sub) {
      throw new RequestError(502, "unexpected_auth_response");
    }
    return { token, expiresAt, refreshToken: auth.refresh_token, subject: auth.sub };
  }

  async function login(request) {
    const { account, password } = await readObject(request);
    if (typeof account !== "string" || !account || account.length > 48 ||
        typeof password !== "string" || !password || password.length > 256) {
      throw new RequestError(400, "credentials_required");
    }
    const auth = await upstream("/auth/v1/signin", { username: account, password });
    const session = readTokens(auth);
    // This also checks that the account has been enabled for this test environment.
    const result = await dispatch("changes", { after: "0" }, session.token);
    if (result.status !== 200) return result;
    if (typeof result.body.databaseId !== "string" || !result.body.databaseId) {
      throw new RequestError(502, "unexpected_database_response");
    }
    return {
      status: 200,
      body: {
        token: session.token,
        expiresAt: session.expiresAt,
        databaseId: result.body.databaseId,
        refreshToken: session.refreshToken,
        subject: session.subject,
      },
    };
  }

  async function refresh(request) {
    const body = await readObject(request);
    if (Object.keys(body).length !== 1 || typeof body.refreshToken !== "string"
        || !body.refreshToken || body.refreshToken.length > MAX_REFRESH_TOKEN_LENGTH) {
      throw new RequestError(400, "invalid_request");
    }
    const auth = await upstream("/auth/v1/token", {
      grant_type: "refresh_token",
      refresh_token: body.refreshToken,
    });
    const session = readTokens(auth);
    // Re-check the account whitelist and return the current database instance.
    const result = await dispatch("changes", { after: "0" }, session.token);
    if (result.status === 401
        || (result.status === 403 && result.body?.error === "account_not_enabled")) {
      throw new RequestError(401, "invalid_session");
    }
    if (result.status !== 200) return result;
    if (typeof result.body.databaseId !== "string" || !result.body.databaseId) {
      throw new RequestError(502, "unexpected_database_response");
    }
    return {
      status: 200,
      body: {
        token: session.token,
        expiresAt: session.expiresAt,
        databaseId: result.body.databaseId,
        refreshToken: session.refreshToken,
        subject: session.subject,
      },
    };
  }

  async function route(request) {
    const url = new URL(request.url, "http://localhost");
    const path = url.pathname.startsWith("/task-planner/")
      ? url.pathname.slice("/task-planner".length) : url.pathname;
    if (request.method === "POST" && path === "/v1/login") return login(request);
    if (request.method === "POST" && path === "/v1/session/refresh") return refresh(request);
    const token = bearer(request.headers.authorization);
    if (request.method === "GET" && path === "/v1/changes") {
      return dispatch("changes", { after: url.searchParams.get("after") ?? "0" }, token);
    }
    const task = /^\/v1\/tasks\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.exec(path);
    if (!task || !["GET", "PUT", "DELETE"].includes(request.method)) {
      throw new RequestError(404, "route_not_found");
    }
    const id = task[1].toLowerCase();
    const args = request.method === "GET" ? {} : await readObject(request);
    if (Object.hasOwn(args, "id")) throw new RequestError(400, "invalid_write_fields");
    return dispatch(request.method.toLowerCase(), { ...args, id }, token);
  }

  return async (request, response) => {
    let result;
    try {
      result = await route(request);
    } catch (error) {
      result = error instanceof RequestError
        ? { status: error.status, body: { error: error.message } }
        : { status: 502, body: { error: "upstream_unavailable" } };
    }
    response.writeHead(result.status, {
      "Content-Type": "application/json; charset=utf-8", "Cache-Control": "no-store",
    });
    response.end(JSON.stringify(result.body));
  };
}

if (require.main === module) {
  http.createServer(createHandler()).listen(9000, "0.0.0.0");
}

module.exports = { createHandler };
