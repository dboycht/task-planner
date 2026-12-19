package com.dboycht.taskplanner.data

import androidx.room.Database
import androidx.room.RoomDatabase
import androidx.room.migration.Migration
import androidx.sqlite.db.SupportSQLiteDatabase

@Database(
    entities = [TaskEntity::class, ReminderPresetEntity::class, SyncAccount::class, SyncOperation::class],
    version = 5,
    exportSchema = false,
)
abstract class AppDatabase : RoomDatabase() {
    abstract fun taskDao(): TaskDao
    abstract fun reminderPresetDao(): ReminderPresetDao
    abstract fun syncDao(): SyncDao

    companion object {
        val MIGRATION_4_5 = object : Migration(4, 5) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL("ALTER TABLE tasks ADD COLUMN syncScope TEXT")
                db.execSQL("ALTER TABLE tasks ADD COLUMN cloudId TEXT")
                db.execSQL("ALTER TABLE tasks ADD COLUMN cloudVersion INTEGER NOT NULL DEFAULT 0")
                db.execSQL("ALTER TABLE tasks ADD COLUMN timeZone TEXT")
                db.execSQL("CREATE UNIQUE INDEX index_tasks_syncScope_cloudId ON tasks(syncScope, cloudId)")
                db.execSQL("CREATE TABLE sync_accounts (scope TEXT NOT NULL PRIMARY KEY, server TEXT NOT NULL, name TEXT NOT NULL, databaseId TEXT NOT NULL, cursor INTEGER NOT NULL, active INTEGER NOT NULL)")
                db.execSQL("CREATE TABLE sync_outbox (sequence INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL, scope TEXT NOT NULL, cloudId TEXT NOT NULL, baseVersion INTEGER NOT NULL, request TEXT NOT NULL, deleting INTEGER NOT NULL, conflict TEXT)")
                db.execSQL("CREATE INDEX index_sync_outbox_scope_cloudId_sequence ON sync_outbox(scope, cloudId, sequence)")
            }
        }

        /** v1→v2：新增 reminder_presets 表（提醒预设）。 */
        val MIGRATION_1_2: Migration = object : Migration(1, 2) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL(
                    "CREATE TABLE IF NOT EXISTS `reminder_presets` (" +
                        "`id` INTEGER PRIMARY KEY AUTOINCREMENT NOT NULL, " +
                        "`name` TEXT NOT NULL, " +
                        "`policy` TEXT NOT NULL, " +
                        "`isBuiltIn` INTEGER NOT NULL, " +
                        "`sortOrder` INTEGER NOT NULL)"
                )
            }
        }

        /**
         * v2→v3：tasks.priority 语义从三档枚举 ordinal（HIGH=0/MEDIUM=1/LOW=2）
         * 改为 0~100 连续值（越大越紧急）。列类型不变，只换算存量数据。
         */
        val MIGRATION_2_3: Migration = object : Migration(2, 3) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL(
                    "UPDATE tasks SET priority = CASE priority " +
                        "WHEN 0 THEN 100 WHEN 1 THEN 50 WHEN 2 THEN 0 ELSE priority END"
                )
            }
        }

        /** v3→v4：tasks 新增重复任务两列（recurRule / recurGroup），存量行均为 NULL = 不重复。 */
        val MIGRATION_3_4: Migration = object : Migration(3, 4) {
            override fun migrate(db: SupportSQLiteDatabase) {
                db.execSQL("ALTER TABLE tasks ADD COLUMN recurRule TEXT")
                db.execSQL("ALTER TABLE tasks ADD COLUMN recurGroup TEXT")
            }
        }
    }
}
