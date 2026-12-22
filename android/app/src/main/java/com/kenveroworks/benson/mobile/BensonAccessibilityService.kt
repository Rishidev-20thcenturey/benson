package com.kenveroworks.benson.mobile

import android.accessibilityservice.AccessibilityService
import android.accessibilityservice.GestureDescription
import android.content.Intent
import android.graphics.Path
import android.graphics.Rect
import android.graphics.RectF
import android.net.Uri
import android.util.DisplayMetrics
import android.view.WindowManager
import android.os.Bundle
import android.view.accessibility.AccessibilityEvent
import android.view.accessibility.AccessibilityNodeInfo
import org.json.JSONArray
import org.json.JSONObject
import java.util.Locale

/** User-enabled foreground UI automation bridge. The user can disable it at any time in Android Settings. */
class BensonAccessibilityService : AccessibilityService() {
    override fun onServiceConnected() {
        super.onServiceConnected()
        active = this
    }

    override fun onAccessibilityEvent(event: AccessibilityEvent?) = Unit
    override fun onInterrupt() = Unit

    override fun onDestroy() {
        if (active === this) active = null
        super.onDestroy()
    }

    fun screenSummary(maxNodes: Int = 180): String {
        val root = rootInActiveWindow ?: return "Accessibility tree unavailable. The screen may be protected or no app window is active."
        val output = JSONArray()
        val pending = ArrayDeque<AccessibilityNodeInfo>()
        pending.add(root)
        while (pending.isNotEmpty() && output.length() < maxNodes) {
            val node = pending.removeFirst()
            val rawText = node.text?.toString()?.trim().orEmpty()
            val rawDesc = node.contentDescription?.toString()?.trim().orEmpty()
            val sensitive = node.isPassword || (node.isEditable && listOf(rawText, rawDesc).any { value ->
                value.contains("password", true) || value.contains("passcode", true) || value.contains("credit card", true) || value.contains("security code", true) || value.contains("cvv", true)
            })
            val text = if (sensitive) "[private field]" else rawText
            val desc = if (sensitive) "[private field]" else rawDesc
            val rect = Rect().also(node::getBoundsInScreen)
            if (node.isVisibleToUser && (text.isNotEmpty() || desc.isNotEmpty() || node.isClickable || node.isEditable || node.isScrollable)) {
                output.put(JSONObject()
                    .put("text", text.take(160))
                    .put("description", desc.take(120))
                    .put("private", sensitive)
                    .put("class", node.className?.toString()?.substringAfterLast('.') ?: "")
                    .put("clickable", node.isClickable)
                    .put("editable", node.isEditable)
                    .put("scrollable", node.isScrollable)
                    .put("bounds", "${rect.left},${rect.top},${rect.right},${rect.bottom}"))
            }
            for (index in 0 until node.childCount) node.getChild(index)?.let(pending::addLast)
        }
        return output.toString().take(14000)
    }

    fun sensitiveBoundsNormalized(): List<RectF> {
        val root = rootInActiveWindow ?: return emptyList()
        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        (getSystemService(WINDOW_SERVICE) as WindowManager).defaultDisplay.getRealMetrics(metrics)
        if (metrics.widthPixels < 1 || metrics.heightPixels < 1) return emptyList()
        val result = mutableListOf<RectF>()
        val stack = ArrayDeque<AccessibilityNodeInfo>()
        stack.add(root)
        while (stack.isNotEmpty() && result.size < 50) {
            val node = stack.removeFirst()
            val hint = listOfNotNull(node.text?.toString(), node.contentDescription?.toString()).joinToString(" ")
            val sensitive = node.isPassword || (node.isEditable && listOf("password", "passcode", "credit card", "security code", "cvv", "secret")
                .any { hint.contains(it, true) })
            if (node.isVisibleToUser && sensitive) {
                val bounds = Rect().also(node::getBoundsInScreen)
                if (bounds.width() > 0 && bounds.height() > 0) {
                    result.add(RectF(
                        (bounds.left.toFloat() / metrics.widthPixels).coerceIn(0f, 1f),
                        (bounds.top.toFloat() / metrics.heightPixels).coerceIn(0f, 1f),
                        (bounds.right.toFloat() / metrics.widthPixels).coerceIn(0f, 1f),
                        (bounds.bottom.toFloat() / metrics.heightPixels).coerceIn(0f, 1f)
                    ))
                }
            }
            for (index in 0 until node.childCount) node.getChild(index)?.let(stack::addLast)
        }
        return result
    }

    fun isPrivacyProtectedForeground(): Boolean {
        val packageName = rootInActiveWindow?.packageName?.toString()?.lowercase(Locale.ROOT) ?: return false
        return listOf("1password", "bitwarden", "keepass", "lastpass", "dashlane", "protonpass", "authy", "yubico", "samsung.pass", "google.android.apps.authenticator", "wallet")
            .any { packageName.contains(it) }
    }

    fun tapLabel(query: String): Boolean {
        val root = rootInActiveWindow ?: return false
        val q = query.trim().lowercase(Locale.ROOT)
        if (q.isEmpty()) return false
        val stack = ArrayDeque<AccessibilityNodeInfo>()
        stack.add(root)
        while (stack.isNotEmpty()) {
            val node = stack.removeLast()
            val searchable = listOfNotNull(node.text?.toString(), node.contentDescription?.toString())
                .joinToString(" ").lowercase(Locale.ROOT)
            if (node.isVisibleToUser && searchable.contains(q)) {
                var candidate: AccessibilityNodeInfo? = node
                repeat(5) {
                    val current = candidate ?: return@repeat
                    if (current.isClickable && current.performAction(AccessibilityNodeInfo.ACTION_CLICK)) return true
                    candidate = current.parent
                }
            }
            for (index in node.childCount - 1 downTo 0) node.getChild(index)?.let(stack::addLast)
        }
        return false
    }

