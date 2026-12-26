package com.dboycht.taskplanner.data

import android.content.Context
import androidx.work.BackoffPolicy
import androidx.work.Constraints
import androidx.work.CoroutineWorker
import androidx.work.ExistingWorkPolicy
import androidx.work.NetworkType
import androidx.work.OneTimeWorkRequestBuilder
import androidx.work.WorkManager
import androidx.work.WorkerParameters
import com.dboycht.taskplanner.TaskPlannerApp
import java.util.concurrent.TimeUnit

internal class SyncBackgroundScheduler(context: Context) {
    private val appContext = context.applicationContext
    private val manager by lazy { WorkManager.getInstance(appContext) }

    fun schedule() {
        val request = OneTimeWorkRequestBuilder<SyncWorker>()
            .setConstraints(
                Constraints.Builder()
                    .setRequiredNetworkType(NetworkType.CONNECTED)
                    .build(),
            )
            .setBackoffCriteria(BackoffPolicy.EXPONENTIAL, 30, TimeUnit.SECONDS)
            .build()
        manager.enqueueUniqueWork(WORK_NAME, ExistingWorkPolicy.KEEP, request)
    }

    fun cancel() {
        manager.cancelUniqueWork(WORK_NAME)
    }

    private companion object {
        const val WORK_NAME = "task-planner-sync"
    }
}

/**
 * One network-constrained unique background entry into the same TaskSync mutex
 * used by manual/foreground sync. WorkManager retries transient failures with
 * its own backoff; after a force-stop the work resumes when the app is opened.
 */
class SyncWorker(
    appContext: Context,
    params: WorkerParameters,
) : CoroutineWorker(appContext, params) {
    override suspend fun doWork(): Result {
        val app = applicationContext as? TaskPlannerApp ?: return Result.success()
        val sync = app.taskSync
        sync.initialize()
        sync.refresh()
        val state = sync.status.value
        return if (state.connected && state.pending > state.conflicts.size) {
            Result.retry()
        } else {
            Result.success()
        }
    }
}
