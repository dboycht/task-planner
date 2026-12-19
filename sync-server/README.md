# Task Planner local sync server

Run from the Task Planner project root with Python 3.12. Use local test
credentials. The server listens on loopback and uses an SQLite database.

```sh
python3 -B sync-server/server.py --db .tmp/sync.sqlite add-account alice
python3 -B sync-server/server.py --db .tmp/sync.sqlite serve
python3 -B sync-server/check.py
```

The check runs its own server and disposable database with three independent
sessions. Run it with assertions enabled, as shown.

| Request | Input and result |
| --- | --- |
| `POST /v1/login` | JSON `account` and `password`. Returns a session `token`, expiration in Unix seconds, and `databaseId`. |
| `GET /v1/tasks/{uuid}` | Returns the current live task. |
| `PUT /v1/tasks/{uuid}` | JSON `operationId` (UUID), `baseVersion` (0 for create), and `patch` (changed fields). Returns the resulting task. |
| `DELETE /v1/tasks/{uuid}` | JSON `operationId` and `baseVersion`. Returns a deletion marker. |
| `GET /v1/changes?after=0` | Returns ordered snapshots, including deletion markers, plus `cursor`, `hasMore`, and `databaseId`. Save the returned cursor after applying the page and continue while `hasMore` is true. |

Send `Authorization: Bearer <token>` after login. The server obtains the account
from the session. `databaseId` is stored in the SQLite database: it stays the same
across server restarts on the same file and changes when the database is rebuilt.
Keep cursors and local caches scoped to the server, account, and database instance.
`initialize_database(db)` creates the schema and the instance id; clients that do
not receive a `databaseId` must treat the backend as incompatible instead of
reusing an old cache.
Timestamps on tasks are Unix milliseconds. The server assigns creation and
update timestamps. Reminder entries use `anchor` (`START` or `DUE`) and
`offsetMinutes`.

Retry a write with the same operation UUID and request body. A stale version
gets HTTP 409 with the current task. An edit against a deleted task gets HTTP
410 with its deletion marker. The local server stores recurrence metadata.
Generating future instances and integrating Android are later phases.
