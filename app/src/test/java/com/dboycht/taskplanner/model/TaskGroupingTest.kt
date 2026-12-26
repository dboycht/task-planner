package com.dboycht.taskplanner.model

import org.junit.Assert.assertEquals
import org.junit.Test
import java.time.ZoneId
import java.time.ZonedDateTime

class TaskGroupingTest {

    private val zone: ZoneId = ZoneId.of("Asia/Shanghai")

    /** 2026-10-24 12:00（周六，本地时区）。 */
    private val now: Long =
        ZonedDateTime.of(2026, 10, 24, 12, 0, 0, 0, zone).toInstant().toEpochMilli()

    private fun millisOf(year: Int, month: Int, day: Int, hour: Int, minute: Int = 0): Long =
        ZonedDateTime.of(year, month, day, hour, minute, 0, 0, zone).toInstant().toEpochMilli()

    private fun task(
        id: Long,
        due: Long? = null,
        start: Long? = null,
        status: TaskStatus = TaskStatus.TODO,
        priority: Int = 50,
        title: String = "T$id",
        completedAt: Long? = null,
        updatedAt: Long = 0L,
    ) = Task(
        id = id, title = title, startTime = start, dueTime = due,
        status = status, priority = priority,
        completedAt = completedAt, updatedAt = updatedAt,
    )

    private fun fixed(g: TaskGroup) = TaskGroupKey.Fixed(g)

    /** 断言任务落在某个固定桶。 */
    private fun assertGroup(expected: TaskGroup, task: Task) =
        assertEquals(fixed(expected), TaskGrouper.groupKeyOf(task, now, zone))

    // ---------- 基础分组 ----------

    @Test
    fun `已完成任务进 DONE 组`() {
        assertGroup(TaskGroup.DONE, task(1, status = TaskStatus.DONE))
    }

    @Test
    fun `截止时间已过且未完成进 OVERDUE 组`() {
        assertGroup(TaskGroup.OVERDUE, task(1, due = millisOf(2026, 10, 23, 18, 0)))
    }

    @Test
    fun `截止时刻恰好等于 now 不算逾期`() {
        assertGroup(TaskGroup.TODAY, task(1, due = now))
    }

    @Test
    fun `截止时间在今天但时刻已过进 OVERDUE 组`() {
        // 今天 09:00 截止、now 为 12:00：逾期判定（due < now）优先于「今天」判定。
        assertGroup(TaskGroup.OVERDUE, task(1, due = millisOf(2026, 10, 24, 9, 0)))
    }

    @Test
    fun `开始与截止都未设置进未定时组`() {
        assertGroup(TaskGroup.NO_DATE, task(1))
        assertEquals("未定时", TaskGroup.NO_DATE.label)
    }

    // ---------- 新增：自然日分桶（今天 / 明天 / 后天 / 一周内 / 15 天内 / 一个月内 / 逐月）----------

    @Test
    fun `今天稍晚的进 TODAY`() {
        assertGroup(TaskGroup.TODAY, task(1, due = millisOf(2026, 10, 24, 23, 59)))
    }

    @Test
    fun `次日的进 TOMORROW（哪怕只差 12 小时）`() {
        assertGroup(TaskGroup.TOMORROW, task(1, due = millisOf(2026, 10, 25, 0, 1)))
        assertGroup(TaskGroup.TOMORROW, task(2, due = millisOf(2026, 10, 25, 23, 59)))
    }

    @Test
    fun `第 3 天进 DAY_AFTER`() {
        assertGroup(TaskGroup.DAY_AFTER, task(1, due = millisOf(2026, 10, 26, 9, 0)))
        assertGroup(TaskGroup.DAY_AFTER, task(2, due = millisOf(2026, 10, 26, 23, 59)))
    }

    @Test
    fun `第 4 到第 7 天进 THIS_WEEK`() {
        assertGroup(TaskGroup.THIS_WEEK, task(1, due = millisOf(2026, 10, 27, 9, 0)))  // 第4天
        // 10 月有 31 天：10-31 = 第 7 天。
        assertGroup(TaskGroup.THIS_WEEK, task(2, due = millisOf(2026, 10, 31, 23, 59)))
    }

    @Test
    fun `第 8 到第 15 天进 WITHIN_15_DAYS`() {
        assertGroup(TaskGroup.WITHIN_15_DAYS, task(1, due = millisOf(2026, 11, 1, 9, 0)))   // 第8天
        assertGroup(TaskGroup.WITHIN_15_DAYS, task(2, due = millisOf(2026, 11, 8, 23, 59))) // 第15天
    }

