package com.kenveroworks.benson.mobile

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class MobileProviderRoutingTest {
    @Test fun geminiOpenAiCompatibilityPathDoesNotAddAnExtraV1() {
        val route = MobileProviderRouting.resolve("https://generativelanguage.googleapis.com/v1beta/openai/")
        assertEquals("https://generativelanguage.googleapis.com/v1beta/openai/chat/completions", route.url)
        assertFalse(route.usesAnthropicMessages)
    }

    @Test fun openAiCompatibleV1Path() {
        assertEquals("https://openrouter.ai/api/v1/chat/completions", MobileProviderRouting.resolve("https://openrouter.ai/api/v1").url)
    }

    @Test fun anthropicMessagesEndpointIsSelectedFromProviderHost() {
        val route = MobileProviderRouting.resolve("https://api.anthropic.com/v1/")
        assertEquals("https://api.anthropic.com/v1/messages", route.url)
        assertTrue(route.usesAnthropicMessages)
    }
}
