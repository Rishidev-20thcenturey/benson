package com.kenveroworks.benson.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class MobileTurnBudgetPolicyTest {
    @Test fun cleanedProgressFlattensAndBoundsText() {
        assertEquals("Opened settings and selected Wi-Fi", MobileTurnBudgetPolicy.cleanedProgress("Opened settings\nand selected Wi-Fi"))
        assertEquals("abc", MobileTurnBudgetPolicy.cleanedProgress("abcdef", 3))
        assertEquals("", MobileTurnBudgetPolicy.cleanedProgress("\n  "))
    }

    @Test fun extensionsRequireDistinctProgressAndNoRepeatedFailures() {
        val progress = listOf("Opened settings", "Selected Wi-Fi", "Read current network")
        assertTrue(MobileTurnBudgetPolicy.shouldExtend(30, 30, progress, 0))
        assertFalse(MobileTurnBudgetPolicy.shouldExtend(29, 30, progress, 0))
        assertFalse(MobileTurnBudgetPolicy.shouldExtend(30, 30, listOf("same", "same", "same"), 0))
        assertFalse(MobileTurnBudgetPolicy.shouldExtend(30, 30, progress, 2))
        assertFalse(MobileTurnBudgetPolicy.shouldExtend(60, 60, progress, 0))
    }

    @Test fun extensionIsTenTurnsAndNeverExceedsHardCap() {
        assertEquals(40, MobileTurnBudgetPolicy.nextLimit(30))
        assertEquals(60, MobileTurnBudgetPolicy.nextLimit(55))
    }
}
