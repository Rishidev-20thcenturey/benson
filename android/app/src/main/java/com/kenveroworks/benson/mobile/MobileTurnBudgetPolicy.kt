package com.kenveroworks.benson.mobile

/**
 * Android port of Benson.Core.Brain.TurnBudgetPolicy. A task starts with the desktop default
 * turn budget, earns ten-turn extensions only for distinct, continuing progress, and never
 * exceeds the shared hard cap. Repeated failed turns are treated as a stall, not progress.
 */
internal object MobileTurnBudgetPolicy {
    const val BASE_TURNS = 30
    const val EXTENSION_TURNS = 10
    const val HARD_CAP_TURNS = 60
    const val PROGRESS_WINDOW = 6
    const val MIN_DISTINCT_PROGRESS = 3

    fun cleanedProgress(raw: String?, maxLength: Int = 160): String {
        if (raw.isNullOrBlank() || maxLength <= 0) return ""
        val flat = raw.split('\r', '\n').filter { it.isNotBlank() }.joinToString(" ").trim()
        return flat.take(maxLength)
    }

    fun nextLimit(current: Int): Int = minOf(HARD_CAP_TURNS, maxOf(BASE_TURNS, current) + EXTENSION_TURNS)

    fun shouldExtend(
        completedTurns: Int,
        currentLimit: Int,
        progressNotes: List<String>,
        consecutiveFailedTurns: Int
    ): Boolean {
        if (completedTurns < currentLimit || currentLimit >= HARD_CAP_TURNS || consecutiveFailedTurns >= 2 || progressNotes.isEmpty()) return false
        return progressNotes.takeLast(PROGRESS_WINDOW)
            .map { it.trim().lowercase().split(Regex("\\s+")).filter(String::isNotBlank).joinToString(" ") }
            .filter(String::isNotBlank)
            .distinct()
            .size >= MIN_DISTINCT_PROGRESS
    }

    fun limitReply(turns: Int, lastProgress: String?): String {
        val checkpoint = cleanedProgress(lastProgress)
        return buildString {
            append("I reached Benson's safe task limit after ")
            append(turns)
            append(" steps. Say “continue” and I’ll resume from the current screen.")
            if (checkpoint.isNotEmpty()) append(" Last checkpoint: ").append(checkpoint)
        }
    }
}
