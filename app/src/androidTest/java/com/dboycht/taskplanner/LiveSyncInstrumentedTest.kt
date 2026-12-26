package com.dboycht.taskplanner

import android.app.Instrumentation
import android.content.Context
import android.net.ConnectivityManager
import android.net.NetworkCapabilities
import android.os.ParcelFileDescriptor
import android.util.Log
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.work.NetworkType
import androidx.work.WorkManager
import com.dboycht.taskplanner.data.TaskSync
import com.dboycht.taskplanner.model.Task
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.TimeUnit

/**
 * Opt-in live-server check for a fresh debug emulator. There is no config in
 * source control: a host writes `files/sync-live-config.json` into the debug
 * app sandbox immediately before running this class. The test deletes that file
 * before making requests and never prints its contents, passwords, or tokens.
 * Without the file JUnit marks the test as skipped, so normal offline test runs
 * are unaffected. Use test data only; the check adds uniquely named tasks to
 * the dedicated test account and verifies them against `/v1/changes`.
 */
@RunWith(AndroidJUnit4::class)
class LiveSyncInstrumentedTest {
    @Test
    fun liveCloudBaseFlow() = runBlocking(Dispatchers.IO) {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val app = context.applicationContext as TaskPlannerApp
        val sync = app.taskSync
        val configFile = File(context.filesDir, "sync-live-config.json")
        assumeTrue("Live config absent; skipping real-server flow", configFile.exists())

        val rawConfig = configFile.readText(Charsets.UTF_8)
        assertTrue("Live config must be removed from the sandbox before use", configFile.delete())
        val config = JSONObject(rawConfig)
        val server = config.getString("server").trim().trimEnd('/')
        val account = config.getString("account").trim()
        val password = config.getString("password")
        val expectedTitles = buildList {
            val values = config.optJSONArray("expectedTitles") ?: return@buildList
            for (index in 0 until values.length()) add(values.getString(index))
        }
        assertTrue("HTTPS test server required", server.startsWith("https://"))

        val credentialFile = File(File(context.filesDir, "sync"), "session.credential")

        sync.initialize()
        assertFalse("fresh emulator should start disconnected", sync.status.value.connected)
        assertFalse("fresh emulator should have no saved credential", credentialFile.exists())

        // 1. Real login and pull. The credential must be persisted encrypted.
        sync.login(server, account, password)
        assertTrue("live login should connect: " + sync.status.value.message, sync.status.value.connected)
        assertEquals("live login should not leave pending work", 0, sync.status.value.pending)
        val loginToken = sessionString(sync, "token")
        val loginRefresh = sessionString(sync, "refreshToken")
        assertTrue("login must return an access token", loginToken.isNotEmpty())
        assertTrue("login must return a refresh token", loginRefresh.isNotEmpty())
        assertTrue("encrypted credential file must exist", credentialFile.exists())
        var encrypted = String(credentialFile.readBytes(), Charsets.ISO_8859_1)
        assertFalse("credential file must not contain access token plaintext", encrypted.contains(loginToken))
        assertFalse("credential file must not contain refresh token plaintext", encrypted.contains(loginRefresh))
        trace("[LIVE 1] real sync server login OK; five-field session connected; encrypted credential persisted")
        if (expectedTitles.isNotEmpty()) {
            val localTitles = app.repository.allTasks().map { it.title }.toSet()
            for (title in expectedTitles) {
                assertTrue("login pull should include cross-device task: " + title, title in localTitles)
            }
            trace("[LIVE 0] login pull included all " + expectedTitles.size +
                " cross-device titles created earlier by Windows")
        }

        // 2. Put the in-memory session at expiry to exercise the real rotating
        // refresh endpoint, then force one real 401 + refresh + retry.
        setSessionExpiry(sync, System.currentTimeMillis() / 1000L - 5)
        sync.refresh()
        assertTrue("near-expiry refresh should stay connected: " + sync.status.value.message,
            sync.status.value.connected)
        val refreshedToken = sessionString(sync, "token")
        val refreshedRefresh = sessionString(sync, "refreshToken")
        assertTrue("real refresh must rotate access token", refreshedToken != loginToken)
        assertTrue("real refresh must rotate refresh token", refreshedRefresh != loginRefresh)
        assertTrue("refreshed expiry should be in the future", sessionExpiry(sync) > System.currentTimeMillis() / 1000L + 60)
        encrypted = String(credentialFile.readBytes(), Charsets.ISO_8859_1)
        assertFalse("rotated access token must be encrypted at rest", encrypted.contains(refreshedToken))
        assertFalse("rotated refresh token must be encrypted at rest", encrypted.contains(refreshedRefresh))

        setSessionString(sync, "token", "invalid-access-token-for-401-test")
        sync.refresh()
        assertTrue("401 should refresh once and retry successfully: " + sync.status.value.message,
            sync.status.value.connected)
        assertEquals("401 retry should finish cleanly", "", sync.status.value.message)
        val recoveredToken = sessionString(sync, "token")
        val recoveredRefresh = sessionString(sync, "refreshToken")
        assertTrue("401 recovery must replace access token", recoveredToken != "invalid-access-token-for-401-test")
        assertTrue("401 recovery must rotate refresh token", recoveredRefresh != refreshedRefresh)
        encrypted = String(credentialFile.readBytes(), Charsets.ISO_8859_1)
        assertFalse("recovered access token must be encrypted at rest", encrypted.contains(recoveredToken))
        assertFalse("recovered refresh token must be encrypted at rest", encrypted.contains(recoveredRefresh))
        trace("[LIVE 2] real refresh rotated both tokens; real 401 -> one refresh -> retry OK")

        // 3. Create online and verify exactly one remote task with that title.
        val onlineTitle = "AndLiveOnline-" + System.currentTimeMillis()
        val onlineId = app.repository.save(Task(title = onlineTitle))
        assertTrue("online test task should be saved locally", onlineId > 0)
        sync.refresh()
        assertTrue("online upload should stay connected: " + sync.status.value.message, sync.status.value.connected)
        assertEquals("online upload should flush the outbox", 0, sync.status.value.pending)
        val tokenForRead = sessionString(sync, "token")
        assertEquals("online test task should exist once remotely", 1,
            remoteTitleCount(server, tokenForRead, onlineTitle))
        trace("[LIVE 3] real online create/upload OK; remote title count=1")

        // 4. Disable both emulator WiFi and mobile data, create offline, verify
        // the outbox + unique CONNECTED work, then restore networks and wait for
        // WorkManager to replay without calling TaskSync.refresh manually.
        val offlineTitle = "AndLiveOffline-" + System.currentTimeMillis()
        try {
            val wifiOff = shell(instrumentation, "svc wifi disable").trim()
            val dataOff = shell(instrumentation, "svc data disable").trim()
            trace("[LIVE 4-debug] disable outputs wifi='" + wifiOff + "' data='" + dataOff + "' network=" +
                describeNetwork(context))
            assertTrue("emulator network should be offline before creating",
                waitUntil(25_000) { activeNetworkAbsent(context) })
            delay(2_000)
            assertTrue("emulator network should stay absent", activeNetworkAbsent(context))
            assertTrue("HTTP must be unreachable before creating offline", !httpReachable(server))
            val offlineId = app.repository.save(Task(title = offlineTitle))
            assertTrue("offline test task should be saved locally", offlineId > 0)
            app.maintenanceSync()
            sync.refresh() // the offline attempt records the pending state; no upload is possible
            assertEquals("offline task should be queued", 1, sync.status.value.pending)
            assertTrue("offline failure should keep the session", sync.status.value.connected)

            val infos = WorkManager.getInstance(context)
                .getWorkInfosForUniqueWork("task-planner-sync").get(5, TimeUnit.SECONDS)
            val unfinished = infos.filter { !it.state.isFinished }
            assertTrue("there should be one unfinished unique sync work, got " + infos.map { it.state },
                unfinished.size == 1)
            assertEquals("sync work must require a connected network", NetworkType.CONNECTED,
                unfinished.single().constraints.requiredNetworkType)
            delay(2_000)
            assertEquals("offline task must not be acknowledged before reconnect", 1, sync.status.value.pending)
            trace("[LIVE 4a] both networks off; offline create queued; unique CONNECTED work=" +
                unfinished.single().state)

            shell(instrumentation, "svc wifi enable")
            shell(instrumentation, "svc data enable")
            assertTrue("emulator HTTP should return", waitUntil(30_000) { httpReachable(server) })
            val replayed = waitUntil(120_000) {
                val state = sync.status.value
                state.connected && state.pending == 0
            }
            if (!replayed) {
                val finalInfos = WorkManager.getInstance(context)
                    .getWorkInfosForUniqueWork("task-planner-sync").get(5, TimeUnit.SECONDS)
                trace("[LIVE 4-debug] work states=" + finalInfos.map { it.state } +
                    " status=" + sync.status.value)
            }
            assertTrue("WorkManager should automatically replay after reconnect; status=" + sync.status.value,
                replayed)
            val finalToken = sessionString(sync, "token")
            assertEquals("reconnected upload should exist once remotely", 1,
                remoteTitleCount(server, finalToken, offlineTitle))
            assertEquals("earlier online task should still exist once remotely", 1,
                remoteTitleCount(server, finalToken, onlineTitle))
            trace("[LIVE 4b] network restored; WorkManager auto-replay pending=0; remote title count=1")
        } finally {
            shell(instrumentation, "svc wifi enable")
            shell(instrumentation, "svc data enable")
            waitUntil(30_000) { httpReachable(server) }
        }

        // 5. Logout clears the encrypted credential and leaves no pending work.
        sync.logout()
        assertFalse("logout should disconnect", sync.status.value.connected)
        assertFalse("logout should remove the encrypted credential", credentialFile.exists())
        trace("[LIVE 5] logout cleared encrypted credential")
    }

