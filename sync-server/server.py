import argparse
import getpass
import hashlib
import hmac
import json
import secrets
import sqlite3
import time
from contextlib import closing
from http.server import BaseHTTPRequestHandler, HTTPServer
from pathlib import Path
from urllib.parse import parse_qs, urlsplit
from uuid import UUID, uuid4


SCHEMA = """
CREATE TABLE IF NOT EXISTS accounts (
    name TEXT PRIMARY KEY, salt BLOB NOT NULL, password_hash BLOB NOT NULL
);
CREATE TABLE IF NOT EXISTS sessions (
    token_hash BLOB PRIMARY KEY, account TEXT NOT NULL, expires INTEGER NOT NULL
);
CREATE TABLE IF NOT EXISTS changes (
    cursor INTEGER NOT NULL, account TEXT NOT NULL, task_id TEXT NOT NULL,
    operation_id TEXT NOT NULL, request TEXT NOT NULL, snapshot TEXT NOT NULL,
    PRIMARY KEY(account, cursor),
    UNIQUE(account, operation_id)
);
CREATE INDEX IF NOT EXISTS changes_task ON changes(account, task_id, cursor);
CREATE TABLE IF NOT EXISTS meta (
    key TEXT PRIMARY KEY, value TEXT NOT NULL
);
"""

DEFAULTS = {
    "description": "", "startTime": None, "dueTime": None, "priority": 50,
    "status": "TODO", "tags": [], "reminderPolicy": [], "recurRule": None,
    "recurGroup": None, "timeZone": None, "completedAt": None,
}


def initialize_database(db):
    db.executescript(SCHEMA)
    with db:
        db.execute("INSERT OR IGNORE INTO meta(key, value) VALUES ('instanceId', ?)",
                   (str(uuid4()),))


def database_instance(db):
    row = db.execute("SELECT value FROM meta WHERE key = 'instanceId'").fetchone()
    if row is None:
        raise RuntimeError("database instance id is missing")
    return row[0]


class APIError(Exception):
    def __init__(self, status, error, **details):
        self.status = status
        self.body = {"error": error, **details}


def encode(value):
    return json.dumps(value, sort_keys=True, allow_nan=False)


def password_hash(password, salt):
    return hashlib.scrypt(password.encode(), salt=salt, n=2**17, r=8, p=1,
                          maxmem=256 * 1024 * 1024)


def token_hash(token):
    return hashlib.sha256(token.encode()).digest()


def create_account(db, name, password):
    if not name or not password:
        raise ValueError("Account and password are required")
    salt = secrets.token_bytes(16)
    with db:
        db.execute("INSERT INTO accounts VALUES (?, ?, ?)",
                   (name, salt, password_hash(password, salt)))


def now_ms():
    return time.time_ns() // 1_000_000


