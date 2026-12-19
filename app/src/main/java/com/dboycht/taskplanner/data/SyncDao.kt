package com.dboycht.taskplanner.data

import androidx.room.Dao
import androidx.room.Entity
import androidx.room.Index
import androidx.room.Insert
import androidx.room.PrimaryKey
import androidx.room.Query
import androidx.room.Upsert

@Entity(tableName = "sync_accounts")
data class SyncAccount(
    @PrimaryKey val scope: String,
    val server: String,
    val name: String,
    val databaseId: String,
    val cursor: Long = 0,
    val active: Boolean = true,
)

@Entity(tableName = "sync_outbox", indices = [Index(value = ["scope", "cloudId", "sequence"])])
data class SyncOperation(
    @PrimaryKey(autoGenerate = true) val sequence: Long = 0,
    val scope: String,
    val cloudId: String,
    val baseVersion: Long,
    val request: String,
    val deleting: Boolean,
    val conflict: String? = null,
)

@Dao
interface SyncDao {
    @Query("SELECT * FROM sync_accounts WHERE active = 1 LIMIT 1")
    suspend fun active(): SyncAccount?

    @Query("SELECT * FROM sync_accounts WHERE scope = :scope")
    suspend fun account(scope: String): SyncAccount?

    @Query("UPDATE sync_accounts SET active = 0 WHERE active = 1")
    suspend fun deactivate()

    @Upsert
    suspend fun saveAccount(account: SyncAccount)

    @Insert
    suspend fun enqueue(operation: SyncOperation)

    @Query("SELECT * FROM sync_outbox WHERE scope = :scope ORDER BY sequence")
    suspend fun pending(scope: String): List<SyncOperation>

    @Query("SELECT * FROM sync_outbox WHERE scope = :scope AND cloudId = :id ORDER BY sequence DESC LIMIT 1")
    suspend fun last(scope: String, id: String): SyncOperation?

    @Query("DELETE FROM sync_outbox WHERE sequence = :sequence")
    suspend fun acknowledge(sequence: Long)

    @Query("DELETE FROM sync_outbox WHERE scope = :scope AND cloudId = :id")
    suspend fun discard(scope: String, id: String)

    @Query("UPDATE sync_outbox SET conflict = :message WHERE sequence = :sequence")
    suspend fun markConflict(sequence: Long, message: String)
}
