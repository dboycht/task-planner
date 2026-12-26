package com.dboycht.taskplanner

import android.content.Intent
import android.net.ConnectivityManager
import android.net.Network
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.mutableStateOf
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import com.dboycht.taskplanner.ui.TaskPlannerRoot
import com.dboycht.taskplanner.ui.theme.TaskPlannerTheme
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch

class MainActivity : ComponentActivity() {

    /** 通知点进来要打开的任务 id；由 Root 消费后清空（避免重组时反复跳转）。 */
    private val pendingTaskId = mutableStateOf<Long?>(null)
    private var networkCallback: ConnectivityManager.NetworkCallback? = null

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // 进程重建时由 rememberSaveable 恢复页面栈，不再按旧 Intent 强行跳转。
        if (savedInstanceState == null) consumeIntent(intent)
        enableEdgeToEdge()
        lifecycleScope.launch {
            val sync = (application as TaskPlannerApp).taskSync
            sync.initialize()
            repeatOnLifecycle(Lifecycle.State.RESUMED) {
                while (true) {
                    if (sync.status.value.connected && !sync.status.value.busy) sync.refresh()
                    delay(5_000)
                }
            }
        }
        setContent {
            TaskPlannerTheme {
                TaskPlannerRoot(
                    openTaskId = pendingTaskId.value,
                    onOpenTaskConsumed = { pendingTaskId.value = null },
                )
            }
        }
    }

    override fun onStart() {
        super.onStart()
        val manager = getSystemService(ConnectivityManager::class.java) ?: return
        val callback = object : ConnectivityManager.NetworkCallback() {
            override fun onAvailable(network: Network) {
                lifecycleScope.launch {
                    val sync = (application as TaskPlannerApp).taskSync
                    val state = sync.status.value
                    if (lifecycle.currentState.isAtLeast(Lifecycle.State.STARTED)
                        && state.connected && !state.busy) {
                        sync.refresh()
                    }
                }
            }
        }
        try {
            manager.registerDefaultNetworkCallback(callback)
            networkCallback = callback
        } catch (_: RuntimeException) {
        }
    }

    override fun onStop() {
        super.onStop()
        val callback = networkCallback
        networkCallback = null
        if (callback != null) {
            try {
                getSystemService(ConnectivityManager::class.java)?.unregisterNetworkCallback(callback)
            } catch (_: IllegalArgumentException) {
            }
        }
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        setIntent(intent)
        consumeIntent(intent)
    }

    private fun consumeIntent(intent: Intent?) {
        val taskId = intent?.getLongExtra(EXTRA_TASK_ID, 0L) ?: 0L
        if (taskId > 0L) {
            pendingTaskId.value = taskId
            intent?.removeExtra(EXTRA_TASK_ID)
        }
    }

    companion object {
        const val EXTRA_TASK_ID = "extra_task_id"
    }
}
