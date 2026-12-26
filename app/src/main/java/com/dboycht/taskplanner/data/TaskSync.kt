package com.dboycht.taskplanner.data

import android.content.Context
import androidx.room.withTransaction
import com.dboycht.taskplanner.model.Task
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import org.json.JSONArray
import org.json.JSONObject
import java.time.ZoneId
import java.util.UUID

class TaskSync(
    context: Context,
    private val db: AppDatabase,
    private val repository: TaskRepository,
    private val onRoomChanged: (List<Task>) -> Unit,
) {
    data class Status(
        val server: String = "",
        val account: String = "",
        val connected: Boolean = false,
        val busy: Boolean = false,
        val pending: Int = 0,
        val conflicts: List<Conflict> = emptyList(),
        val message: String = "",
    )

    data class Conflict(val cloudId: String, val title: String, val reason: String)

    private class Session(
        val api: LocalSyncApi,
        val account: SyncAccount,
        var token: String,
        var refreshToken: String,
        var subject: String,
        var expiresAt: Long,
        val generation: Int,
    ) {
        override fun toString(): String = "Session(server=${api.server}, account=${account.name})"
    }

    private class InvalidCredentials : Exception()

    private val dao = db.syncDao()
    private val tasks = db.taskDao()
    private val mutex = Mutex()
    private val credentials = SessionCredentialStore(context)
    private val scheduler = SyncBackgroundScheduler(context)
    private var session: Session? = null
    private var generation = 0
    private val _status = MutableStateFlow(Status())
    val status = _status.asStateFlow()

    suspend fun initialize() = action {
        restoreIfNeeded()
    }

    suspend fun login(server: String, account: String, password: String) = action {
        val name = account.trim()
        require(name.isNotEmpty() && password.isNotEmpty())
        val api = LocalSyncApi(server)
        val result = try {
            api.request("login", "POST", data = JSONObject().put("account", name)
                .put("password", password).toString())
        } catch (error: SyncHttpError) {
            if (error.status != 401) throw error
            throw InvalidCredentials()
        }
        val databaseId = UUID.fromString(result.getString("databaseId")).toString()
        val token = result.getString("token")
        val refreshToken = result.optionalString("refreshToken")
        val subject = result.optionalString("subject")
        val expiresAt = result.optLong("expiresAt", 0L)
        val scope = JSONArray(listOf(api.server, databaseId, name)).toString()
        val removed = if (dao.active()?.scope == scope) emptyList() else db.withTransaction {
            val hidden = tasks.getAll().filter { it.syncScope != null && it.syncScope != scope }
            dao.deactivate()
            val binding = (dao.account(scope) ?: SyncAccount(scope, api.server, name, databaseId))
                .copy(active = true)
            dao.saveAccount(binding)
            hidden.forEach { tasks.setCalendarEventId(it.id, null) }
            hidden.map { it.toDomain() }
        }
        val binding = requireNotNull(dao.account(scope))
        val nextGeneration = ++generation
        val next = Session(api, binding, token, refreshToken, subject, expiresAt, nextGeneration)
        credentials.save(next.toRecord())
        session = next
        onRoomChanged(removed)
        synchronize()
    }

    suspend fun logout() = action {
        generation += 1
        session = null
        credentials.clear()
        scheduler.cancel()
        val removed = db.withTransaction {
            val hidden = tasks.getAll().filter { it.syncScope != null }
            hidden.forEach { tasks.setCalendarEventId(it.id, null) }
            dao.deactivate()
            hidden.map { it.toDomain() }
        }
        onRoomChanged(removed)
    }

    suspend fun importLocal() = action {
        val binding = requireNotNull(dao.active())
        db.withTransaction {
            for (task in tasks.getLocalTasks()) {
                val synced = task.copy(syncScope = binding.scope, cloudId = UUID.randomUUID().toString(),
                    timeZone = task.timeZone ?: task.recurGroup?.let { ZoneId.systemDefault().id })
                tasks.update(synced)
                repository.enqueue(synced)
            }
        }
        if (session != null) synchronize()
    }

    suspend fun refresh() = action {
        restoreIfNeeded()
        if (session != null) synchronize()
    }

    suspend fun useRemote(cloudId: String) = action {
        val current = requireNotNull(session)
        checkDatabase(current, fetchChanges(current, 0))
        val snapshot = try {
            authorizedRequest(current, "tasks/$cloudId")
        } catch (error: SyncHttpError) {
            if (error.status != 404) throw error
            JSONObject().put("id", cloudId).put("deleted", true)
        }
        val removed = db.withTransaction {
            dao.discard(current.account.scope, cloudId)
            applySnapshot(current.account.scope, snapshot)
        }
        onRoomChanged(listOfNotNull(removed))
    }

    fun scheduleBackgroundSyncIfNeeded() {
        if (session != null || credentials.exists()) scheduler.schedule()
    }

    private suspend fun restoreIfNeeded() {
        if (session != null) return
        val record = credentials.read() ?: return
        val api = try {
            LocalSyncApi(record.server)
        } catch (_: IllegalArgumentException) {
            credentials.clear()
            return
        }
        val scope = JSONArray(listOf(api.server, record.databaseId, record.account)).toString()
        val binding = dao.account(scope)
        val active = dao.active()
        if (binding == null || active?.scope != scope || binding.server != api.server
            || binding.name != record.account || binding.databaseId != record.databaseId) {
            credentials.clear()
            return
        }
        if (record.token.isBlank()) {
            credentials.clear()
            return
        }
        if (record.refreshToken.isBlank() && record.expiresAt <= nowSeconds()) {
            credentials.clear()
            return
        }
        session = Session(
            api = api,
            account = binding,
            token = record.token,
            refreshToken = record.refreshToken,
            subject = record.subject,
            expiresAt = record.expiresAt,
            generation = ++generation,
        )
    }

    private fun Session.toRecord(): SyncSessionRecord = SyncSessionRecord(
        server = api.server,
        account = account.name,
        databaseId = account.databaseId,
        subject = subject,
        token = token,
        refreshToken = refreshToken,
        expiresAt = expiresAt,
    )

    private suspend fun ensureFresh(session: Session) {
        if (shouldAttemptRefresh(session.refreshToken, session.expiresAt, nowSeconds())) {
            refreshSession(session)
        }
    }

    private suspend fun authorizedRequest(
        session: Session,
        path: String,
        method: String = "GET",
        data: String? = null,
    ): JSONObject {
        if (session !== this.session) throw CancellationException("session_superseded")
        ensureFresh(session)
        try {
            return session.api.request(path, method, session.token, data)
        } catch (error: SyncHttpError) {
            if (error.status != 401) throw error
            if (session.refreshToken.isEmpty()) {
                dropSessionIfCurrent(session)
                throw error
            }
            refreshSession(session)
            try {
                return session.api.request(path, method, session.token, data)
            } catch (retryError: SyncHttpError) {
                if (retryError.status == 401) dropSessionIfCurrent(session)
                throw retryError
            }
        }
    }

    private suspend fun refreshSession(session: Session) {
        if (session !== this.session || session.generation != generation) {
            throw CancellationException("session_superseded")
        }
        if (session.refreshToken.isEmpty()) {
            throw SyncHttpError(401, JSONObject().put("error", "invalid_session"))
        }
        val result = try {
            session.api.request(
                "session/refresh", "POST",
                data = JSONObject().put("refreshToken", session.refreshToken).toString(),
            )
        } catch (error: SyncHttpError) {
            if (error.status == 401) dropSessionIfCurrent(session)
            throw error
        }
        if (session !== this.session || session.generation != generation) {
            throw CancellationException("session_superseded")
        }
        val newToken = result.optionalString("token")
        val newRefresh = result.optionalString("refreshToken")
        val newSubject = result.optionalString("subject")
        val newDatabaseId = result.optionalString("databaseId")
        val newExpiresAt = result.optLong("expiresAt", 0L)
        val now = nowSeconds()
        if (newToken.isEmpty() || newRefresh.isEmpty() || newSubject.isEmpty()
            || newDatabaseId.isEmpty() || newExpiresAt <= now) {
            throw SyncHttpError(502, JSONObject().put("error", "unexpected_auth_response"))
        }
        if (!refreshScopeMatches(session.subject, session.account.databaseId, newSubject, newDatabaseId)) {
            dropSessionIfCurrent(session)
            throw SyncHttpError(401, JSONObject().put("error", "session_scope_changed"))
        }
        val record = SyncSessionRecord(
            server = session.api.server,
            account = session.account.name,
            databaseId = session.account.databaseId,
            subject = newSubject,
            token = newToken,
            refreshToken = newRefresh,
            expiresAt = newExpiresAt,
        )
        // Persist the rotated pair before any queued operation can be released.
        credentials.save(record)
        if (session !== this.session || session.generation != generation) {
            throw CancellationException("session_superseded")
        }
        session.token = newToken
        session.refreshToken = newRefresh
        session.subject = newSubject
        session.expiresAt = newExpiresAt
    }

    private suspend fun dropSessionIfCurrent(expected: Session) {
        if (session !== expected) return
        dropSession()
    }

    private suspend fun dropSession() {
        generation += 1
        session = null
        credentials.clear()
    }

    private suspend fun synchronize() {
        val current = requireNotNull(session)
        val scope = current.account.scope
        val cursor = requireNotNull(dao.account(scope)).cursor
        val pending = dao.pending(scope)
        val firstPage = fetchChanges(current, cursor)
        checkDatabase(current, firstPage)
        val blocked = mutableSetOf<String>()
        var uploaded = false
        for (operation in pending) {
            if (operation.conflict != null) blocked.add(operation.cloudId)
            if (operation.cloudId in blocked) continue
            val result = try {
                authorizedRequest(
                    current,
                    "tasks/${operation.cloudId}",
                    if (operation.deleting) "DELETE" else "PUT",
                    operation.request,
                )
            } catch (error: SyncHttpError) {
                if (error.status !in setOf(400, 404, 409, 410)) throw error
                dao.markConflict(operation.sequence, error.body.optString("error", "rejected"))
                blocked.add(operation.cloudId)
                continue
            }
            db.withTransaction {
                val entity = tasks.getCloudTask(scope, operation.cloudId)
                if (entity != null) tasks.update(entity.copy(cloudVersion = result.getLong("version")))
                dao.acknowledge(operation.sequence)
            }
            uploaded = true
        }
        var after = cursor
        var nextPage = if (uploaded) null else firstPage
        do {
            val page = nextPage ?: fetchChanges(current, after)
            nextPage = null
            checkDatabase(current, page)
            val changes = page.getJSONArray("changes")
            val next = page.getLong("cursor")
            check(!page.getBoolean("hasMore") || next > after)
            val removed = db.withTransaction {
                val snapshots = buildList {
                    for (index in 0 until changes.length()) {
                        val item = changes.getJSONObject(index)
                        if (dao.last(scope, item.getString("id")) == null) {
                            applySnapshot(scope, item)?.let { add(it) }
                        }
                    }
                }
                dao.saveAccount(current.account.copy(cursor = next))
                snapshots
            }
            if (changes.length() > 0) onRoomChanged(removed)
            after = next
        } while (page.getBoolean("hasMore"))
    }

    private suspend fun fetchChanges(current: Session, cursor: Long) =
        authorizedRequest(current, "changes?after=$cursor")

    private suspend fun checkDatabase(current: Session, page: JSONObject) {
        if (page.getString("databaseId") != current.account.databaseId) {
            dropSessionIfCurrent(current)
            error("database_changed")
        }
    }

    private suspend fun applySnapshot(scope: String, snapshot: JSONObject): Task? {
        val entity = tasks.getCloudTask(scope, snapshot.getString("id"))
        if (snapshot.getBoolean("deleted")) {
            entity?.let { tasks.deleteById(it.id) }
            return entity?.toDomain()
        }
        if (entity == null || snapshot.getLong("version") >= entity.cloudVersion) {
            val imported = snapshot.entity(scope, entity)
            if (entity == null) tasks.insert(imported) else tasks.update(imported)
        }
        return null
    }

    private suspend fun refreshStatus(message: String = "") {
        val binding = dao.active()
        val pending = binding?.let { dao.pending(it.scope) }.orEmpty()
        val conflicts = pending.filter { it.conflict != null }.map {
            val title = tasks.getCloudTask(it.scope, it.cloudId)?.title ?: it.cloudId
            Conflict(it.cloudId, title, requireNotNull(it.conflict))
        }
        _status.value = Status(
            binding?.server.orEmpty(), binding?.name.orEmpty(), session != null,
            pending = pending.size, conflicts = conflicts, message = message,
        )
    }

    private suspend fun action(block: suspend () -> Unit) = mutex.withLock {
        _status.value = _status.value.copy(busy = true)
        var message = ""
        try {
            block()
        } catch (error: CancellationException) {
            _status.value = _status.value.copy(busy = false)
            throw error
        } catch (_: InvalidCredentials) {
            message = "账号或密码错误，请重新输入。"
        } catch (error: SyncHttpError) {
            when (error.status) {
                401 -> {
                    dropSession()
                    message = "登录已过期，请重新登录。同账号的待上传操作已保留。"
                }
                429 -> message = "同步请求过于频繁，请稍后重试。"
                in 500..599 -> message = "同步服务暂时不可用（HTTP ${error.status}），稍后重试。"
                else -> message = "同步失败（HTTP ${error.status}）"
            }
        } catch (error: Exception) {
            message = when (error.message) {
                "database_changed" -> "服务端数据库已更换，请重新登录。旧队列已保留"
                else -> "无法同步，请检查服务地址和网络"
            }
        }
        refreshStatus(message)
        scheduleAfterAction()
    }

    private fun scheduleAfterAction() {
        val state = _status.value
        if (state.connected && state.pending > state.conflicts.size) {
            scheduler.schedule()
        }
    }

    private fun nowSeconds(): Long = System.currentTimeMillis() / 1000L
}

private fun JSONObject.optionalString(key: String): String {
    val value = opt(key) ?: return ""
    return if (value === JSONObject.NULL) "" else value.toString()
}