    @Test
    fun `第 16 到第 30 天进 WITHIN_A_MONTH`() {
        assertGroup(TaskGroup.WITHIN_A_MONTH, task(1, due = millisOf(2026, 11, 9, 9, 0)))    // 第16天
        assertGroup(TaskGroup.WITHIN_A_MONTH, task(2, due = millisOf(2026, 11, 23, 23, 59))) // 第30天
    }

    @Test
    fun `第 31 天起按自然月分桶，标签为 YYYY-MM`() {
        val t = task(1, due = millisOf(2026, 11, 24, 9, 0)) // 第31天
        assertEquals(TaskGroupKey.Month(2026, 11), TaskGrouper.groupKeyOf(t, now, zone))
        assertEquals("2026-11", TaskGrouper.groupKeyOf(t, now, zone).label)

        val far = task(2, due = millisOf(2027, 3, 15, 9, 0))
        assertEquals(TaskGroupKey.Month(2027, 3), TaskGrouper.groupKeyOf(far, now, zone))
        assertEquals("2027-03", TaskGrouper.groupKeyOf(far, now, zone).label)
    }

    @Test
    fun `跨年分桶仍按自然日算`() {
        // now = 2026-12-31 12:00，次日 2027-01-01 应为「明天」而不是逐月桶。
        val decNow = millisOf(2026, 12, 31, 12, 0)
        val next = millisOf(2027, 1, 1, 9, 0)
        assertEquals(
            fixed(TaskGroup.TOMORROW),
            TaskGrouper.groupKeyOf(task(1, due = next), decNow, zone),
        )
    }

    @Test
    fun `跨月时明天优先于月份（10-31 看 11-1 仍是明天）`() {
        val oct31 = millisOf(2026, 10, 31, 12, 0)
        val nov1 = millisOf(2026, 11, 1, 9, 0)
        assertEquals(
            fixed(TaskGroup.TOMORROW),
            TaskGrouper.groupKeyOf(task(1, due = nov1), oct31, zone),
        )
    }

    // ---------- 开始时间参与分桶 ----------

    @Test
    fun `开始时间在今天进 TODAY`() {
        assertGroup(
            TaskGroup.TODAY,
            task(1, start = millisOf(2026, 10, 24, 9, 0), due = millisOf(2026, 10, 26, 9, 0)),
        )
    }

    @Test
    fun `已开始但无截止的进 TODAY`() {
        assertGroup(TaskGroup.TODAY, task(1, start = millisOf(2026, 10, 20, 9, 0), due = null))
    }

    @Test
    fun `开始时间在未来进对应时间桶`() {
        assertGroup(TaskGroup.TOMORROW, task(1, start = millisOf(2026, 10, 25, 9, 0)))
        assertGroup(TaskGroup.WITHIN_15_DAYS, task(2, start = millisOf(2026, 11, 3, 9, 0)))
    }

    @Test
    fun `开始早于今天但截止在明天，按更近的开始算进 TODAY`() {
        // 任务已开始（还没结束）—— 该被看见，归今天。
        assertGroup(
            TaskGroup.TODAY,
            task(1, start = millisOf(2026, 10, 23, 9, 0), due = millisOf(2026, 10, 25, 9, 0)),
        )
    }

    // ---------- 排序 ----------

    @Test
    fun `OVERDUE 组最紧急的在前`() {
        val earlier = task(1, due = millisOf(2026, 10, 20, 18, 0))
        val later = task(2, due = millisOf(2026, 10, 22, 9, 0))
        val grouped = TaskGrouper.groupAndSort(listOf(later, earlier), now, zone)
        assertEquals(listOf(1L, 2L), grouped.getValue(fixed(TaskGroup.OVERDUE)).map { it.id })
    }

    @Test
    fun `TODAY 组同时截止时优先级数值大的在前`() {
        val low = task(1, due = millisOf(2026, 10, 24, 18, 0), priority = 20)
        val high = task(2, due = millisOf(2026, 10, 24, 18, 0), priority = 90)
        val grouped = TaskGrouper.groupAndSort(listOf(low, high), now, zone)
        assertEquals(listOf(2L, 1L), grouped.getValue(fixed(TaskGroup.TODAY)).map { it.id })
    }

    @Test
    fun `TODAY 组先截止的在前`() {
        val evening = task(1, due = millisOf(2026, 10, 24, 20, 0))
        val afternoon = task(2, due = millisOf(2026, 10, 24, 15, 0))
        val grouped = TaskGrouper.groupAndSort(listOf(evening, afternoon), now, zone)
        assertEquals(listOf(2L, 1L), grouped.getValue(fixed(TaskGroup.TODAY)).map { it.id })
    }