def validate_task(task):
    if not isinstance(task["title"], str) or not task["title"].strip():
        raise APIError(400, "title_required")
    if task["status"] not in ("TODO", "DOING", "DONE"):
        raise APIError(400, "invalid_status")
    if type(task["priority"]) is not int or not 0 <= task["priority"] <= 100:
        raise APIError(400, "invalid_priority")
    for field in ("startTime", "dueTime", "completedAt"):
        if task[field] is not None and type(task[field]) is not int:
            raise APIError(400, "invalid_timestamp", field=field)
    start, due = task["startTime"], task["dueTime"]
    if start is not None and due is not None and start > due:
        raise APIError(400, "due_before_start")
    if not isinstance(task["tags"], list) or any(
        not isinstance(tag, str) for tag in task["tags"]
    ):
        raise APIError(400, "invalid_tags")
    if not isinstance(task["description"], str) or any(
        task[field] is not None and not isinstance(task[field], str)
        for field in ("recurRule", "recurGroup", "timeZone")
    ):
        raise APIError(400, "invalid_text_field")
    policy = task["reminderPolicy"]
    if not isinstance(policy, list) or any(
        not isinstance(point, dict) or point.get("anchor") not in ("START", "DUE")
        or type(point.get("offsetMinutes")) is not int or point["offsetMinutes"] < 0
        or set(point) != {"anchor", "offsetMinutes"} for point in policy
    ):
        raise APIError(400, "invalid_reminder_policy")


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_):
        pass

    def read_json(self):
        size = int(self.headers.get("Content-Length", "0"))
        if not 0 < size <= 65536:
            raise APIError(400, "invalid_body_size")
        value = json.loads(self.rfile.read(size))
        if not isinstance(value, dict):
            raise APIError(400, "object_required")
        return value

    def account(self, db):
        scheme, _, token = self.headers.get("Authorization", "").partition(" ")
        if scheme.lower() != "bearer" or not token:
            raise APIError(401, "authentication_required")
        row = db.execute(
            "SELECT account FROM sessions WHERE token_hash = ? AND expires > ?",
            (token_hash(token), int(time.time())),
        ).fetchone()
        if row is None:
            raise APIError(401, "invalid_session")
        return row[0]

    def login(self, db):
        body = self.read_json()
        name, password = body.get("account"), body.get("password")
        if not isinstance(name, str) or not isinstance(password, str):
            raise APIError(400, "credentials_required")
        row = db.execute("SELECT salt, password_hash FROM accounts WHERE name = ?",
                         (name,)).fetchone()
        salt, expected = row or (bytes(16), bytes(64))
        matches = hmac.compare_digest(password_hash(password, salt), expected)
        if row is None or not matches:
            raise APIError(401, "invalid_credentials")
        token = secrets.token_urlsafe(32)
        expires = int(time.time()) + 86400
        with db:
            db.execute("DELETE FROM sessions WHERE expires <= ?", (int(time.time()),))
            db.execute("INSERT INTO sessions VALUES (?, ?, ?)",
                       (token_hash(token), name, expires))
        return {"token": token, "expiresAt": expires, "databaseId": database_instance(db)}

    def latest(self, db, account, task_id):
        row = db.execute(
            "SELECT snapshot FROM changes WHERE account = ? AND task_id = ? "
            "ORDER BY cursor DESC LIMIT 1", (account, task_id),
        ).fetchone()
        return json.loads(row[0]) if row else None

    def mutate(self, db, account, task_id):
        body = self.read_json()
        operation = str(UUID(body["operationId"]))
        base = body["baseVersion"]
        if type(base) is not int or base < 0:
            raise APIError(400, "invalid_base_version")
        expected = {"operationId", "baseVersion"}
        if self.command == "PUT":
            expected.add("patch")
        if set(body) != expected:
            raise APIError(400, "invalid_write_fields")
        request = encode([self.command, task_id, body])
        with db:
            db.execute("BEGIN IMMEDIATE")
            previous = db.execute(
                "SELECT request, snapshot FROM changes WHERE account = ? AND operation_id = ?",
                (account, operation),
            ).fetchone()
            if previous:
                if previous[0] != request:
                    raise APIError(409, "operation_id_reused")
                return json.loads(previous[1])
            current = self.latest(db, account, task_id)
            if current and current["deleted"]:
                raise APIError(410, "task_deleted", current=current)
            if current is None and (base or self.command == "DELETE"):
                raise APIError(404, "task_not_found")
            if current and current["version"] != base:
                raise APIError(409, "version_conflict", current=current)
            now = now_ms()
            snapshot = {"id": task_id, "version": base + 1, "updatedAt": now,
                        "deleted": self.command == "DELETE"}
            if self.command == "PUT":
                patch = body["patch"]
                if not isinstance(patch, dict) or set(patch) - (DEFAULTS.keys() | {"title"}):
                    raise APIError(400, "invalid_task_fields")
                task = {**DEFAULTS, "title": "", **(current or {}), **patch}
                validate_task(task)
                if task["status"] == "DONE":
                    if task["completedAt"] is None:
                        task["completedAt"] = now
                else:
                    task["completedAt"] = None
                snapshot = {**task, **snapshot, "createdAt": task.get("createdAt", now)}
            db.execute(
                "INSERT INTO changes(cursor, account, task_id, operation_id, request, snapshot) "
                "VALUES ((SELECT COALESCE(MAX(cursor), 0) + 1 FROM changes WHERE account = ?), "
                "?, ?, ?, ?, ?)", (account, account, task_id, operation, request, encode(snapshot)),
            )
            return snapshot

    def route(self, db):
        url = urlsplit(self.path)
        if self.command == "POST" and url.path == "/v1/login":
            return self.login(db)
        account = self.account(db)
        if self.command == "GET" and url.path == "/v1/changes":
            after = int(parse_qs(url.query, keep_blank_values=True).get("after", ["0"])[0])
            if not 0 <= after < 2**63:
                raise APIError(400, "invalid_cursor")
            rows = db.execute(
                "SELECT cursor, snapshot FROM changes WHERE account = ? AND cursor > ? "
                "ORDER BY cursor LIMIT 101", (account, after),
            ).fetchall()
            page = rows[:100]
            return {"changes": [json.loads(row[1]) for row in page],
                    "cursor": page[-1][0] if page else after, "hasMore": len(rows) > 100,
                    "databaseId": database_instance(db)}
        if url.path.startswith("/v1/tasks/"):
            task_id = str(UUID(url.path.removeprefix("/v1/tasks/")))
            if self.command == "GET":
                task = self.latest(db, account, task_id)
                if task is None or task["deleted"]:
                    raise APIError(404, "task_not_found")
                return task
            if self.command in ("PUT", "DELETE"):
                return self.mutate(db, account, task_id)
        raise APIError(404, "route_not_found")

    def dispatch(self):
        try:
            with closing(sqlite3.connect(self.server.database)) as db:
                result = self.route(db)
            status = 200
        except APIError as error:
            status, result = error.status, error.body
        except (ValueError, TypeError, KeyError):
            status, result = 400, {"error": "invalid_request"}
        payload = encode(result).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Cache-Control", "no-store")
        self.send_header("Content-Length", str(len(payload)))
        self.end_headers()
        self.wfile.write(payload)

    do_GET = do_POST = do_PUT = do_DELETE = dispatch


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--db", type=Path, required=True)
    commands = parser.add_subparsers(dest="command", required=True)
    commands.add_parser("add-account").add_argument("name")
    commands.add_parser("serve").add_argument("--port", type=int, default=8765)
    args = parser.parse_args()
    args.db.parent.mkdir(parents=True, exist_ok=True)
    args.db.touch(mode=0o600, exist_ok=True)
    with closing(sqlite3.connect(args.db)) as db:
        initialize_database(db)
        if args.command == "add-account":
            password = getpass.getpass("Password: ")
            if password != getpass.getpass("Confirm password: "):
                parser.error("Passwords differ")
            try:
                create_account(db, args.name, password)
            except (ValueError, sqlite3.IntegrityError) as error:
                parser.error(str(error))
            return
    with HTTPServer(("127.0.0.1", args.port), Handler) as server:
        server.database = args.db
        print(f"Listening on http://127.0.0.1:{server.server_port}", flush=True)
        server.serve_forever()


if __name__ == "__main__":
    main()
