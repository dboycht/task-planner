package com.dboycht.taskplanner.model

import java.time.Instant
import java.time.LocalDate
import java.time.ZoneId

/**
 * 任务列表分组。**声明顺序即展示顺序**：未定时（最需安排，置顶）→ 已逾期 → 今天 →
 * 明天 → 后天 → 一周内 → 15 天内 → 一个月内 → 逐月（按"YYYY-MM"）→ 已完成项目（垫底）。
 * 只含有任务的组才渲染。
 *
 * 未来任务按**自然日**分桶（不是按小时数），例如：
 * - 明天 = 次年日的 00:00~24:00；后天 = 第 3 天；一周内 = 第 4~7 天；
 * - 15 天内 = 第 8~15 天；一个月内 = 第 16~30 天；
 * - 更远 = 按截止（或开始）所在自然月分桶，标签形如「2027-03」。
 */
enum class TaskGroup(val label: String) {
    NO_DATE("未定时"),
    OVERDUE("已逾期"),
    TODAY("今天"),
    TOMORROW("明天"),
    DAY_AFTER("后天"),
    THIS_WEEK("一周内"),
    WITHIN_15_DAYS("15 天内"),
    WITHIN_A_MONTH("一个月内"),
    DONE("已完成项目");
}

/**
 * 分组结果的键：固定枚举组，或「逐月」组（[Month]）。
 * 用密封接口而不是给枚举加参数，是为了让枚举的 `entries` 顺序保持纯展示语义。
 */
sealed interface TaskGroupKey {
    val label: String

    data class Fixed(val group: TaskGroup) : TaskGroupKey {
        override val label: String get() = group.label
    }

    /** 未来第 31 天及以后：按自然月分桶，标签 = `YYYY-MM`。 */
    data class Month(val year: Int, val month: Int) : TaskGroupKey {
        override val label: String get() = String.format("%04d-%02d", year, month)
        /** 排序用：年 * 12 + 月，天然升降序。 */
        val ordinalKey: Int get() = year * 12 + (month - 1)
    }
}

/** 纯函数分组/排序（JVM 可单测）。 */
object TaskGrouper {

    /** 分组桶的边界（天）。第 1 天 = 今天，所以第 4~7 天 = 一周内，依此类推。 */
    private const val DAYS_THIS_WEEK_END = 7
    private const val DAYS_WITHIN_15_END = 15
    private const val DAYS_WITHIN_A_MONTH_END = 30

    /**
     * 与「今天」相差的自然天数：今天 = 0，次日 = 1，以此类推（过去的为负）。
     * 按**自然日**而非固定 24h 计算，跨月/跨年也正确。
     */
    fun dayOffset(at: Long, now: Long, zone: ZoneId): Long {
        val today = Instant.ofEpochMilli(now).atZone(zone).toLocalDate()
        val target = Instant.ofEpochMilli(at).atZone(zone).toLocalDate()
        return target.toEpochDay() - today.toEpochDay()
    }

    /**
     * 分组规则（按顺序判定）：
     * 1. 已完成 → DONE；
     * 2. 开始与截止都未设置 → NO_DATE（未定时）；
     * 3. 截止已过（due < now，边界相等不算逾期）→ OVERDUE；
     * 4. 否则按「这一天」分桶：今天 / 明天 / 后天 / 一周内 / 15 天内 / 一个月内 / 逐月。
     *
     * 分桶取「开始与截止里**更近**的那个自然日」：任务一旦开始就该被看见，
     * 所以已开始（start 在今天就已计入今天）优先；无截止时只看开始。
     */
    fun groupKeyOf(task: Task, now: Long, zone: ZoneId): TaskGroupKey {
        if (task.status == TaskStatus.DONE) return TaskGroupKey.Fixed(TaskGroup.DONE)
        val due = task.dueTime
        val start = task.startTime
        if (due == null && start == null) return TaskGroupKey.Fixed(TaskGroup.NO_DATE)
        if (due != null && due < now) return TaskGroupKey.Fixed(TaskGroup.OVERDUE)

        // 取更近的那个时间点所在自然日（已开始的任务落在今天及以前 → 今天）。
        val dueOffset = due?.let { dayOffset(it, now, zone) }
        val startOffset = start?.let { dayOffset(it, now, zone) }
        val offset = listOfNotNull(dueOffset, startOffset).min()
        return bucketOf(offset, due ?: start!!, zone)
    }