    /** Phase 1: login with a password, pull Windows tasks, go offline, queue a
     *  task and leave the process WITHOUT logging out. The next am instrument
     *  invocation is a new app process (instrumentation force-stops the old one). */
    @Test
    fun liveRestartSeedFlow() = runBlocking(Dispatchers.IO) {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val app = context.applicationContext as TaskPlannerApp
        val sync = app.taskSync
        val configFile = File(context.filesDir, "sync-live-config.json")
        assumeTrue("Restart seed config absent; skipping", configFile.exists())
        val config = JSONObject(configFile.readText(Charsets.UTF_8))
        assertTrue("Restart seed config should be deleted before use", configFile.delete())
        val server = config.getString("server").trim().trimEnd('/')
        val account = config.getString("account").trim()
        val password = config.getString("password")
        val offlineTitle = config.getString("offlineTitle")
        val expectedTitles = buildList {
            val values = config.optJSONArray("expectedTitles") ?: return@buildList
            for (index in 0 until values.length()) add(values.getString(index))
        }
        val credentialFile = File(File(context.filesDir, "sync"), "session.credential")
        sync.initialize()
        assertFalse("seed should start with no saved session", sync.status.value.connected)
        assertFalse("seed should start with no encrypted credential", credentialFile.exists())
        sync.login(server, account, password)
        assertTrue("real Supabase login should succeed: " + sync.status.value.message, sync.status.value.connected)
        assertEquals("login should pull existing remote work", 0, sync.status.value.pending)
        val titles = app.repository.allTasks().map { it.title }.toSet()
        for (title in expectedTitles) assertTrue("seed login should pull Windows task: " + title, title in titles)
        trace("[RESTART 1] real login with password pulled Windows tasks; titles=" + expectedTitles.size +
            " encryptedCredential=" + credentialFile.exists())

        shell(instrumentation, "svc wifi disable")
        shell(instrumentation, "svc data disable")
        assertTrue("networks should be absent before offline create", waitUntil(25_000) { activeNetworkAbsent(context) })
        delay(2_000)
        assertTrue("network should remain absent", activeNetworkAbsent(context))
        assertTrue("HTTP must be unreachable before offline create", !httpReachable(server))
        assertTrue("seed task save should succeed", app.repository.save(Task(title = offlineTitle)) > 0)
        app.maintenanceSync()
        sync.refresh()
        assertEquals("offline task should remain pending", 1, sync.status.value.pending)
        assertTrue("offline failure should retain the session", sync.status.value.connected)
        assertTrue("encrypted credential should remain for restart", credentialFile.exists())
        val infos = WorkManager.getInstance(context)
            .getWorkInfosForUniqueWork("task-planner-sync").get(5, TimeUnit.SECONDS)
        assertTrue("there should be an unfinished sync work after seed", infos.any { !it.state.isFinished })
        trace("[RESTART 2] queued offline title=" + offlineTitle + " pending=1; no logout; networks left disabled")
    }

