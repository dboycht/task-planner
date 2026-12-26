package com.dboycht.taskplanner.data

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.nio.file.AtomicMoveNotSupportedException
import java.nio.file.Files
import java.nio.file.StandardCopyOption
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

internal data class SyncSessionRecord(
    val server: String,
    val account: String,
    val databaseId: String,
    val subject: String,
    val token: String,
    val refreshToken: String,
    val expiresAt: Long,
) {
    override fun toString(): String =
        "SyncSessionRecord(server=$server, account=$account, databaseId=$databaseId)"
}

/**
 * Encrypted session credential, stored only in the app-private files directory.
 *
 * The AES-GCM key is held by Android Keystore and never leaves it in plaintext;
 * neither token is written to the Room database, logs, or state backup paths.
 */
internal class SessionCredentialStore(context: Context) {
    private val directory = File(context.applicationContext.filesDir, "sync")
    private val file = File(directory, "session.credential")
    private val temporary = File(directory, "session.credential.tmp")

    fun exists(): Boolean = file.exists()

    suspend fun save(record: SyncSessionRecord) = withContext(Dispatchers.IO) {
        directory.mkdirs()
        val plain = record.toJson().toByteArray(Charsets.UTF_8)
        try {
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.ENCRYPT_MODE, getOrCreateKey())
            val iv = cipher.iv
            val ciphertext = cipher.doFinal(plain)
            val payload = ByteArray(2 + iv.size + ciphertext.size)
            payload[0] = FORMAT_VERSION
            payload[1] = iv.size.toByte()
            iv.copyInto(payload, destinationOffset = 2)
            ciphertext.copyInto(payload, destinationOffset = 2 + iv.size)
            try {
                FileOutputStream(temporary).use { output ->
                    output.write(payload)
                    output.fd.sync()
                }
                try {
                    Files.move(
                        temporary.toPath(),
                        file.toPath(),
                        StandardCopyOption.ATOMIC_MOVE,
                        StandardCopyOption.REPLACE_EXISTING,
                    )
                } catch (_: AtomicMoveNotSupportedException) {
                    Files.move(temporary.toPath(), file.toPath(), StandardCopyOption.REPLACE_EXISTING)
                }
            } finally {
                temporary.delete()
                payload.fill(0)
            }
        } finally {
            plain.fill(0)
        }
    }

    suspend fun read(): SyncSessionRecord? = withContext(Dispatchers.IO) {
        if (!file.exists()) return@withContext null
        try {
            val payload = file.readBytes()
            if (payload.size < 2 + MIN_IV_SIZE + MIN_TAG_SIZE || payload[0] != FORMAT_VERSION) {
                return@withContext null
            }
            val ivSize = payload[1].toInt() and 0xFF
            if (ivSize < MIN_IV_SIZE || payload.size <= 2 + ivSize + MIN_TAG_SIZE) {
                return@withContext null
            }
            val key = existingKey() ?: return@withContext null
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(
                Cipher.DECRYPT_MODE,
                key,
                GCMParameterSpec(TAG_BITS, payload.copyOfRange(2, 2 + ivSize)),
            )
            val plain = cipher.doFinal(payload.copyOfRange(2 + ivSize, payload.size))
            try {
                parse(String(plain, Charsets.UTF_8))
            } finally {
                plain.fill(0)
            }
        } catch (error: CancellationException) {
            throw error
        } catch (_: Exception) {
            null
        }
    }

    suspend fun clear() = withContext(Dispatchers.IO) {
        Files.deleteIfExists(file.toPath())
        Files.deleteIfExists(temporary.toPath())
        Unit
    }

    private fun existingKey(): SecretKey? {
        val keyStore = KeyStore.getInstance(KEY_STORE).apply { load(null) }
        return (keyStore.getEntry(KEY_ALIAS, null) as? KeyStore.SecretKeyEntry)?.secretKey
    }

    private fun getOrCreateKey(): SecretKey {
        existingKey()?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEY_STORE)
        generator.init(
            KeyGenParameterSpec.Builder(
                KEY_ALIAS,
                KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT,
            )
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    private fun SyncSessionRecord.toJson(): String = JSONObject().apply {
        put("version", FORMAT_VERSION.toInt())
        put("server", server)
        put("account", account)
        put("databaseId", databaseId)
        put("subject", subject)
        put("token", token)
        put("refreshToken", refreshToken)
        put("expiresAt", expiresAt)
    }.toString()

    private fun parse(text: String): SyncSessionRecord? {
        val json = JSONObject(text)
        val server = json.optString("server")
        val account = json.optString("account")
        val databaseId = json.optString("databaseId")
        val token = json.optString("token")
        if (server.isBlank() || account.isBlank() || databaseId.isBlank() || token.isBlank()) {
            return null
        }
        return SyncSessionRecord(
            server = server,
            account = account,
            databaseId = databaseId,
            subject = json.optString("subject"),
            token = token,
            refreshToken = json.optString("refreshToken"),
            expiresAt = json.optLong("expiresAt", 0L),
        )
    }

    private companion object {
        const val KEY_STORE = "AndroidKeyStore"
        const val KEY_ALIAS = "taskplanner.sync.session.v1"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
        const val TAG_BITS = 128
        const val MIN_IV_SIZE = 12
        const val MIN_TAG_SIZE = 16
        const val FORMAT_VERSION = 1.toByte()
    }
}
