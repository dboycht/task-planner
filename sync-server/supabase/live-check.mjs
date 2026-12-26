// Live two-session check for the Supabase Edge Function gateway.
// Reads credentials from the environment; never prints passwords or tokens.
// Usage is documented in README.md. This script is safe to commit.

const base = (process.env.TP_SUPABASE_SYNC_URL ?? "").trim().replace(/\/+$/, "");
const account = process.env.TP_SUPABASE_ACCOUNT ?? "";
const password = process.env.TP_SUPABASE_PASSWORD ?? "";

if (!/^https:\/\//i.test(base) || !account || !password) {
  console.error("Set TP_SUPABASE_SYNC_URL (https), TP_SUPABASE_ACCOUNT and TP_SUPABASE_PASSWORD");
  process.exit(2);
}

async function call(method, path, body, token) {
  const headers = { Accept: "application/json" };
  if (body !== undefined) headers["Content-Type"] = "application/json";
  if (token) headers.Authorization = "Bearer " + token;
  let response;
  const started = Date.now();
  try {
    response = await fetch(base + path, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
      redirect: "error",
      signal: AbortSignal.timeout(20_000),
    });
  } catch (error) {
    const cause = error?.cause?.code ?? error?.cause?.name ?? "";
    return {
      status: 0, elapsedMs: Date.now() - started,
      transport: (error?.name ?? typeof error) + (cause ? ":" + String(cause).slice(0, 32) : ""),
      json: null,
    };
  }
  const elapsedMs = Date.now() - started;
  const text = await response.text();
  let json = null;
  try {
    json = text ? JSON.parse(text) : null;
  } catch {
    // Keep json null; callers only inspect known status/error fields.
  }
  return { status: response.status, elapsedMs, json };
}

function errorSummary(result) {
  const body = result.json && typeof result.json === "object" ? result.json : {};
  const detail = body.error ?? body.error_code ?? body.code ?? body.transport ?? result.transport ?? "";
  return JSON.stringify({ status: result.status, elapsedMs: result.elapsedMs, error: String(detail).slice(0, 80) });
}

function check(condition, message) {
  if (!condition) throw new Error("CHECK FAILED: " + message);
}

function checkLogin(result, label) {
  console.log(label, JSON.stringify({
    status: result.status, elapsedMs: result.elapsedMs,
    hasToken: !!result.json?.token, hasRefresh: !!result.json?.refreshToken,
    hasDatabase: !!result.json?.databaseId, hasSubject: !!result.json?.subject,
    expiresInSeconds: typeof result.json?.expiresAt === "number"
      ? result.json.expiresAt - Math.floor(Date.now() / 1000) : null,
  }));
  check(result.status === 200, label + " should return 200 " + errorSummary(result));
  for (const field of ["token", "refreshToken", "databaseId", "subject"]) {
    check(typeof result.json[field] === "string" && result.json[field].length > 0, label + " missing " + field);
  }
  check(Number.isFinite(result.json.expiresAt) && result.json.expiresAt > Math.floor(Date.now() / 1000),
    label + " invalid expiresAt");
}

async function main() {
  const loginA = await call("POST", "/v1/login", { account, password });
  checkLogin(loginA, "loginA");
  const loginB = await call("POST", "/v1/login", { account, password });
  checkLogin(loginB, "loginB");
  check(loginA.json.token !== loginB.json.token, "independent sessions should have distinct access tokens");
  check(loginA.json.refreshToken !== loginB.json.refreshToken,
    "independent sessions should have distinct refresh tokens");
  check(loginA.json.databaseId === loginB.json.databaseId, "same project should expose one databaseId");
  check(loginA.json.subject === loginB.json.subject, "same account should expose one subject");

  for (const [label, login] of [["A", loginA], ["B", loginB]]) {
    const changes = await call("GET", "/v1/changes?after=0", undefined, login.json.token);
    console.log("changes login" + label, JSON.stringify({ status: changes.status, elapsedMs: changes.elapsedMs }));
    check(changes.status === 200, "changes for session " + label + " failed " + errorSummary(changes));
  }

  const refreshA1 = await call("POST", "/v1/session/refresh", { refreshToken: loginA.json.refreshToken });
  checkLogin(refreshA1, "refreshA1");
  check(refreshA1.json.refreshToken !== loginA.json.refreshToken, "refreshA1 should rotate refresh token");
  check(refreshA1.json.token !== loginA.json.token, "refreshA1 should replace access token");

  const refreshB1 = await call("POST", "/v1/session/refresh", { refreshToken: loginB.json.refreshToken });
  checkLogin(refreshB1, "refreshB1");
  check(refreshB1.json.refreshToken !== loginB.json.refreshToken, "refreshB1 should rotate refresh token");
  check(refreshB1.json.token !== loginB.json.token, "refreshB1 should replace access token");
  check(refreshA1.json.token !== refreshB1.json.token, "two sessions should stay independent after refresh");

  const refreshA2 = await call("POST", "/v1/session/refresh", { refreshToken: refreshA1.json.refreshToken });
  checkLogin(refreshA2, "refreshA2");
  const refreshB2 = await call("POST", "/v1/session/refresh", { refreshToken: refreshB1.json.refreshToken });
  checkLogin(refreshB2, "refreshB2");
  check(refreshA2.json.subject === loginA.json.subject && refreshB2.json.databaseId === loginA.json.databaseId,
    "refresh must preserve subject and databaseId");

  for (const [label, refreshed] of [["A2", refreshA2], ["B2", refreshB2]]) {
    const changes = await call("GET", "/v1/changes?after=0", undefined, refreshed.json.token);
    console.log("changes refresh" + label, JSON.stringify({ status: changes.status, elapsedMs: changes.elapsedMs }));
    check(changes.status === 200, "changes for refreshed session " + label + " failed " + errorSummary(changes));
  }
  console.log("PASS: two independent Supabase sessions login, rotate refresh tokens, refresh again, and read changes");
}

main().catch((error) => {
  console.error(String(error?.message ?? error).slice(0, 300));
  process.exitCode = 1;
});
