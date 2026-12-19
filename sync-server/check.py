"""Exercise the local contract over HTTP with three independent sessions."""

import json
import secrets
import sqlite3
import tempfile
import threading
from contextlib import closing
from http.server import HTTPServer
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen
from uuid import uuid4

from server import Handler, create_account, database_instance, initialize_database


def verify(origin, password, database):
    def call(method, path, token=None, body=None, status=200):
        headers = {"Content-Type": "application/json"}
        if token:
            headers["Authorization"] = f"Bearer {token}"
        data = None if body is None else json.dumps(body).encode()
        try:
            response = urlopen(Request(origin + path, data, headers, method=method), timeout=5)
        except HTTPError as error:
            response = error
        with response:
            result = json.load(response)
            assert response.code == status, (method, path, response.code, result)
            return result

    def login(account):
        return call("POST", "/v1/login", body={"account": account, "password": password})

    call("GET", "/v1/changes", status=401)
    call("POST", "/v1/login", body={"account": "alice", "password": "wrong"}, status=401)
    alice1, alice2, bob = login("alice"), login("alice"), login("bob")
    database_id = alice1["databaseId"]
    assert database_id and alice2["databaseId"] == bob["databaseId"] == database_id
    a, b, other = alice1["token"], alice2["token"], bob["token"]
    assert len({a, b, other}) == 3
    task = f"/v1/tasks/{uuid4()}"
    create = {"operationId": str(uuid4()), "baseVersion": 0, "patch": {"title": "Report"}}
    assert call("PUT", task, a, create)["version"] == 1
    assert call("PUT", task, a, create)["version"] == 1
    assert call("GET", task, b)["title"] == "Report"
    first = call("GET", "/v1/changes", b)
    assert first["databaseId"] == database_id
    assert [item["version"] for item in first["changes"]] == [1]
    after = f"/v1/changes?after={first['cursor']}"
    assert call("GET", after, b)["changes"] == []
    edit = {"operationId": str(uuid4()), "baseVersion": 1, "patch": {"status": "DONE"}}
    call("GET", task, other, status=404)
    call("PUT", task, other, edit, status=404)
    delete = {"operationId": str(uuid4()), "baseVersion": 2}
    call("DELETE", task, other, delete, status=404)
    assert call("GET", "/v1/changes", other)["changes"] == []
    done = call("PUT", task, b, edit)
    assert done["completedAt"] and done["version"] == 2
    assert call("GET", after, a)["changes"] == [done]
    stale = {**edit, "operationId": str(uuid4())}
    assert call("PUT", task, a, stale, status=409)["current"] == done
    tombstone = call("DELETE", task, b, delete)
    assert tombstone["deleted"] and tombstone["version"] == 3
    assert call("GET", after, a)["changes"] == [done, tombstone]
    call("GET", task, a, status=404)
    call("PUT", task, a, stale, status=410)
    call("PUT", task, other, create)
    assert call("GET", task, other)["version"] == 1
    assert call("GET", task, a, status=404)["error"] == "task_not_found"
    assert len(call("GET", "/v1/changes", other)["changes"]) == 1
    with closing(sqlite3.connect(database)) as db:
        assert database_instance(db) == database_id
        initialize_database(db)
        assert database_instance(db) == database_id
    with closing(sqlite3.connect(database.with_name("rebuilt.sqlite"))) as rebuilt:
        initialize_database(rebuilt)
        assert database_instance(rebuilt) != database_id
    print("PASS: login, shared CRUD, incremental cursor, idempotency, conflict, deletion, "
          "account isolation, database instance id")


if __name__ == "__main__":
    scratch = Path(__file__).resolve().parent.parent / ".tmp"
    scratch.mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=scratch) as directory:
        database = Path(directory) / "check.sqlite"
        password = secrets.token_urlsafe(24)
        with closing(sqlite3.connect(database)) as db:
            initialize_database(db)
            create_account(db, "alice", password)
            create_account(db, "bob", password)
        with HTTPServer(("127.0.0.1", 0), Handler) as server:
            server.database = database
            worker = threading.Thread(target=server.serve_forever)
            worker.start()
            try:
                verify(f"http://127.0.0.1:{server.server_port}", password, database)
            finally:
                server.shutdown()
                worker.join()
