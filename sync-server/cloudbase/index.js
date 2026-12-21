const http = require("node:http");

const envId = process.env.TASK_PLANNER_CLOUDBASE_ENV;
if (!envId || !/^[a-z0-9-]+$/.test(envId)) throw new Error("Set TASK_PLANNER_CLOUDBASE_ENV");
const origin = `https://${envId}.api.tcloudbasegateway.com`;
const MAX_BODY = 65_536;

class RequestError extends Error {
  constructor(status, code) {
    super(code);
    this.status = status;
  }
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

async function upstream(path, body, token) {
  const headers = { "Content-Type": "application/json", Accept: "application/json" };
  if (token) headers.Authorization = `Bearer ${token}`;
  const response = await fetch(origin + path, {
    method: "POST", headers, body: JSON.stringify(body),
    redirect: "error", signal: AbortSignal.timeout(2400),
  });
  if (response.ok) return response.json();
  await response.body?.cancel();
  if (response.status === 429) throw new RequestError(429, "rate_limited");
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

async function login(request) {
  const { account, password } = await readObject(request);
  if (typeof account !== "string" || !account || account.length > 48 ||
      typeof password !== "string" || !password || password.length > 256) {
    throw new RequestError(400, "credentials_required");
  }
  const auth = await upstream("/auth/v1/signin", { username: account, password });
  const token = bearer(`Bearer ${auth.access_token ?? ""}`);
  const expiresAt = Number(auth.expires_at ?? Math.floor(Date.now() / 1000) + Number(auth.expires_in));
  if (!Number.isSafeInteger(expiresAt) || expiresAt <= Math.floor(Date.now() / 1000)) {
    throw new RequestError(502, "unexpected_auth_response");
  }
  // This also checks that the account has been enabled for this test environment.
  const result = await dispatch("changes", { after: "0" }, token);
  if (result.status !== 200) return result;
  return { status: 200, body: { token, expiresAt, databaseId: result.body.databaseId } };
}

async function route(request) {
  const url = new URL(request.url, "http://localhost");
  const path = url.pathname.startsWith("/task-planner/")
    ? url.pathname.slice("/task-planner".length) : url.pathname;
  if (request.method === "POST" && path === "/v1/login") return login(request);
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

http.createServer(async (request, response) => {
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
}).listen(9000, "0.0.0.0");
