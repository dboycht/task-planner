package com.dboycht.taskplanner.data

import com.dboycht.taskplanner.BuildConfig
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI

internal class SyncHttpError(val status: Int, val body: JSONObject) : IOException()

internal class LocalSyncApi(address: String) {
    val server = address.trim().trimEnd('/')
    private val uri = URI(server)

    init {
        require(uri.host != null && uri.userInfo == null && uri.rawQuery == null && uri.rawFragment == null)
        require(uri.scheme == "https" ||
            (BuildConfig.DEBUG && uri.scheme == "http" && uri.host == "127.0.0.1")) {
            "Use HTTPS or the debug loopback address"
        }
    }

    suspend fun request(path: String, method: String = "GET", token: String? = null, data: String? = null): JSONObject =
        withContext(Dispatchers.IO) {
            val connection = URI("$server/v1/$path").toURL().openConnection() as HttpURLConnection
            try {
                connection.requestMethod = method
                connection.instanceFollowRedirects = false
                connection.connectTimeout = 3500
                connection.readTimeout = 3500
                token?.let { connection.setRequestProperty("Authorization", "Bearer $it") }
                if (data != null) {
                    connection.doOutput = true
                    connection.setRequestProperty("Content-Type", "application/json")
                    val bytes = data.toByteArray(Charsets.UTF_8)
                    connection.setFixedLengthStreamingMode(bytes.size)
                    connection.outputStream.use { it.write(bytes) }
                }
                val status = connection.responseCode
                val body = (if (status in 200..299) connection.inputStream else connection.errorStream)
                    ?.bufferedReader(Charsets.UTF_8)?.use { it.readText() }
                if (status !in 200..299) throw SyncHttpError(status, runCatching { JSONObject(body.orEmpty()) }
                    .getOrElse { JSONObject() })
                JSONObject(body.orEmpty())
            } finally {
                connection.disconnect()
            }
        }
}
