const MAX_BODY = 65_536;
const MAX_REFRESH_TOKEN_LENGTH = 4096;
const DEFAULT_TIMEOUT_MS = 8000;

// Supabase Auth (GoTrue) refresh-token family failures. OAuth/gotrue errors
// vary between `error` and `error_code`; inspect both string fields.
const INVALID_REFRESH_CODES = new Set([
  "INVALID_GRANT",
  "INVALID_REFRESH_TOKEN",
  // Current GoTrue validates the v2 refresh-token format before lookup and
  // returns this code for a malformed or never-issued token. Retrying the same
  // value cannot succeed, so treat it like any other dead refresh token.
  "VALIDATION_FAILED",
  "REFRESH_TOKEN_NOT_FOUND",
  "REFRESH_TOKEN_EXPIRED",
  "REFRESH_TOKEN_ALREADY_USED",
  "REFRESH_TOKEN_REVOKED",
  "REFRESH_TOKEN_DISABLED",
  "SESSION_EXPIRED",
  "USER_BANNED",
  "USER_NOT_FOUND",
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

function readEnv(name) {
  const deno = globalThis.Deno;
  if (deno && typeof deno.env?.get === "function") {
    const value = deno.env.get(name);
    if (typeof value === "string" && value.length > 0) return value;
  }
  if (typeof process !== "undefined" && process.env) {
    const value = process.env[name];
    if (typeof value === "string" && value.length > 0) return value;
  }
  return "";
}

function pickPublishableKey() {
  const keysJson = readEnv("SUPABASE_PUBLISHABLE_KEYS");
  if (keysJson) {
    try {
      const parsed = JSON.parse(keysJson);
      if (parsed && typeof parsed === "object") {
        if (typeof parsed.default === "string" && parsed.default) return parsed.default;
        for (const value of Object.values(parsed)) {
          if (typeof value === "string" && value) return value;
        }
      }
    } catch {
      // Fall through to legacy/single-key names.
    }
  }
  return readEnv("SUPABASE_PUBLISHABLE_KEY") || readEnv("SUPABASE_ANON_KEY");
}

function createHandler(options = {}) {
  const baseUrl = String(options.url ?? readEnv("SUPABASE_URL")).replace(/\/+$/, "");
  if (!/^https?:\/\/[^\s]+$/i.test(baseUrl)) {
    throw new Error("Set SUPABASE_URL to the Supabase project URL");
  }
  const apiKey = String(options.apiKey ?? pickPublishableKey());
  if (!apiKey) {
    throw new Error("Set SUPABASE_PUBLISHABLE_KEYS (or legacy SUPABASE_ANON_KEY)");
  }
  const fetchImpl = options.fetch ?? globalThis.fetch;
  const timeoutMs = options.timeoutMs ?? DEFAULT_TIMEOUT_MS;
  const nowSeconds = options.now ?? (() => Math.floor(Date.now() / 1000));

  async function upstream(path, init) {
    try {
      return await fetchImpl(baseUrl + path, {
        ...init,
        redirect: "error",
        signal: AbortSignal.timeout(timeoutMs),
      });
    } catch {
      throw new RequestError(502, "upstream_unavailable");
    }
  }

  async function readJson(response) {
    try {
      const text = await response.text();
      if (!text) return null;
      return JSON.parse(text);
    } catch {
      return null;
    }
  }

  async function readObject(request) {
    const declared = Number(request.headers.get("content-length"));
    if (Number.isFinite(declared) && declared > MAX_BODY) {
      throw new RequestError(400, "invalid_body_size");
    }
    let bytes;
    try {
      bytes = new Uint8Array(await request.arrayBuffer());
    } catch {
      throw new RequestError(400, "invalid_request");
    }
    if (bytes.byteLength > MAX_BODY) throw new RequestError(400, "invalid_body_size");
    let body;
    try {
      body = JSON.parse(new TextDecoder().decode(bytes));
    } catch {
      throw new RequestError(400, "invalid_request");
    }
    if (body === null || typeof body !== "object" || Array.isArray(body)) {
      throw new RequestError(400, "object_required");
    }
    return body;
  }

  async function authRequest(grantType, payload) {
    const path = `/auth/v1/token?grant_type=${encodeURIComponent(grantType)}`;
    const response = await upstream(path, {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Accept: "application/json",
        apikey: apiKey,
      },
      body: JSON.stringify(payload),
    });
    if (response.ok) {
      const parsed = await readJson(response);
      if (parsed !== null && typeof parsed === "object" && !Array.isArray(parsed)) return parsed;
      throw new RequestError(502, "unexpected_auth_response");
    }
    if (response.status === 429) {
      await response.body?.cancel();
      throw new RequestError(429, "rate_limited");
    }
    if (grantType === "password") {
      await response.body?.cancel();
      if ([400, 401, 403, 422].includes(response.status)) {
        throw new RequestError(401, "invalid_credentials");
      }
      throw new RequestError(502, "upstream_unavailable");
    }
    if (grantType === "refresh_token") {
      const errorBody = await readJson(response);
      if (errorCodes(errorBody).some((code) => INVALID_REFRESH_CODES.has(code))) {
        throw new RequestError(401, "invalid_session");
      }
      if (response.status >= 500 || response.status === 408 || response.status === 425) {
        throw new RequestError(502, "upstream_unavailable");
      }
      throw new RequestError(502, "upstream_auth_error");
    }
    await response.body?.cancel();
    throw new RequestError(502, "unexpected_upstream_response");
  }

  function parseAuth(auth) {
    const token = auth.access_token;
    const refreshToken = auth.refresh_token;
    const subject = auth.user && typeof auth.user === "object" && typeof auth.user.id === "string"
      ? auth.user.id
      : typeof auth.sub === "string" ? auth.sub : "";
    const expiresIn = Number(auth.expires_in);
    const expiresAt = Number(auth.expires_at
      ?? (Number.isFinite(expiresIn) ? nowSeconds() + expiresIn : NaN));
    if (typeof token !== "string" || !token || token.length > 8192
        || typeof refreshToken !== "string" || !refreshToken
        || refreshToken.length > MAX_REFRESH_TOKEN_LENGTH || !subject
        || !Number.isSafeInteger(expiresAt) || expiresAt <= nowSeconds()) {
      throw new RequestError(502, "unexpected_auth_response");
    }
    return { token, refreshToken, subject, expiresAt };
  }

  async function rpc(action, args, accessToken) {
    const response = await upstream("/rest/v1/rpc/task_planner_sync_v1", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Accept: "application/json",
        apikey: apiKey,
        Authorization: `Bearer ${accessToken}`,
      },
      body: JSON.stringify({ action, args }),
    });
    if (!response.ok) {
      const payload = await readJson(response);
      if (response.status === 429) throw new RequestError(429, "rate_limited");
      if (response.status === 401 || response.status === 403) {
        const codes = errorCodes(payload);
        if (codes.some((code) => code === "JWT_EXPIRED" || code === "PGRST303"
            || code === "PGRST301" || code === "INVALID_SESSION")) {
          throw new RequestError(401, "invalid_session");
        }
        throw new RequestError(401, "invalid_session");
      }
      if (response.status >= 500 || response.status === 408 || response.status === 425) {
        throw new RequestError(502, "upstream_unavailable");
      }
      if (codesIncludeMissingFunction(payload)) {
        throw new RequestError(502, "sync_function_missing");
      }
      throw new RequestError(502, "upstream_database_error");
    }
    const result = await readJson(response);
    if (!Number.isInteger(result?.status) || result.status < 200 || result.status > 599
        || !result.body || typeof result.body !== "object") {
      throw new RequestError(502, "unexpected_database_response");
    }
    return result;
  }

  function codesIncludeMissingFunction(payload) {
    if (payload === null || typeof payload !== "object") return false;
    const text = `${payload.code ?? ""} ${payload.message ?? ""}`.toUpperCase();
    return text.includes("PGRST202") || text.includes("COULD NOT FIND THE FUNCTION");
  }

  async function login(request) {
    const { account, password } = await readObject(request);
    if (typeof account !== "string" || !account || account.length > 254
        || typeof password !== "string" || !password || password.length > 256) {
      throw new RequestError(400, "credentials_required");
    }
    const auth = await authRequest("password", { email: account, password });
    const session = parseAuth(auth);
    // Validates both the JWT and the task_planner.accounts owner whitelist.
    const result = await rpc("changes", { after: "0" }, session.token);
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
    const auth = await authRequest("refresh_token", { refresh_token: body.refreshToken });
    const session = parseAuth(auth);
    const result = await rpc("changes", { after: "0" }, session.token);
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

  function bearer(value) {
    const match = /^Bearer ([A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)$/i.exec(value ?? "");
    if (!match) throw new RequestError(401, "authentication_required");
    return match[1];
  }

  async function route(request) {
    const url = new URL(request.url, "http://localhost");
    const marker = url.pathname.lastIndexOf("/v1/");
    if (marker < 0) throw new RequestError(404, "route_not_found");
    const path = url.pathname.slice(marker);
    const method = request.method.toUpperCase();
    if (method === "POST" && path === "/v1/login") return login(request);
    if (method === "POST" && path === "/v1/session/refresh") return refresh(request);
    const token = bearer(request.headers.get("authorization"));
    if (method === "GET" && path === "/v1/changes") {
      return rpc("changes", { after: url.searchParams.get("after") ?? "0" }, token);
    }
    const task = /^\/v1\/tasks\/([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.exec(path);
    if (!task || !["GET", "PUT", "DELETE"].includes(method)) {
      throw new RequestError(404, "route_not_found");
    }
    const id = task[1].toLowerCase();
    const args = method === "GET" ? {} : await readObject(request);
    if (Object.hasOwn(args, "id")) throw new RequestError(400, "invalid_write_fields");
    return rpc(method.toLowerCase(), { ...args, id }, token);
  }

  return async function handle(request) {
    let result;
    try {
      result = await route(request);
    } catch (error) {
      result = error instanceof RequestError
        ? { status: error.status, body: { error: error.message } }
        : { status: 502, body: { error: "upstream_unavailable" } };
    }
    return new Response(JSON.stringify(result.body), {
      status: result.status,
      headers: {
        "Content-Type": "application/json; charset=utf-8",
        "Cache-Control": "no-store",
      },
    });
  };
}

let defaultHandler = null;

export default {
  fetch(request) {
    if (!defaultHandler) defaultHandler = createHandler();
    return defaultHandler(request);
  },
};

export { createHandler };
