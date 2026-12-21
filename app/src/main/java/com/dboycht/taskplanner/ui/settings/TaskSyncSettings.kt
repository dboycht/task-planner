package com.dboycht.taskplanner.ui.settings

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.rememberCoroutineScope
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import com.dboycht.taskplanner.BuildConfig
import com.dboycht.taskplanner.TaskPlannerApp
import com.dboycht.taskplanner.data.TaskSync
import kotlinx.coroutines.launch

@Composable
internal fun TaskSyncSettings() {
    val sync = (LocalContext.current.applicationContext as TaskPlannerApp).taskSync
    val state by sync.status.collectAsStateWithLifecycle()
    val scope = rememberCoroutineScope()
    var server by remember(state.server) {
        mutableStateOf(state.server.ifBlank { if (BuildConfig.DEBUG) "http://127.0.0.1:8765" else "" })
    }
    var account by remember(state.account) { mutableStateOf(state.account) }
    var password by remember { mutableStateOf("") }
    var importing by remember { mutableStateOf(false) }
    var resolving by remember { mutableStateOf<TaskSync.Conflict?>(null) }
    Text("多端同步", style = MaterialTheme.typography.titleMedium)
    if (state.connected) {
        Text("账号 ${state.account} · 待上传 ${state.pending}")
    } else {
        if (state.account.isNotEmpty()) {
            Text("离线账号 ${state.account} · 待上传 ${state.pending}")
            if (state.message.isEmpty()) Text("重新登录同一账号即可继续同步。")
        }
        OutlinedTextField(server, { server = it }, Modifier.fillMaxWidth(), label = { Text("服务地址") }, singleLine = true)
        OutlinedTextField(account, { account = it }, Modifier.fillMaxWidth(), label = { Text("账号") }, singleLine = true)
        OutlinedTextField(password, { password = it }, Modifier.fillMaxWidth(), label = { Text("密码") },
            singleLine = true, visualTransformation = PasswordVisualTransformation())
    }
    if (state.message.isNotEmpty()) Text(state.message, color = MaterialTheme.colorScheme.error)
    Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
        if (state.connected) {
            TextButton(enabled = !state.busy, onClick = { scope.launch { sync.refresh() } }) { Text("立即同步") }
            TextButton(enabled = !state.busy, onClick = { importing = true }) { Text("上传本机待办") }
        } else {
            TextButton(enabled = !state.busy && account.isNotBlank() && password.isNotEmpty(), onClick = {
                val secret = password
                password = ""
                scope.launch { sync.login(server, account, secret) }
            }) { Text("登录") }
        }
        if (state.account.isNotEmpty()) {
            TextButton(enabled = !state.busy, onClick = { scope.launch { sync.logout() } }) { Text("退出同步") }
        }
    }
    state.conflicts.forEach { conflict ->
        Text("待处理：${conflict.title}")
        TextButton(enabled = state.connected && !state.busy, onClick = { resolving = conflict }) {
            Text("采用服务端版本")
        }
    }
    if (importing) {
        AlertDialog(onDismissRequest = { importing = false }, title = { Text("上传本机待办？") },
            text = { Text("尚未关联账号的待办将加入 ${state.account} 的同步队列。") },
            confirmButton = {
                TextButton(onClick = { importing = false; scope.launch { sync.importLocal() } }) { Text("上传") }
            },
            dismissButton = { TextButton(onClick = { importing = false }) { Text("取消") } })
    }
    resolving?.let { conflict ->
        AlertDialog(onDismissRequest = { resolving = null }, title = { Text("采用服务端版本？") },
            text = { Text("将放弃「${conflict.title}」尚未上传的操作。") },
            confirmButton = {
                TextButton(onClick = {
                    resolving = null
                    scope.launch { sync.useRemote(conflict.cloudId) }
                }) { Text("确认") }
            },
            dismissButton = { TextButton(onClick = { resolving = null }) { Text("取消") } })
    }
}