    /** 按自然日偏移分桶；[fallbackAt] 用于月桶取年月。 */
    private fun bucketOf(offset: Long, fallbackAt: Long, zone: ZoneId): TaskGroupKey {
        // 已开始但没截止的任务（offset 可能 <= 0）→ 今天，交给用户处理。
        if (offset <= 0) return TaskGroupKey.Fixed(TaskGroup.TODAY)
        return when {
            offset == 1L -> TaskGroupKey.Fixed(TaskGroup.TOMORROW)
            offset == 2L -> TaskGroupKey.Fixed(TaskGroup.DAY_AFTER)
            offset <= DAYS_THIS_WEEK_END -> TaskGroupKey.Fixed(TaskGroup.THIS_WEEK)
            offset <= DAYS_WITHIN_15_END -> TaskGroupKey.Fixed(TaskGroup.WITHIN_15_DAYS)
            offset <= DAYS_WITHIN_A_MONTH_END -> TaskGroupKey.Fixed(TaskGroup.WITHIN_A_MONTH)
            else -> {
                val date: LocalDate = Instant.ofEpochMilli(fallbackAt).atZone(zone).toLocalDate()
                TaskGroupKey.Month(date.year, date.monthValue)
            }
        }
    }

    /** 分组 + 组内排序；键顺序 = 固定组声明顺序 → 逐月升序，只含有任务的组。 */
    fun groupAndSort(tasks: List<Task>, now: Long, zone: ZoneId): Map<TaskGroupKey, List<Task>> {
        val grouped = tasks.groupBy { groupKeyOf(it, now, zone) }
        val result = LinkedHashMap<TaskGroupKey, List<Task>>()
        // 固定组按枚举声明顺序（未定时 → 逾期 → 各时间桶 → 已完成）。
        for (g in TaskGroup.entries) {
            val key = TaskGroupKey.Fixed(g)
            grouped[key]?.let { result[key] = sortInGroup(g, it) }
        }
        // 逐月组按年月升序，排在「已完成」之前（月份是未来，本该在完成之前）。
        val months = grouped.keys.filterIsInstance<TaskGroupKey.Month>().sortedBy { it.ordinalKey }
        for (m in months) {
            grouped[m]?.let { result[m] = sortInGroup(null, it) }
        }
        // 已完成永远垫底：重排一遍，把它挪到最后。
        val doneKey = TaskGroupKey.Fixed(TaskGroup.DONE)
        result.remove(doneKey)?.let { result[doneKey] = it }
        return result
    }

    private fun sortInGroup(group: TaskGroup?, list: List<Task>): List<Task> = when (group) {
        // 完成的：最近完成的在前。
        TaskGroup.DONE -> list.sortedWith(
            compareByDescending<Task> { it.completedAt ?: it.updatedAt }
        )
        // 逾期的：最紧急（最早到期）的在前；同级优先级数值大者在前。
        TaskGroup.OVERDUE -> list.sortedWith(
            compareBy<Task> { it.dueTime ?: Long.MAX_VALUE }
                .thenByDescending { it.priority }
                .thenBy { it.title }
        )
        // 其余组（含各时间桶与逐月桶）：先到期的在前（无截止看开始），优先级数值大者在前。
        else -> list.sortedWith(
            compareBy<Task> { it.dueTime ?: it.startTime ?: Long.MAX_VALUE }
                .thenByDescending { it.priority }
                .thenBy { it.title }
        )
    }
}