    /** Phase 2 runs in a fresh app process. It must restore the saved session
     *  with no password, then let WorkManager do the real renewal + replay. */
    @Test
    fun liveRestartResumeFlow() = runBlocking(Dispatchers.IO) {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        val app = context.applicationContext as TaskPlannerApp
        val sync = app.taskSync
        val configFile = File(context.filesDir, "sync-live-config.json")
        assumeTrue("Restart resume config absent; skipping", configFile.exists())
        val config = JSONObject(configFile.readText(Charsets.UTF_8))
        assertTrue("Restart resume config should be deleted before use", configFile.delete())
        val offlineTitle = config.getString("offlineTitle")
        val expectedTitles = buildList {
            val values = config.optJSONArray("expectedTitles") ?: return@buildList
            for (index in 0 until values.length()) add(values.getString(index))
        }
        val credentialFile = File(File(context.filesDir, "sync"), "session.credential")
        assertTrue("credential should survive process kill", credentialFile.exists())
        sync.initialize()
        assertTrue("encrypted session should restore without password: " + sync.status.value.message,
            sync.status.value.connected)
        val server = sync.status.value.server
        assertEquals("persisted pending operation should remain", 1, sync.status.value.pending)
        val titles = app.repository.allTasks().map { it.title }.toSet()
        for (title in expectedTitles) assertTrue("restored local state should include: " + title, title in titles)
        assertFalse("network must still be disabled at resume start", httpReachable(server))
        val oldToken = sessionString(sync, "token")
        val oldRefresh = sessionString(sync, "refreshToken")
        val oldExpiry = sessionExpiry(sync)
        val infos = WorkManager.getInstance(context)
            .getWorkInfosForUniqueWork("task-planner-sync").get(5, TimeUnit.SECONDS)
        val pendingWork = infos.filter { !it.state.isFinished }
        assertTrue("restart should have network-constrained sync work queued", pendingWork.isNotEmpty())
        assertEquals("queued work should require CONNECTED", NetworkType.CONNECTED,
            pendingWork.first().constraints.requiredNetworkType)
        trace("[RESTART 3] fresh process restored credential without password; pending=1 oldExpiry=" + oldExpiry +
            " work=" + pendingWork.map { it.state })

        // Simulate token reaching the refresh window without waiting for natural expiry.
        setSessionExpiry(sync, System.currentTimeMillis() / 1000L - 5)
        shell(instrumentation, "svc wifi enable")
        shell(instrumentation, "svc data enable")
        assertTrue("emulator HTTP should return after resume", waitUntil(30_000) { httpReachable(server) })
        val recovered = waitUntil(120_000) {
            val state = sync.status.value
            if (!state.connected || state.pending != 0) return@waitUntil false
            val nowRefresh = runCatching { sessionString(sync, "refreshToken") }.getOrNull()
            val nowToken = runCatching { sessionString(sync, "token") }.getOrNull()
            nowRefresh != null && nowRefresh != oldRefresh && nowToken != null && nowToken != oldToken
        }
        if (!recovered) trace("[RESTART debug] status=" + sync.status.value +
            " work=" + WorkManager.getInstance(context).getWorkInfosForUniqueWork("task-planner-sync")
                .get(5, TimeUnit.SECONDS).map { it.state })
        assertTrue("WorkManager should automatically renew and replay after restart; status=" + sync.status.value,
            recovered)
        assertTrue("automatic renewal should leave a future expiry", sessionExpiry(sync) >
            System.currentTimeMillis() / 1000L + 60)
        val newToken = sessionString(sync, "token")
        assertEquals("offline task should exist once remotely after WorkManager replay", 1,
            remoteTitleCount(server, newToken, offlineTitle))
        trace("[RESTART 4] no password + no manual refresh; WorkManager auto-renewed tokens and replayed pending=0; remote count=1")
        sync.logout()
        assertFalse("logout should disconnect", sync.status.value.connected)
        assertFalse("logout should clear the encrypted credential", credentialFile.exists())
        trace("[RESTART 5] cleanup logout cleared credential")
    }

