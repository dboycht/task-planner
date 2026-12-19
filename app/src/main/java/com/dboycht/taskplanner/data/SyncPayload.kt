package com.dboycht.taskplanner.data

import com.dboycht.taskplanner.model.ReminderAnchor
import com.dboycht.taskplanner.model.ReminderPoint
import com.dboycht.taskplanner.model.ReminderPolicy
import com.dboycht.taskplanner.model.TaskStatus
import org.json.JSONArray
import org.json.JSONObject
import java.util.UUID

internal fun TaskEntity.request(base: Long, deleting: Boolean): String = JSONObject().apply {
    put("operationId", UUID.randomUUID().toString())
    put("baseVersion", base)
    if (!deleting) put("patch", payload())
}.toString()

private fun TaskEntity.payload() = JSONObject().apply {
    val task = toDomain()
    put("title", task.title)
    put("description", task.description)
    put("startTime", task.startTime ?: JSONObject.NULL)
    put("dueTime", task.dueTime ?: JSONObject.NULL)
    put("priority", task.priority)
    put("status", task.status.name)
    put("tags", JSONArray(task.tags))
    put("reminderPolicy", JSONArray(task.reminderPolicy.points.map {
        JSONObject().put("anchor", it.anchor.name).put("offsetMinutes", it.offsetMinutes)
    }))
    put("recurRule", recurRule?.takeIf { it.isNotEmpty() } ?: JSONObject.NULL)
    put("recurGroup", recurGroup ?: JSONObject.NULL)
    put("timeZone", timeZone ?: JSONObject.NULL)
    put("completedAt", completedAt ?: JSONObject.NULL)
}

internal fun JSONObject.entity(scope: String, previous: TaskEntity?): TaskEntity {
    val points = optJSONArray("reminderPolicy") ?: JSONArray()
    val tags = optJSONArray("tags") ?: JSONArray()
    return TaskEntity(
        id = previous?.id ?: 0,
        title = getString("title"), description = optString("description"),
        startTime = nullableLong("startTime"), dueTime = nullableLong("dueTime"),
        priority = getInt("priority"), status = TaskStatus.valueOf(getString("status")).ordinal,
        tags = (0 until tags.length()).joinToString(",") { tags.getString(it) },
        reminderPolicy = ReminderPolicy((0 until points.length()).map {
            val point = points.getJSONObject(it)
            ReminderPoint(ReminderAnchor.valueOf(point.getString("anchor")), point.getInt("offsetMinutes"))
        }).encode(),
        recurRule = nullableString("recurRule"), recurGroup = nullableString("recurGroup"),
        calendarEventId = previous?.calendarEventId,
        createdAt = previous?.createdAt ?: getLong("createdAt"),
        updatedAt = getLong("updatedAt"), completedAt = nullableLong("completedAt"),
        syncScope = scope, cloudId = getString("id"), cloudVersion = getLong("version"),
        timeZone = nullableString("timeZone"),
    )
}

private fun JSONObject.nullableLong(key: String) = if (isNull(key)) null else getLong(key)
private fun JSONObject.nullableString(key: String) = if (isNull(key)) null else getString(key)