    @Test
    fun `NO_DATE 组按优先级数值降序`() {
        val low = task(1, priority = 10)
        val high = task(2, priority = 100)
        val grouped = TaskGrouper.groupAndSort(listOf(low, high), now, zone)
        assertEquals(listOf(2L, 1L), grouped.getValue(fixed(TaskGroup.NO_DATE)).map { it.id })
    }

    @Test
    fun `DONE 组最近完成的在前`() {
        val older = task(1, status = TaskStatus.DONE, completedAt = 100L, updatedAt = 100L)
        val newer = task(2, status = TaskStatus.DONE, completedAt = 200L, updatedAt = 200L)
        val grouped = TaskGrouper.groupAndSort(listOf(older, newer), now, zone)
        assertEquals(listOf(2L, 1L), grouped.getValue(fixed(TaskGroup.DONE)).map { it.id })
    }

    // ---------- 组装：键顺序 ----------

    @Test
    fun `分组键按展示顺序排列：未定时最先，已完成垫底`() {
        val tasks = listOf(
            task(1, due = millisOf(2026, 10, 23, 18, 0)),           // OVERDUE
            task(2, due = millisOf(2026, 10, 24, 18, 0)),           // TODAY
            task(3),                                                 // NO_DATE
            task(4, status = TaskStatus.DONE, completedAt = 1L, updatedAt = 1L), // DONE
        )
        val grouped = TaskGrouper.groupAndSort(tasks, now, zone)
        assertEquals(
            listOf(
                fixed(TaskGroup.NO_DATE),
                fixed(TaskGroup.OVERDUE),
                fixed(TaskGroup.TODAY),
                fixed(TaskGroup.DONE),
            ),
            grouped.keys.toList(),
        )
    }

    @Test
    fun `完整顺序：未定时→逾期→今天→明天→后天→一周内→15天内→一个月内→逐月→已完成`() {
        val tasks = listOf(
            task(1, due = millisOf(2026, 11, 24, 9, 0)),   // 逐月 2026-11（第31天）
            task(2, due = millisOf(2026, 11, 10, 9, 0)),   // WITHIN_A_MONTH（第17天）
            task(3, due = millisOf(2026, 11, 2, 9, 0)),    // WITHIN_15_DAYS（第9天）
            task(4, due = millisOf(2026, 10, 28, 9, 0)),   // THIS_WEEK（第4天）
            task(5, due = millisOf(2026, 10, 26, 9, 0)),   // DAY_AFTER
            task(6, due = millisOf(2026, 10, 25, 9, 0)),   // TOMORROW
            task(7, due = millisOf(2026, 10, 24, 18, 0)),  // TODAY
            task(8, due = millisOf(2026, 10, 20, 18, 0)),  // OVERDUE
            task(9),                                        // NO_DATE
            task(10, status = TaskStatus.DONE, completedAt = 1L, updatedAt = 1L), // DONE
            task(11, due = millisOf(2027, 1, 5, 9, 0)),    // 逐月 2027-01
        )
        val grouped = TaskGrouper.groupAndSort(tasks, now, zone)
        assertEquals(
            listOf(
                fixed(TaskGroup.NO_DATE),
                fixed(TaskGroup.OVERDUE),
                fixed(TaskGroup.TODAY),
                fixed(TaskGroup.TOMORROW),
                fixed(TaskGroup.DAY_AFTER),
                fixed(TaskGroup.THIS_WEEK),
                fixed(TaskGroup.WITHIN_15_DAYS),
                fixed(TaskGroup.WITHIN_A_MONTH),
                TaskGroupKey.Month(2026, 11),
                TaskGroupKey.Month(2027, 1),
                fixed(TaskGroup.DONE),
            ),
            grouped.keys.toList(),
        )
    }

    @Test
    fun `只有一个任务时不渲染空组`() {
        val grouped = TaskGrouper.groupAndSort(listOf(task(1, due = millisOf(2026, 10, 25, 9, 0))), now, zone)
        assertEquals(listOf(fixed(TaskGroup.TOMORROW)), grouped.keys.toList())
    }

    // ---------- 标签 ----------

    @Test
    fun `时间桶标签与用户要求一致`() {
        assertEquals("今天", TaskGroup.TODAY.label)
        assertEquals("明天", TaskGroup.TOMORROW.label)
        assertEquals("后天", TaskGroup.DAY_AFTER.label)
        assertEquals("一周内", TaskGroup.THIS_WEEK.label)
        assertEquals("15 天内", TaskGroup.WITHIN_15_DAYS.label)
        assertEquals("一个月内", TaskGroup.WITHIN_A_MONTH.label)
    }
}