    private fun session(sync: TaskSync): Any {
        val field = TaskSync::class.java.getDeclaredField("session")
        field.isAccessible = true
        return requireNotNull(field.get(sync)) { "session unexpectedly missing" }
    }

    private fun sessionString(sync: TaskSync, name: String): String {
        val field = session(sync).javaClass.getDeclaredField(name)
        field.isAccessible = true
        return field.get(session(sync)) as String
    }

    private fun setSessionString(sync: TaskSync, name: String, value: String) {
        val field = session(sync).javaClass.getDeclaredField(name)
        field.isAccessible = true
        field.set(session(sync), value)
    }

    private fun sessionExpiry(sync: TaskSync): Long {
        val field = session(sync).javaClass.getDeclaredField("expiresAt")
        field.isAccessible = true
        return field.getLong(session(sync))
    }

    private fun setSessionExpiry(sync: TaskSync, seconds: Long) {
        val field = session(sync).javaClass.getDeclaredField("expiresAt")
        field.isAccessible = true
        field.setLong(session(sync), seconds)
    }

    private fun shell(instrumentation: Instrumentation, command: String): String {
        val descriptor = instrumentation.uiAutomation.executeShellCommand(command)
        return ParcelFileDescriptor.AutoCloseInputStream(descriptor).use {
            String(it.readBytes(), Charsets.UTF_8)
        }
    }

