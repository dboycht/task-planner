package com.dboycht.taskplanner

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import androidx.work.NetworkType
import androidx.work.WorkManager
import com.dboycht.taskplanner.data.TaskSync
import com.dboycht.taskplanner.model.Task
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.async
import kotlinx.coroutines.awaitAll
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertTrue
import org.junit.Test
import org.junit.runner.RunWith
import java.io.File
import java.net.HttpURLConnection
import java.net.URL
import java.util.concurrent.TimeUnit

@RunWith(AndroidJUnit4::class)
class SyncRecoveryInstrumentedTest {
    @Test
    fun sessionRecoveryFlow() = runBlocking(Dispatchers.IO) {
        val context = InstrumentationRegistry.getInstrumentation().targetContext
        val app = context.applicationContext as TaskPlannerApp
        val sync = app.taskSync
        val credentialFile = File(File(context.filesDir, "sync"), "session.credential")

        sync.initialize()
        assertFalse("fresh install should not be connected", sync.status.value.connected)
        assertFalse(credentialFile.exists())

        sync.login("http://127.0.0.1:8765", "alice", "pw-test")
        assertTrue("login should connect: " + sync.status.value.message, sync.status.value.connected)
        assertEquals(0, sync.status.value.pending)
        var server = control("/__test/status")
        assertEquals(1, server.getInt("login_count"))
        assertEquals("login (ttl 30s) should trigger first refresh before changes", 1, server.getInt("refresh_count"))
        assertTrue("encrypted credential file should exist", credentialFile.exists())
        val encrypted = String(credentialFile.readBytes(), Charsets.ISO_8859_1)
        assertFalse("credential file must not contain access token plaintext", encrypted.contains("access-"))
        assertFalse("credential file must not contain refresh token plaintext", encrypted.contains("refresh-"))
        println("[AND 1] login OK; encrypted credential persisted; first refresh=" + server.getInt("refresh_count"))
        println("[DBG] after login expiresIn=" + (expiresAtOf(sync) - System.currentTimeMillis() / 1000L))

        // Simulate the in-memory session loss of a process restart after the
        // access token enters the 60-second refresh window.
        delay(8_000)
        println("[DBG] after 8s expiresIn=" + (expiresAtOf(sync) - System.currentTimeMillis() / 1000L))
        clearSessionField(sync)
        sync.initialize()
        assertNotNull("cold initialize should restore the in-memory session", sessionField(sync))
        assertTrue("restored session should be connected", sync.status.value.connected)
        println("[DBG] after restore expiresIn=" + (expiresAtOf(sync) - System.currentTimeMillis() / 1000L))
        assertEquals("initialize alone must not refresh", 1, control("/__test/status").getInt("refresh_count"))
        sync.refresh()
        assertTrue("restored session should refresh and stay connected: " + sync.status.value.message,
            sync.status.value.connected)
        server = control("/__test/status")
        assertEquals("restored near-expiry session should refresh once", 2, server.getInt("refresh_count"))
        println("[AND 2] simulated process restart restored encrypted session and rotated refresh token")

        // A real 401 on the business request must refresh once and retry.
        control("/__test/invalidate_access")
        coroutineScope {
            List(3) { async { sync.refresh() } }.awaitAll()
        }
        assertTrue("401 recovery should stay connected: " + sync.status.value.message, sync.status.value.connected)
        assertEquals("", sync.status.value.message)
        server = control("/__test/status")
        assertEquals("three concurrent refreshes must share one access-token renewal", 3,
            server.getInt("refresh_count"))
        println("[AND 3] real 401 + 3 concurrent refresh callers -> one renewal -> retry OK")

        // Offline create leaves a durable outbox entry and schedules one
        // network-constrained unique WorkManager job; reconnect flushes it.
        control("/__test/offline")
        val offlineTitle = "AndroidOffline-" + System.currentTimeMillis()
        val offlineId = app.repository.save(Task(title = offlineTitle))
        assertTrue(offlineId > 0)
        app.maintenanceSync()
        sync.refresh()
        assertTrue(sync.status.value.connected)
        assertEquals("offline task should remain pending", 1, sync.status.value.pending)
        val infos = WorkManager.getInstance(context)
            .getWorkInfosForUniqueWork("task-planner-sync").get(5, TimeUnit.SECONDS)
        assertTrue("unique sync WorkManager work should exist", infos.isNotEmpty())
        assertEquals("there should be one unique sync work", 1, infos.size)
        assertEquals(NetworkType.CONNECTED, infos.single().constraints.requiredNetworkType)
        control("/__test/online")
        sync.refresh()
        assertEquals("online sync should flush outbox", 0, sync.status.value.pending)
        assertEquals(1, countTitle(control("/__test/status"), offlineTitle))
        println("[AND 4] offline create -> durable outbox + WorkManager scheduled -> online replay once")

        // Response-loss path: server applies PUT then closes; client must keep
        // the queued operation and retry the exact persisted operationId.
        control("/__test/drop_next_put")
        val lostTitle = "AndroidLost-" + System.currentTimeMillis()
        val lostId = app.repository.save(Task(title = lostTitle))
        assertTrue(lostId > 0)
        sync.refresh()
        assertEquals("response loss must keep pending operation", 1, sync.status.value.pending)
        assertEquals("server already applied the dropped PUT", 1, countTitle(control("/__test/status"), lostTitle))
        sync.refresh()
        assertEquals("same operation replay must dequeue", 0, sync.status.value.pending)
        server = control("/__test/status")
        assertEquals("replay must not create a duplicate task", 1, countTitle(server, lostTitle))
        assertTrue("duplicate operationId response was reused",
            server.getInt("duplicate_operation_count") >= 1)
        println("[AND 5] response-loss -> same pending operation replayed idempotently once")

        sync.logout()
        assertFalse(sync.status.value.connected)
        assertFalse("logout clears encrypted credential", credentialFile.exists())
        sync.initialize()
        assertFalse("after logout initialize must stay disconnected", sync.status.value.connected)
        println("[AND 6] logout clears credential and keeps re-init offline")
    }

    private fun control(path: String): JSONObject {
        val connection = URL("http://127.0.0.1:8765" + path).openConnection() as HttpURLConnection
        connection.requestMethod = "GET"
        connection.connectTimeout = 5_000
        connection.readTimeout = 5_000
        try {
            return connection.inputStream.bufferedReader(Charsets.UTF_8).use { JSONObject(it.readText()) }
        } finally {
            connection.disconnect()
        }
    }

    private fun countTitle(status: JSONObject, title: String): Int {
        val tasks: JSONArray = status.getJSONArray("tasks")
        var count = 0
        for (index in 0 until tasks.length()) {
            if (tasks.getJSONObject(index).getString("title") == title) count++
        }
        return count
    }

    private fun sessionField(sync: TaskSync): Any? {
        val field = TaskSync::class.java.getDeclaredField("session")
        field.isAccessible = true
        return field.get(sync)
    }

    private fun clearSessionField(sync: TaskSync) {
        val field = TaskSync::class.java.getDeclaredField("session")
        field.isAccessible = true
        field.set(sync, null)
    }

    private fun expiresAtOf(sync: TaskSync): Long {
        val session = sessionField(sync) ?: return 0L
        val field = session.javaClass.getDeclaredField("expiresAt")
        field.isAccessible = true
        return field.getLong(session)
    }
}
