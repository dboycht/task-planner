// Contract checks for the Supabase Edge Function gateway. No network or real
// project credentials are used: fetch is replaced with an in-process fake.
import assert from "node:assert/strict";
import { createHandler } from "./functions/task-planner-sync/index.js";

const NOW = 1_000;
const URL_BASE = "https://project-ref.supabase.co";
const API_KEY = "sb_publishable_test_key";
const DATABASE_ID = "11111111-1111-4111-8111-111111111111";
const calls = [];
let authReply = () => json(200, {});
let rpcReply = () => json(200, { status: 200, body: changesPage() });

function json(status, body, headers = {}) {
  return new Response(typeof body === "string" ? body : JSON.stringify(body), {
    status,
    headers: { "Content-Type": "application/json", ...headers },
  });
}

function changesPage(after = 0) {
  return { changes: [], cursor: after, hasMore: false, databaseId: DATABASE_ID };
}

function authJson(overrides = {}) {
  return {
    access_token: "access-1", token_type: "bearer", expires_in: 3600,
    expires_at: NOW + 3600, refresh_token: "refresh-1",
    user: { id: "user-1" },
    ...overrides,
  };
}

const fakeFetch = async (url, init) => {
  const text = String(url);
  const parsedBody = init.body ? JSON.parse(init.body) : null;
  calls.push({ url: text, init, body: parsedBody });
  if (text.includes("/auth/v1/token?")) return authReply({ url: text, init, body: parsedBody });
  if (text.endsWith("/rest/v1/rpc/task_planner_sync_v1")) {
    return rpcReply({ url: text, init, body: parsedBody });
  }
  throw new Error("unexpected upstream URL " + text);
};

const handler = createHandler({
  url: URL_BASE, apiKey: API_KEY, fetch: fakeFetch, now: () => NOW, timeoutMs: 100,
});

async function call(method, path, body, token) {
  const headers = {};
  if (body !== undefined) headers["Content-Type"] = "application/json";
  if (token) headers.Authorization = "Bearer " + token;
  return handler(new Request("https://project-ref.supabase.co" + path, {
    method, headers, body: body === undefined ? undefined : JSON.stringify(body),
  }));
}

async function responseJson(response) {
  return JSON.parse(await response.text());
}

function reset() {
  calls.length = 0;
  authReply = () => json(200, {});
  rpcReply = () => json(200, { status: 200, body: changesPage() });
}

