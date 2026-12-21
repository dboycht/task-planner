package com.dboycht.taskplanner.data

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
    private data class Session(val api: LocalSyncApi, val token: String, val account: SyncAccount)
    private class InvalidCredentials : Exception()

    private val dao = db.syncDao()
    private val tasks = db.taskDao()
    private val mutex = Mutex()
    private var session: Session? = null
    private val _status = MutableStateFlow(Status())
    val status = _status.asStateFlow()

    suspend fun initialize() = mutex.withLock { refreshStatus() }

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
        session = Session(api, token, requireNotNull(dao.account(scope)))
        onRoomChanged(removed)
        synchronize()
    }

    suspend fun logout() = action {
        session = null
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
        if (session != null) synchronize()
    }

    suspend fun useRemote(cloudId: String) = action {
        val current = requireNotNull(session)
        checkDatabase(current, fetchChanges(current, 0))
        val snapshot = try {
            current.api.request("tasks/$cloudId", token = current.token)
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
                current.api.request("tasks/${operation.cloudId}", if (operation.deleting) "DELETE" else "PUT",
                    current.token, operation.request)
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
        current.api.request("changes?after=$cursor", token = current.token)

    private fun checkDatabase(current: Session, page: JSONObject) {
        if (page.getString("databaseId") != current.account.databaseId) {
            session = null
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
            if (error.status == 401) {
                session = null
                message = "登录已过期，请重新登录。同账号的待上传操作已保留。"
            } else {
                message = "同步失败（HTTP ${error.status}）"
            }
        } catch (error: Exception) {
            message = when (error.message) {
                "database_changed" -> "服务端数据库已更换，请重新登录。旧队列已保留"
                else -> "无法同步，请检查服务地址和网络"
            }
        }
        refreshStatus(message)
    }
}