    private fun activeNetworkAbsent(context: Context): Boolean =
        context.getSystemService(ConnectivityManager::class.java).activeNetwork == null

    private fun describeNetwork(context: Context): String {
        val manager = context.getSystemService(ConnectivityManager::class.java)
        val network = manager.activeNetwork ?: return "active=null"
        val capabilities = manager.getNetworkCapabilities(network)
        return "active=" + network + " internet=" + (capabilities?.hasCapability(NetworkCapabilities.NET_CAPABILITY_INTERNET) == true) +
            " validated=" + (capabilities?.hasCapability(NetworkCapabilities.NET_CAPABILITY_VALIDATED) == true) +
            " wifi=" + (capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_WIFI) == true) +
            " cellular=" + (capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_CELLULAR) == true) +
            " vpn=" + (capabilities?.hasTransport(NetworkCapabilities.TRANSPORT_VPN) == true)
    }

    private fun httpReachable(server: String): Boolean {
        val connection = URL("$server/v1/changes?after=0").openConnection() as HttpURLConnection
        return try {
            connection.requestMethod = "GET"
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 2_000
            connection.readTimeout = 2_000
            connection.responseCode in 200..499
        } catch (_: IOException) {
            false
        } finally {
            connection.disconnect()
        }
    }

    private fun trace(message: String) {
        Log.i("TaskPlannerLive", message)
        println(message)
    }

    private suspend fun waitUntil(timeoutMillis: Long, condition: () -> Boolean): Boolean {
        val deadline = System.currentTimeMillis() + timeoutMillis
        while (System.currentTimeMillis() < deadline) {
            if (condition()) return true
            delay(1_000)
        }
        return condition()
    }

    private fun remoteTitleCount(server: String, token: String, title: String): Int {
        val connection = URL("$server/v1/changes?after=0").openConnection() as HttpURLConnection
        try {
            connection.requestMethod = "GET"
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 5_000
            connection.readTimeout = 10_000
            connection.setRequestProperty("Authorization", "Bearer $token")
            val status = connection.responseCode
            assertEquals("changes should be readable with the live access token", 200, status)
            val body = connection.inputStream.bufferedReader(Charsets.UTF_8).use { it.readText() }
            val changes = JSONObject(body).getJSONArray("changes")
            var count = 0
            for (index in 0 until changes.length()) {
                val entry = changes.getJSONObject(index)
                if (!entry.optBoolean("deleted", false) && entry.optString("title") == title) count++
            }
            return count
        } finally {
            connection.disconnect()
        }
    }
}
