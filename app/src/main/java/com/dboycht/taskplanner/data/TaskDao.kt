package com.dboycht.taskplanner.data

import androidx.room.Dao
import androidx.room.Insert
import androidx.room.Query
import androidx.room.Update
import kotlinx.coroutines.flow.Flow

@Dao
interface TaskDao {

    /** 无截止的排最后，其余按到期升序；priority 为 0~100 连续值，越大越紧急 → 降序。 */
    @Query("SELECT * FROM tasks WHERE $VISIBLE ORDER BY dueTime IS NULL, dueTime, priority DESC, title")
    fun observeAll(): Flow<List<TaskEntity>>

    /** 提醒重排用的一次性全量快照（不订阅，避免后台常驻观察者）。 */
    @Query("SELECT * FROM tasks WHERE $VISIBLE")
    suspend fun getAll(): List<TaskEntity>

    @Query("SELECT * FROM tasks WHERE id = :id AND ($VISIBLE)")
    suspend fun getById(id: Long): TaskEntity?

    /** 重复系列的全部实例（删除系列 / 防僵尸生成用）。 */
    @Query("SELECT * FROM tasks WHERE recurGroup = :group AND ($VISIBLE)")
    suspend fun getByGroup(group: String): List<TaskEntity>

    @Insert
    suspend fun insert(entity: TaskEntity): Long

    @Update
    suspend fun update(entity: TaskEntity)

    @Query("DELETE FROM tasks WHERE id = :id")
    suspend fun deleteById(id: Long)

    /** 系列止步：清掉组内所有行的重复规则（种子实例被删后防僵尸再生成）。 */
    @Query("UPDATE tasks SET recurRule = '' WHERE recurGroup = :group AND syncScope IS NULL")
    suspend fun clearRuleByGroup(group: String)

    /** 日历投影映射回写（null = 无事件/已清理）。 */
    @Query("UPDATE tasks SET calendarEventId = :eventId WHERE id = :id")
    suspend fun setCalendarEventId(id: Long, eventId: Long?)

    @Query("SELECT * FROM tasks WHERE syncScope = :scope AND cloudId = :cloudId")
    suspend fun getCloudTask(scope: String, cloudId: String): TaskEntity?

    @Query("SELECT * FROM tasks WHERE syncScope IS NULL")
    suspend fun getLocalTasks(): List<TaskEntity>

    companion object {
        const val VISIBLE = "syncScope IS NULL OR syncScope IN (SELECT scope FROM sync_accounts WHERE active = 1)"
    }
}