    fun tapPoint(x: Float, y: Float): Boolean {
        val path = Path().apply { moveTo(x, y) }
        val gesture = GestureDescription.Builder().addStroke(GestureDescription.StrokeDescription(path, 0, 90)).build()
        return dispatchGesture(gesture, null, null)
    }

    fun tapNormalized(x: Float, y: Float): Boolean {
        val metrics = DisplayMetrics()
        @Suppress("DEPRECATION")
        (getSystemService(WINDOW_SERVICE) as WindowManager).defaultDisplay.getRealMetrics(metrics)
        return tapPoint(x.coerceIn(0f, 1000f) / 1000f * metrics.widthPixels,
            y.coerceIn(0f, 1000f) / 1000f * metrics.heightPixels)
    }

    fun swipe(x1: Float, y1: Float, x2: Float, y2: Float): Boolean {
        val path = Path().apply { moveTo(x1, y1); lineTo(x2, y2) }
        val gesture = GestureDescription.Builder().addStroke(GestureDescription.StrokeDescription(path, 0, 400)).build()
        return dispatchGesture(gesture, null, null)
    }

    fun typeText(value: String): Boolean {
        val root = rootInActiveWindow ?: return false
        val focused = root.findFocus(AccessibilityNodeInfo.FOCUS_INPUT)
        val target = focused?.takeIf { it.isEditable && !it.isPassword } ?: findEditable(root) ?: return false
        val args = Bundle().apply { putCharSequence(AccessibilityNodeInfo.ACTION_ARGUMENT_SET_TEXT_CHARSEQUENCE, value) }
        return target.performAction(AccessibilityNodeInfo.ACTION_SET_TEXT, args)
    }

    private fun findEditable(root: AccessibilityNodeInfo): AccessibilityNodeInfo? {
        val stack = ArrayDeque<AccessibilityNodeInfo>()
        stack.add(root)
        while (stack.isNotEmpty()) {
            val node = stack.removeFirst()
            if (node.isVisibleToUser && node.isEditable && node.isEnabled && !node.isPassword) return node
            for (index in 0 until node.childCount) node.getChild(index)?.let(stack::addLast)
        }
        return null
    }

    fun scroll(direction: String): Boolean {
        val root = rootInActiveWindow ?: return false
        val forward = direction.lowercase(Locale.ROOT) !in setOf("up", "left", "back")
        val stack = ArrayDeque<AccessibilityNodeInfo>()
        stack.add(root)
        while (stack.isNotEmpty()) {
            val node = stack.removeFirst()
            if (node.isVisibleToUser && node.isScrollable) {
                if (node.performAction(if (forward) AccessibilityNodeInfo.ACTION_SCROLL_FORWARD else AccessibilityNodeInfo.ACTION_SCROLL_BACKWARD)) return true
            }
            for (index in 0 until node.childCount) node.getChild(index)?.let(stack::addLast)
        }
        return false
    }

    fun globalAction(action: String): Boolean = when (action.lowercase(Locale.ROOT)) {
        "back" -> performGlobalAction(GLOBAL_ACTION_BACK)
        "home" -> performGlobalAction(GLOBAL_ACTION_HOME)
        "recents", "overview" -> performGlobalAction(GLOBAL_ACTION_RECENTS)
        "notifications" -> performGlobalAction(GLOBAL_ACTION_NOTIFICATIONS)
        "quick_settings" -> performGlobalAction(GLOBAL_ACTION_QUICK_SETTINGS)
        else -> false
    }

    fun openApp(appNameOrPackage: String): Boolean {
        val needle = appNameOrPackage.trim().lowercase(Locale.ROOT)
        if (needle.isEmpty()) return false
        val pm = packageManager
        val packages = pm.getInstalledApplications(0)
        val app = packages.firstOrNull {
            it.packageName.equals(needle, true) || pm.getApplicationLabel(it).toString().equals(needle, true)
        } ?: packages.firstOrNull {
            pm.getApplicationLabel(it).toString().contains(needle, true)
        } ?: return false
        val launch = pm.getLaunchIntentForPackage(app.packageName) ?: return false
        launch.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        startActivity(launch)
        return true
    }

    fun openHttpsUrl(raw: String): Boolean {
        val uri = runCatching { Uri.parse(raw) }.getOrNull() ?: return false
        if (uri.scheme != "https" || uri.host.isNullOrBlank() || uri.userInfo != null) return false
        return runCatching {
            startActivity(Intent(Intent.ACTION_VIEW, uri).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
            true
        }.getOrDefault(false)
    }

    companion object {
        @Volatile private var active: BensonAccessibilityService? = null
        fun current(): BensonAccessibilityService? = active
        fun isEnabled(context: android.content.Context): Boolean {
            val enabled = android.provider.Settings.Secure.getString(context.contentResolver, android.provider.Settings.Secure.ENABLED_ACCESSIBILITY_SERVICES).orEmpty()
            val expected = android.content.ComponentName(context, BensonAccessibilityService::class.java).flattenToString()
            return enabled.split(':').any { it.equals(expected, true) }
        }
    }
}
