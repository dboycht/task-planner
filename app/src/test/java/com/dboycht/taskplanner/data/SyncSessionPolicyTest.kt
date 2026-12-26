package com.dboycht.taskplanner.data

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class SyncSessionPolicyTest {
    @Test
    fun refreshWindowIncludesExactlySixtySeconds() {
        val now = 1_000L
        assertFalse(shouldRefreshAccessToken(now + 61, now))
        assertTrue(shouldRefreshAccessToken(now + 60, now))
        assertTrue(shouldRefreshAccessToken(now - 1, now))
    }

    @Test
    fun legacyCredentialWithoutRefreshTokenIsNeverProactivelyRefreshed() {
        val now = 1_000L
        assertFalse(shouldAttemptRefresh("", now + 10, now))
        assertTrue(shouldAttemptRefresh("refresh", now + 10, now))
        assertFalse(shouldAttemptRefresh("refresh", now + 61, now))
    }

    @Test
    fun refreshMustKeepDatabaseAndSubject() {
        assertTrue(refreshScopeMatches("user-1", "db-1", "user-1", "db-1"))
        assertFalse(refreshScopeMatches("user-1", "db-1", "user-2", "db-1"))
        assertFalse(refreshScopeMatches("user-1", "db-1", "user-1", "db-2"))
        assertTrue(refreshScopeMatches("", "db-1", "user-1", "db-1"))
    }
}
