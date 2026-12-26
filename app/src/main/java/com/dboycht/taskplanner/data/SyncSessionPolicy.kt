package com.dboycht.taskplanner.data

internal const val REFRESH_AHEAD_SECONDS = 60L

internal fun shouldRefreshAccessToken(expiresAtSeconds: Long, nowSeconds: Long): Boolean =
    expiresAtSeconds <= nowSeconds + REFRESH_AHEAD_SECONDS

internal fun shouldAttemptRefresh(
    refreshToken: String,
    expiresAtSeconds: Long,
    nowSeconds: Long,
): Boolean = refreshToken.isNotEmpty() && shouldRefreshAccessToken(expiresAtSeconds, nowSeconds)

internal fun refreshScopeMatches(
    previousSubject: String,
    previousDatabaseId: String,
    newSubject: String,
    newDatabaseId: String,
): Boolean =
    (previousSubject.isEmpty() || previousSubject == newSubject) &&
        previousDatabaseId == newDatabaseId