async function main() {
  reset();
  authReply = () => json(200, authJson());
  const login = await call("POST", "/functions/v1/task-planner-sync/v1/login", {
    account: "tester@example.com", password: "test-password",
  });
  assert.equal(login.status, 200);
  assert.equal(login.headers.get("cache-control"), "no-store");
  const loginBody = await responseJson(login);
  assert.deepEqual(loginBody, {
    token: "access-1", expiresAt: NOW + 3600, databaseId: DATABASE_ID,
    refreshToken: "refresh-1", subject: "user-1",
  });
  assert.equal(calls.length, 2);
  assert.equal(calls[0].url, URL_BASE + "/auth/v1/token?grant_type=password");
  assert.equal(calls[0].init.headers.apikey, API_KEY);
  assert.equal(calls[0].init.headers.Authorization, undefined);
  assert.deepEqual(calls[0].body, { email: "tester@example.com", password: "test-password" });
  assert.equal(calls[1].url, URL_BASE + "/rest/v1/rpc/task_planner_sync_v1");
  assert.equal(calls[1].init.headers.apikey, API_KEY);
  assert.equal(calls[1].init.headers.Authorization, "Bearer access-1");
  assert.deepEqual(calls[1].body, { action: "changes", args: { after: "0" } });
  console.log("PASS: login maps Supabase password grant to the five-field contract and checks whitelist");

  reset();
  authReply = () => json(400, { code: 400, error_code: "invalid_credentials", msg: "Invalid login credentials" });
  const badLogin = await call("POST", "/v1/login", { account: "tester@example.com", password: "bad" });
  assert.equal(badLogin.status, 401);
  assert.deepEqual(await responseJson(badLogin), { error: "invalid_credentials" });
  console.log("PASS: bad password maps to invalid_credentials");

  reset();
  authReply = () => json(200, authJson());
  rpcReply = () => json(200, { status: 403, body: { error: "account_not_enabled" } });
  const disabled = await call("POST", "/v1/login", { account: "tester@example.com", password: "pw" });
  assert.equal(disabled.status, 403);
  assert.deepEqual(await responseJson(disabled), { error: "account_not_enabled" });
  console.log("PASS: login keeps account_not_enabled whitelist rejection");

  reset();
  authReply = () => json(200, authJson());
  const refreshed = await call("POST", "/v1/session/refresh", { refreshToken: "refresh-1" });
  assert.equal(refreshed.status, 200);
  assert.equal(refreshed.headers.get("cache-control"), "no-store");
  assert.deepEqual(await responseJson(refreshed), loginBody);
  assert.equal(calls[0].url, URL_BASE + "/auth/v1/token?grant_type=refresh_token");
  assert.equal(calls[0].init.headers.apikey, API_KEY);
  assert.equal(calls[0].init.headers.Authorization, undefined);
  assert.deepEqual(calls[0].body, { refresh_token: "refresh-1" });
  assert.equal(calls[1].init.headers.Authorization, "Bearer access-1");
  console.log("PASS: refresh uses refresh_token grant without an old access token and revalidates via RPC");

  reset();
  authReply = () => json(200, authJson({ access_token: "access-2", refresh_token: "refresh-2", expires_in: 3600, expires_at: undefined }));
  const computedExpiry = await responseJson(await call("POST", "/v1/session/refresh", { refreshToken: "refresh-1" }));
  assert.equal(computedExpiry.expiresAt, NOW + 3600);
  assert.equal(computedExpiry.token, "access-2");
  assert.equal(computedExpiry.refreshToken, "refresh-2");
  console.log("PASS: expires_in is converted to UTC expiry when expires_at is absent");

  const errorCases = [
    ["expired token", () => json(400, { code: 400, error_code: "session_expired", msg: "Session expired" }), 401, "invalid_session"],
    ["not found code", () => json(400, { code: 400, error_code: "refresh_token_not_found", msg: "Not Found" }), 401, "invalid_session"],
    ["already used", () => json(400, { code: 400, error_code: "refresh_token_already_used", msg: "Already used" }), 401, "invalid_session"],
    ["malformed current GoTrue token", () => json(400, { code: 400, error_code: "validation_failed", msg: "Refresh token is not valid" }), 401, "invalid_session"],
    ["OAuth invalid_grant", () => json(400, { error: "invalid_grant", error_description: "Invalid Refresh Token" }), 401, "invalid_session"],
    ["string code", () => json(401, { code: "invalid_refresh_token" }), 401, "invalid_session"],
    ["banned", () => json(403, { error_code: "user_banned" }), 401, "invalid_session"],
    ["unknown 400", () => json(400, { error_code: "something_new", msg: "do not guess" }), 502, "upstream_auth_error"],
    ["generic 403", () => json(403, { message: "forbidden" }), 502, "upstream_auth_error"],
    ["rate limit", () => json(429, { message: "rate limited" }), 429, "rate_limited"],
    ["server error", () => json(503, { message: "down" }), 502, "upstream_unavailable"],
    ["malformed", () => json(200, { access_token: "access-x", expires_at: NOW + 100, user: { id: "user-1" } }), 502, "unexpected_auth_response"],
    ["expired result", () => json(200, authJson({ expires_at: NOW })), 502, "unexpected_auth_response"],
    ["missing subject", () => json(200, authJson({ user: {} })), 502, "unexpected_auth_response"],
    ["network", () => { throw new TypeError("connection reset"); }, 502, "upstream_unavailable"],
  ];
  for (const [name, makeReply, status, error] of errorCases) {
    reset();
    authReply = makeReply;
    const result = await call("POST", "/v1/session/refresh", { refreshToken: "refresh-1" });
    assert.equal(result.status, status, name);
    assert.equal((await responseJson(result)).error, error, name);
  }
  console.log("PASS: refresh error classification distinguishes revoked/used tokens from unknown/transient failures");

  reset();
  authReply = () => json(200, authJson());
  rpcReply = () => json(401, { code: "PGRST301", message: "JWT expired" });
  const rpc401 = await call("POST", "/v1/session/refresh", { refreshToken: "refresh-1" });
  assert.equal(rpc401.status, 401);
  assert.deepEqual(await responseJson(rpc401), { error: "invalid_session" });
  rpcReply = () => json(200, { status: 403, body: { error: "account_not_enabled" } });
  const revoked = await call("POST", "/v1/session/refresh", { refreshToken: "refresh-1" });
  assert.equal(revoked.status, 401);
  assert.deepEqual(await responseJson(revoked), { error: "invalid_session" });
  rpcReply = () => json(404, { code: "PGRST202", message: "Could not find the function task_planner_sync_v1" });
  const missingFunction = await call("POST", "/v1/session/refresh", { refreshToken: "refresh-1" });
  assert.equal(missingFunction.status, 502);
  assert.deepEqual(await responseJson(missingFunction), { error: "sync_function_missing" });
  console.log("PASS: RPC 401/account_not_enabled invalidates, missing RPC is a configuration error not session expiry");

  reset();
  authReply = () => json(200, authJson());
  const beforeBadBodies = calls.length;
  for (const body of [
    { refreshToken: "refresh-1", extra: true }, {}, { refreshToken: "" }, { refreshToken: 42 }, [], "not-json",
  ]) {
    const result = await call("POST", "/v1/session/refresh", body);
    assert.equal(result.status, 400, JSON.stringify(body));
    assert.ok(["invalid_request", "object_required"].includes((await responseJson(result)).error));
  }
  const badLoginBody = await call("POST", "/v1/login", { account: "", password: "x" });
  assert.equal(badLoginBody.status, 400);
  assert.deepEqual(await responseJson(badLoginBody), { error: "credentials_required" });
  assert.equal(calls.length, 0);
  console.log("PASS: request body validation rejects extra fields/non-object/invalid credentials before network");

  reset();
  authReply = () => json(200, authJson({ access_token: "access-rpc", refresh_token: "refresh-rpc" }));
  const changes = await call("GET", "/functions/v1/task-planner-sync/v1/changes?after=7", undefined, "aaa.bbb.ccc");
  assert.equal(changes.status, 200);
  assert.equal(calls.length, 1);
  assert.equal(calls[0].url, URL_BASE + "/rest/v1/rpc/task_planner_sync_v1");
  assert.equal(calls[0].init.headers.apikey, API_KEY);
  assert.equal(calls[0].init.headers.Authorization, "Bearer aaa.bbb.ccc");
  assert.deepEqual(calls[0].body, { action: "changes", args: { after: "7" } });

  reset();
  authReply = () => json(200, authJson());
  const missingTaskRoute = await call("GET", "/v1/changes");
  assert.equal(missingTaskRoute.status, 401);
  assert.deepEqual(await responseJson(missingTaskRoute), { error: "authentication_required" });
  const noRoute = await call("GET", "/v1/unknown", undefined, "aaa.bbb.ccc");
  assert.equal(noRoute.status, 404);
  assert.deepEqual(await responseJson(noRoute), { error: "route_not_found" });
  const taskId = "22222222-2222-4222-8222-222222222222";
  const putBody = { operationId: "33333333-3333-4333-8333-333333333333", baseVersion: 0, patch: { title: "T" } };
  rpcReply = () => json(200, { status: 200, body: { id: taskId, version: 1 } });
  const put = await call("PUT", `/v1/tasks/${taskId}`, putBody, "aaa.bbb.ccc");
  assert.equal(put.status, 200);
  assert.deepEqual(calls[0].body, { action: "put", args: { ...putBody, id: taskId } });
  const beforeIdReject = calls.length;
  const withId = await call("PUT", `/v1/tasks/${taskId}`, { ...putBody, id: taskId }, "aaa.bbb.ccc");
  assert.equal(withId.status, 400);
  assert.deepEqual(await responseJson(withId), { error: "invalid_write_fields" });
  assert.equal(calls.length, beforeIdReject);
  console.log("PASS: authenticated changes/task routing uses user JWT via PostgREST RPC and rejects bad routes/fields");

  reset();
  process.env.SUPABASE_PUBLISHABLE_KEYS = JSON.stringify({ default: "sb_publishable_env", other: "other" });
  process.env.SUPABASE_URL = URL_BASE;
  try {
    const envHandler = createHandler({ fetch: fakeFetch, now: () => NOW });
    authReply = () => json(200, authJson());
    const envResult = await envHandler(new Request("https://project-ref.supabase.co/v1/login", {
      method: "POST", headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ account: "tester@example.com", password: "pw" }),
    }));
    assert.equal(envResult.status, 200);
    assert.equal(calls[0].init.headers.apikey, "sb_publishable_env");
    assert.throws(() => createHandler({ fetch: fakeFetch, url: "", apiKey: API_KEY, now: () => NOW }));
    assert.throws(() => createHandler({ fetch: fakeFetch, url: URL_BASE, apiKey: "", now: () => NOW }));
  } finally {
    delete process.env.SUPABASE_PUBLISHABLE_KEYS;
    delete process.env.SUPABASE_URL;
  }
  console.log("PASS: Edge environment injects URL and SUPABASE_PUBLISHABLE_KEYS; missing config fails closed");

  console.log("PASS: Supabase gateway contract checks");
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});
