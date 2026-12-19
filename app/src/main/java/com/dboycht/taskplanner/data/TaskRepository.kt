package com.dboycht.taskplanner.data

import androidx.room.withTransaction
import com.dboycht.taskplanner.model.RecurrenceGenerator
import com.dboycht.taskplanner.model.Task
import com.dboycht.taskplanner.model.TaskStatus
import kotlinx.coroutines.flow.Flow
import kotlinx.coroutines.flow.map
import java.time.ZoneId
import java.util.UUID

/**
 * 任务仓库：Room 是单一事实源（系统日历是投影，由 CalendarSyncManager 在外层跟进；
 * 重复任务是普通行的集合，滚动生成见 RecurrenceGenerator）。
 */
class TaskRepository(private val db: AppDatabase) {
    private val dao = db.taskDao()
    private val sync = db.syncDao()

    fun observeTasks(): Flow<List<Task>> =
        dao.observeAll().map { list -> list.map { it.toDomain() } }

    suspend fun getTask(id: Long): Task? = dao.getById(id)?.toDomain()

    /** 提醒重排 / 日历同步用的一次性快照。 */
    suspend fun allTasks(): List<Task> = dao.getAll().map { it.toDomain() }

    suspend fun getByGroup(group: String): List<Task> =
        dao.getByGroup(group).map { it.toDomain() }

    /** 日历投影映射回写（CalendarSyncManager 专用）。 */
    suspend fun setCalendarEventId(id: Long, eventId: Long?) =
        dao.setCalendarEventId(id, eventId)

    /**
     * 新建（id == 0）返回新 id；更新返回原 id。时间戳在此收口。
     * 重复任务在此分配/保留系列标识，并即时滚动生成下一次（保底未来一个实例）。
     */
    suspend fun save(task: Task, now: Long = System.currentTimeMillis(), expectedUpdatedAt: Long? = null): Long = db.withTransaction {
        val group = task.recurGroup
            ?: (if (task.recurRule.isRecurring) newGroupId() else null)
        val previous = if (task.id == 0L) null else
            dao.getById(task.id) ?: return@withTransaction 0L
        if (expectedUpdatedAt != null && previous?.updatedAt != expectedUpdatedAt) return@withTransaction 0L
        val scope = if (previous == null) sync.active()?.scope else previous.syncScope
        val entity = task.toEntity().copy(
            recurGroup = group, createdAt = previous?.createdAt ?: now, updatedAt = now,
            calendarEventId = previous?.calendarEventId,
            syncScope = scope, cloudId = previous?.cloudId ?: scope?.let { UUID.randomUUID().toString() },
            cloudVersion = previous?.cloudVersion ?: 0,
            timeZone = if (group == null) null else previous?.timeZone ?: ZoneId.systemDefault().id,
        )
        val id = if (previous == null) dao.insert(entity) else task.id.also { dao.update(entity) }
        enqueue(entity)
        if (task.recurRule.isRecurring && scope == null) ensureRecurrence(now)
        id
    }

    /**
     * 勾选完成 / 取消完成；completedAt 随之登记或清空。
     * 重复任务勾完成后可能补出下一次（滚动窗口保底）。
     */
    suspend fun setDone(id: Long, done: Boolean, now: Long = System.currentTimeMillis()) = db.withTransaction {
        val existing = dao.getById(id) ?: return@withTransaction
        val updated = existing.copy(
                status = if (done) TaskStatus.DONE.ordinal else TaskStatus.TODO.ordinal,
                completedAt = if (done) now else null,
                updatedAt = now,
        )
        dao.update(updated)
        enqueue(updated)
        if (done && existing.recurGroup != null && existing.syncScope == null) ensureRecurrence(now)
    }

    /**
     * 删除：返回**被删任务的删除前快照**（含 calendarEventId），调用方据此清理日历投影。
     * 重复任务删除语义（v1）：
     * - [deleteSeries] = true ⇒ 整个系列（同 recurGroup）全部删除；
     * - 否则只删这一条；若它恰是组内「最新实例」（种子），把其余行的规则清掉，
     *   防止滚动生成下一轮把它原样补回来（僵尸）。
     */
    suspend fun delete(
        id: Long,
        deleteSeries: Boolean = false,
        now: Long = System.currentTimeMillis(),
    ): List<Task> = db.withTransaction {
        val target = dao.getById(id) ?: return@withTransaction emptyList()
        val group = target.recurGroup
        if (deleteSeries && group != null) {
            val all = dao.getByGroup(group).filter { it.syncScope == target.syncScope }
            all.forEach { enqueue(it, deleting = true); dao.deleteById(it.id) }
            return@withTransaction all.map { it.toDomain() }
        }
        enqueue(target, deleting = true)
        dao.deleteById(id)
        if (group != null && target.syncScope == null) {
            val groupRows = dao.getByGroup(group)
            val seed = groupRows.maxWithOrNull(
                compareBy<TaskEntity> { it.dueTime ?: Long.MIN_VALUE }.thenBy { it.id }
            )
            if (seed != null && seed.id == id) {
                // 删的是种子：系列止于剩余最后一条。
                dao.clearRuleByGroup(group)
            }
        }
        listOf(target.toDomain())
    }

    /**
     * 滚动生成：对每个重复组物化「第一个 > now 的下一次」（90 天封顶，每组至多 1 条）。
     * 幂等：组内已有该时刻实例则跳过。应用启动 / 保存 / 勾完成 / 系统时间事件后调用。
     */
    suspend fun ensureRecurrence(now: Long = System.currentTimeMillis()) = db.withTransaction {
        val zone = ZoneId.systemDefault()
        val tasks = dao.getAll().filter { it.syncScope == null }.map { it.toDomain() }
        val plan = RecurrenceGenerator.planNextInstances(tasks, now, zone)
        for (p in plan) {
            dao.insert(
                p.source.toEntity().copy(
                    id = 0L,
                    startTime = p.startTime,
                    dueTime = p.dueTime,
                    status = TaskStatus.TODO.ordinal,
                    completedAt = null,
                    calendarEventId = null,
                    recurGroup = p.source.recurGroup,
                    createdAt = now,
                    updatedAt = now,
                )
            )
        }
    }

    internal suspend fun enqueue(entity: TaskEntity, deleting: Boolean = false) {
        val scope = entity.syncScope ?: return
        val cloudId = requireNotNull(entity.cloudId)
        val base = sync.last(scope, cloudId)?.let { it.baseVersion + 1 } ?: entity.cloudVersion
        sync.enqueue(SyncOperation(scope = scope, cloudId = cloudId, baseVersion = base,
            request = entity.request(base, deleting), deleting = deleting))
    }

    private fun newGroupId(): String = "g" + UUID.randomUUID().toString().replace("-", "").take(16)
}
