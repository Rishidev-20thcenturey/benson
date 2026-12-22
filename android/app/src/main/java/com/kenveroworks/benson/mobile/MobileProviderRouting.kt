package com.kenveroworks.benson.mobile

import java.net.URL
import java.util.Locale

/** Endpoint routing copied from Benson's provider set, with Android-native request clients. */
internal data class MobileProviderRoute(val url: String, val usesAnthropicMessages: Boolean)

internal object MobileProviderRouting {
    fun resolve(baseUrl: String): MobileProviderRoute {
        val cleanBase = baseUrl.trimEnd('/')
        val host = URL(cleanBase).host.lowercase(Locale.ROOT)
        val anthropic = host == "anthropic.com" || host.endsWith(".anthropic.com")
        val path = when {
            anthropic -> if (cleanBase.endsWith("/v1")) "/messages" else "/v1/messages"
            cleanBase.endsWith("/v1") || cleanBase.endsWith("/openai") -> "/chat/completions"
            else -> "/v1/chat/completions"
        }
        return MobileProviderRoute(cleanBase + path, anthropic)
    }
}
