using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Benson.Core.MCP;
using Benson.Core.Models;
using Benson.Core.Networking;
using NUnit.Framework;

namespace Benson.Tests;

[TestFixture]
public sealed class AgentCoreResilienceTests
{
    private enum ScriptedOutcomeKind { Fail, Succeed, EmitActionThenFail, EmitIgnoreThenFail }

    private sealed record ScriptedOutcome(ScriptedOutcomeKind Kind, Exception? Error = null, string Model = "ok", bool IgnoreValue = false);

    private sealed class ScriptedLlmClient(IEnumerable<ScriptedOutcome> outcomes) : IJarvisLLMClient
    {
        private readonly Queue<ScriptedOutcome> _queue = new(outcomes);
        public int CallCount { get; private set; }
        public LLMRequestPayload? LastPayload { get; private set; }

        public void PrewarmConnection(string? customBaseUrl = null) { }

        public Task<LLMResponseResult> ExecutePlanAsync(LLMRequestPayload payload, CancellationToken ct = default)
        {
            CallCount++;
            LastPayload = payload;
            var next = _queue.Count > 0 ? _queue.Dequeue() : new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "exhausted");
            if (next.Kind != ScriptedOutcomeKind.Succeed)
                throw next.Error!;
            return Task.FromResult(new LLMResponseResult(new ModelPlanResponse(), 1, next.Model, new LLMTokenUsage()));
        }

        public Task<LLMResponseResult> ExecutePlanStreamingAsync(
            LLMRequestPayload payload,
            Action<ActionStep> onActionReady,
            CancellationToken ct = default) =>
            ExecutePlanStreamingAsync(payload, onActionReady, null, null, ct);

        public Task<LLMResponseResult> ExecutePlanStreamingAsync(
            LLMRequestPayload payload,
            Action<ActionStep> onActionReady,
            Action<string>? onSayDelta,
            CancellationToken ct = default) =>
            ExecutePlanStreamingAsync(payload, onActionReady, onSayDelta, null, ct);

        public Task<LLMResponseResult> ExecutePlanStreamingAsync(
            LLMRequestPayload payload,
            Action<ActionStep> onActionReady,
            Action<string>? onSayDelta,
            Action<bool>? onIgnoreKnown,
            CancellationToken ct = default)
        {
            CallCount++;
            LastPayload = payload;
            var next = _queue.Count > 0 ? _queue.Dequeue() : new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "exhausted");
            switch (next.Kind)
            {
                case ScriptedOutcomeKind.Fail:
                    throw next.Error!;
                case ScriptedOutcomeKind.EmitActionThenFail:
                    onActionReady(new ActionStep { Op = "click", X = 1, Y = 1 });
                    throw next.Error!;
                case ScriptedOutcomeKind.EmitIgnoreThenFail:
                    onIgnoreKnown?.Invoke(next.IgnoreValue);
                    throw next.Error!;
                default:
                    onIgnoreKnown?.Invoke(next.IgnoreValue);
                    return Task.FromResult(new LLMResponseResult(new ModelPlanResponse(), 1, next.Model, new LLMTokenUsage()));
            }
        }
    }

    private sealed class SequenceHttpHandler(params Func<HttpRequestMessage, string, HttpResponseMessage>[] steps) : HttpMessageHandler
    {
        private int _index;
        public List<string> RequestBodies { get; } = [];
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string body = request.Content is not null
                ? await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false)
                : string.Empty;
            RequestBodies.Add(body);
            Requests.Add(request);
            int idx = Math.Min(_index++, steps.Length - 1);
            return steps[idx](request, body);
        }
    }

    private static readonly LLMClientException Overloaded =
        LLMClientException.HttpError(529, """{"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}""");
    private static readonly LLMClientException RateLimited =
        LLMClientException.HttpError(429, """{"type":"error","error":{"type":"rate_limit_error","message":"Slow down"}}""");
    private static readonly LLMClientException BadKey =
        LLMClientException.HttpError(401, """{"type":"error","error":{"type":"authentication_error","message":"invalid x-api-key"}}""");

    private static LLMRequestPayload SamplePayload(string modelId = "claude-haiku-5-5", string? customBaseUrl = null) =>
        new(
            SystemPrompt: "sys",
            Messages: [new ConversationMessage(ConversationRole.User, "USER COMMAND: open notes")],
            ModelId: modelId,
            ApiKey: "primary-key",
            Tier: ModelTier.Vision,
            ReasoningEffort: ReasoningEffortLevel.Lowest,
            CustomBaseUrl: customBaseUrl);

    [SetUp]
    public void SetUp()
    {
        ResilientLlmClient.ResetOverloadMemory();
        AnthropicClient.ResetRuntimeFlagsForTesting();
    }

    [Test]
    public void RetryAfterAndHeaderParsing()
    {
        Assert.That(LlmRetryPolicy.ParseRetryAfter("3"), Is.EqualTo(3.0));
        Assert.That(LlmRetryPolicy.ParseRetryAfter(" 1.5 "), Is.EqualTo(1.5));
        Assert.That(LlmRetryPolicy.ParseRetryAfter("-2"), Is.Null);
        Assert.That(LlmRetryPolicy.ParseRetryAfter(""), Is.Null);
        Assert.That(LlmRetryPolicy.ParseRetryAfter(null), Is.Null);
        Assert.That(LlmRetryPolicy.ParseRetryAfter("soon"), Is.Null);
        Assert.That(LlmRetryPolicy.ParseRetryAfter("Wed, 21 Oct 2015 07:28:00 GMT"), Is.EqualTo(0.0));

        var hint = LlmRetryHint.FromHeaders(new Dictionary<string, string>
        {
            ["Retry-After"] = "4",
            ["X-Should-Retry"] = "false",
            ["content-type"] = "application/json"
        });
        Assert.That(hint.RetryAfterSeconds, Is.EqualTo(4.0));
        Assert.That(hint.ShouldRetry, Is.False);
        Assert.That(LlmRetryHint.FromHeaders(new Dictionary<string, string> { ["content-type"] = "text/plain" }).IsEmpty, Is.True);
        Assert.That(LlmRetryHint.FromHeaders(new Dictionary<string, string> { ["retry-after-ms"] = "250" }).RetryAfterSeconds, Is.EqualTo(0.25));
    }

    [Test]
    public void TransientClassificationAndRetryDecisions()
    {
        foreach (int status in new[] { 408, 409, 429, 500, 502, 503, 529 })
            Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.HttpError(status, "{}")), Is.True, $"status {status}");

        foreach (int status in new[] { 400, 401, 402, 403, 404, 413 })
            Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.HttpError(status, "{}")), Is.False, $"status {status}");

        var spendCap = LLMClientException.HttpError(429, """{"error":{"type":"rate_limit_error","details":{"error_code":"enforced_spend_limit_reached"}}}""");
        Assert.That(LlmRetryPolicy.IsTransient(spendCap), Is.False);
        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.HttpError(429, """{"error":{"code":"insufficient_quota"}}""")), Is.False);

        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.HttpError(500, "{}"), new LlmRetryHint(ShouldRetry: false)), Is.False);
        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.HttpError(400, "{}"), new LlmRetryHint(ShouldRetry: true)), Is.True);

        Assert.That(LlmRetryPolicy.IsTransient(new HttpRequestException("lost")), Is.True);
        Assert.That(LlmRetryPolicy.IsTransient(new TimeoutException("timed out")), Is.True);
        Assert.That(LlmRetryPolicy.IsTransient(new OperationCanceledException()), Is.False);
        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.ServerStreamError("overloaded_error", "")), Is.True);
        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.ServerStreamError("invalid_request_error", "")), Is.False);
        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.Refusal("no")), Is.False);
        Assert.That(LlmRetryPolicy.IsTransient(LLMClientException.MissingApiKey()), Is.False);

        Assert.That(LlmRetryPolicy.Decide(Overloaded, 0, null, emittedOutput: false, jitter: 0.5), Is.EqualTo(LlmRetryDecision.Retry(0.5)));
        Assert.That(LlmRetryPolicy.Decide(Overloaded, 1, null, emittedOutput: false, jitter: 0.5), Is.EqualTo(LlmRetryDecision.Retry(1.0)));
        Assert.That(LlmRetryPolicy.Decide(Overloaded, 2, null, emittedOutput: false), Is.EqualTo(LlmRetryDecision.Fail));
        Assert.That(LlmRetryPolicy.Decide(Overloaded, 0, null, emittedOutput: true), Is.EqualTo(LlmRetryDecision.Fail));
        Assert.That(LlmRetryPolicy.Decide(RateLimited, 0, new LlmRetryHint(RetryAfterSeconds: 3), emittedOutput: false), Is.EqualTo(LlmRetryDecision.Retry(3.0)));
        Assert.That(LlmRetryPolicy.Decide(RateLimited, 0, new LlmRetryHint(RetryAfterSeconds: 45), emittedOutput: false), Is.EqualTo(LlmRetryDecision.Fail));
        Assert.That(LlmRetryPolicy.Decide(BadKey, 0, null, emittedOutput: false), Is.EqualTo(LlmRetryDecision.Fail));
    }

    [Test]
    public async Task StreamingRetryBarrierCoversActionsAndOpenMicIgnoreGate()
    {
        var sleeps = new List<double>();
        var request = SamplePayload();

        // Fails before onIgnoreKnown fires -> retries cleanly and delivers onIgnoreKnown once on attempt 2.
        var retryBeforeIgnore = new ScriptedLlmClient([
            new ScriptedOutcome(ScriptedOutcomeKind.Fail, Overloaded),
            new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "ok", IgnoreValue: false)
        ]);
        var ignoreCalls = new List<bool>();
        var res = await LlmRetryPolicy.RunStreamingAsync(
            onActionReady: _ => { },
            onSayDelta: null,
            onIgnoreKnown: f => ignoreCalls.Add(f),
            attempt: (onA, onS, onI) => retryBeforeIgnore.ExecutePlanStreamingAsync(request, onA, onS, onI),
            sleeper: (s, _) => { sleeps.Add(s); return Task.CompletedTask; });
        Assert.That(res.ModelUsed, Is.EqualTo("ok"));
        Assert.That(retryBeforeIgnore.CallCount, Is.EqualTo(2));
        Assert.That(ignoreCalls, Is.EqualTo(new[] { false }));
        Assert.That(sleeps.Count, Is.EqualTo(1));

        // Once onIgnoreKnown fires on attempt 1, attempt 2 must NEVER run against the already-settled gate.
        var emitIgnoreThenFail = new ScriptedLlmClient([
            new ScriptedOutcome(ScriptedOutcomeKind.EmitIgnoreThenFail, Overloaded, IgnoreValue: false),
            new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "never")
        ]);
        int ignoreCount = 0;
        Assert.ThrowsAsync<LLMClientException>(async () =>
            await LlmRetryPolicy.RunStreamingAsync(
                onActionReady: _ => { },
                onSayDelta: null,
                onIgnoreKnown: _ => ignoreCount++,
                attempt: (onA, onS, onI) => emitIgnoreThenFail.ExecutePlanStreamingAsync(request, onA, onS, onI),
                sleeper: (_, _) => Task.CompletedTask));
        Assert.That(emitIgnoreThenFail.CallCount, Is.EqualTo(1));
        Assert.That(ignoreCount, Is.EqualTo(1));

        // Once an action emits, never retry either.
        var emitActionThenFail = new ScriptedLlmClient([
            new ScriptedOutcome(ScriptedOutcomeKind.EmitActionThenFail, new HttpRequestException("drop")),
            new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "never")
        ]);
        Assert.ThrowsAsync<HttpRequestException>(async () =>
            await LlmRetryPolicy.RunStreamingAsync(
                onActionReady: _ => { },
                onSayDelta: null,
                attempt: (onA, onS) => emitActionThenFail.ExecutePlanStreamingAsync(request, onA, onS),
                sleeper: (_, _) => Task.CompletedTask));
        Assert.That(emitActionThenFail.CallCount, Is.EqualTo(1));
    }

    [Test]
    public async Task ResilientClientFailsOverOnOverloadAndHonorsCooldown()
    {
        var primary = new ScriptedLlmClient([
            new ScriptedOutcome(ScriptedOutcomeKind.Fail, Overloaded),
            new ScriptedOutcome(ScriptedOutcomeKind.Fail, Overloaded),
            new ScriptedOutcome(ScriptedOutcomeKind.Fail, Overloaded)
        ]);
        var backup = new ScriptedLlmClient([
            new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "backup-1"),
            new ScriptedOutcome(ScriptedOutcomeKind.Succeed, Model: "backup-2")
        ]);
        var target = new LlmFallbackTarget("OpenAI", backup, "backup-key", null, "gpt-6-luna", "gpt-6-luna", "gpt-6-luna");
        var client = new ResilientLlmClient(primary, "Anthropic", target, sleeper: (_, _) => Task.CompletedTask);

        var first = await client.ExecutePlanStreamingAsync(SamplePayload(), _ => { });
        Assert.That(first.ModelUsed, Is.EqualTo("backup-1"));
        Assert.That(primary.CallCount, Is.EqualTo(3));
        Assert.That(backup.LastPayload?.ApiKey, Is.EqualTo("backup-key"));
        Assert.That(backup.LastPayload?.ModelId, Is.EqualTo("gpt-6-luna"));

        var second = await client.ExecutePlanStreamingAsync(SamplePayload(), _ => { });
        Assert.That(second.ModelUsed, Is.EqualTo("backup-2"));
        Assert.That(primary.CallCount, Is.EqualTo(3));
    }

    [Test]
    public async Task ServerStreamErrorsRetryAcrossOpenAIAnthropicAndCustomClients()
    {
        // 1. OpenAI response.failed -> ServerStreamError -> retried and succeeds on attempt 2 + Retry-After recorded
        var openAiHandler = new SequenceHttpHandler(
            (_, _) =>
            {
                var resp = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"server_error\",\"message\":\"Temporary failure\"}}}\n\n",
                        Encoding.UTF8,
                        "text/event-stream")
                };
                resp.Headers.TryAddWithoutValidation("Retry-After", "2");
                return resp;
            },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"response.function_call_arguments.delta\",\"item_id\":\"fc_1\",\"delta\":\"{\\\"ignore\\\":false,\\\"actions\\\":[],\\\"done\\\":true,\\\"say\\\":\\\"Done\\\"}\"}\n\n" +
                    "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            });
        using var openAiHttp = new HttpClient(openAiHandler);
        var openAiClient = new OpenAIClient(openAiHttp);
        var openAiSleeps = new List<double>();
        var openAiIgnore = new List<bool>();
        var openAiRes = await LlmRetryPolicy.RunStreamingAsync(
            _ => { },
            null,
            f => openAiIgnore.Add(f),
            (onA, onS, onI) => openAiClient.ExecutePlanStreamingAsync(SamplePayload("gpt-6-luna"), onA, onS, onI),
            sleeper: (s, _) => { openAiSleeps.Add(s); return Task.CompletedTask; });
        Assert.That(openAiRes.Plan.Say, Is.EqualTo("Done"));
        Assert.That(openAiSleeps, Is.EqualTo(new[] { 2.0 }));
        Assert.That(openAiIgnore, Is.EqualTo(new[] { false }));

        // 2. CustomOpenAI stream error -> ServerStreamError -> retried and succeeds on attempt 2
        var customHandler = new SequenceHttpHandler(
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"error\":{\"code\":503,\"message\":\"Provider overloaded\"}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"arguments\":\"{\\\"ignore\\\":false,\\\"actions\\\":[],\\\"done\\\":true,\\\"say\\\":\\\"Custom ok\\\"}\"}}]}}]}\n\n" +
                    "data: [DONE]\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            });
        using var customHttp = new HttpClient(customHandler);
        var customClient = new CustomOpenAIClient(customHttp);
        var customSleeps = new List<double>();
        var customRes = await LlmRetryPolicy.RunStreamingAsync(
            _ => { },
            null,
            (onA, onS) => customClient.ExecutePlanStreamingAsync(SamplePayload("openai/gpt-5", OpenRouterCatalog.BaseUrl), onA, onS),
            sleeper: (s, _) => { customSleeps.Add(s); return Task.CompletedTask; });
        Assert.That(customRes.Plan.Say, Is.EqualTo("Custom ok"));
        Assert.That(customSleeps.Count, Is.EqualTo(1));

        // 3. Anthropic SSE error event -> ServerStreamError -> retried and succeeds on attempt 2
        var anthropicHandler = new SequenceHttpHandler(
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"error\",\"error\":{\"type\":\"overloaded_error\",\"message\":\"Overloaded\"}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "data: {\"type\":\"content_block_start\",\"index\":0,\"content_block\":{\"type\":\"tool_use\",\"name\":\"execute_batch\"}}\n\n" +
                    "data: {\"type\":\"content_block_delta\",\"index\":0,\"delta\":{\"type\":\"input_json_delta\",\"partial_json\":\"{\\\"ignore\\\":false,\\\"actions\\\":[],\\\"done\\\":true,\\\"say\\\":\\\"Claude ok\\\"}\"}}\n\n",
                    Encoding.UTF8,
                    "text/event-stream")
            });
        using var anthropicHttp = new HttpClient(anthropicHandler);
        var anthropicClient = new AnthropicClient(anthropicHttp);
        var anthropicSleeps = new List<double>();
        var anthropicRes = await LlmRetryPolicy.RunStreamingAsync(
            _ => { },
            null,
            (onA, onS) => anthropicClient.ExecutePlanStreamingAsync(SamplePayload("claude-haiku-5-5"), onA, onS),
            sleeper: (s, _) => { anthropicSleeps.Add(s); return Task.CompletedTask; });
        Assert.That(anthropicRes.Plan.Say, Is.EqualTo("Claude ok"));
        Assert.That(anthropicSleeps.Count, Is.EqualTo(1));
    }

    [Test]
    public void RefusalMappingOnAnthropicAndOpenAI()
    {
        const string antRefusal = """{"role":"assistant","content":[{"type":"text","text":"Nope"}],"stop_reason":"refusal","stop_details":{"type":"refusal","category":"cyber","explanation":"Declined for safety."}}""";
        var antEx = Assert.Throws<LLMClientException>(() => AnthropicClient.ParseMessagesResponse(antRefusal, "claude-haiku-5-5"));
        Assert.That(antEx!.Kind, Is.EqualTo(LLMClientErrorKind.Refusal));
        Assert.That(antEx.Detail, Does.Contain("Declined for safety."));

        var shown = LlmErrorClassifier.Present(antEx, "Anthropic");
        Assert.That(shown.Kind, Is.EqualTo(LlmErrorKind.Refusal));
        Assert.That(shown.Action, Is.Null);
        Assert.That(shown.Message, Does.StartWith("Anthropic declined this request."));

        var jsonEx = new JsonException("Unexpected token");
        Assert.That(LlmErrorClassifier.KindOf(jsonEx), Is.EqualTo(LlmErrorKind.InvalidOutput));
        var jsonShown = LlmErrorClassifier.Present(jsonEx, "Anthropic", actionsAlreadyRan: true);
        Assert.That(jsonShown.Message, Is.EqualTo("The model sent a reply Benson could not read. Try again."));
        Assert.That(jsonShown.ActionLabel, Is.EqualTo("Continue"));

        const string oaiRefusal = """{"output":[{"type":"message","content":[{"type":"refusal","refusal":"Cannot assist with that."}]}]}""";
        var oaiEx = Assert.Throws<LLMClientException>(() => OpenAIClient.ParseResponsesApiResponse(oaiRefusal, "gpt-6.1-terra"));
        Assert.That(oaiEx!.Kind, Is.EqualTo(LLMClientErrorKind.Refusal));
        Assert.That(oaiEx.Detail, Is.EqualTo("Cannot assist with that."));
    }

    [Test]
    public async Task OpenAIMaxOutputTokensScalingAndTerraVisionDetailFallback()
    {
        Assert.That(OpenAIClient.MaxOutputTokens("none"), Is.EqualTo(4096));
        Assert.That(OpenAIClient.MaxOutputTokens("low"), Is.EqualTo(4096));
        Assert.That(OpenAIClient.MaxOutputTokens("medium"), Is.EqualTo(8192));
        Assert.That(OpenAIClient.MaxOutputTokens("high"), Is.EqualTo(16384));
        Assert.That(OpenAIClient.MaxOutputTokens("xhigh"), Is.EqualTo(32000));

        var terraPayload = new LLMRequestPayload(
            SystemPrompt: "sys",
            Messages: [new ConversationMessage(ConversationRole.User, "look", imageBase64: "AAAA")],
            ModelId: "gpt-6.1-terra",
            ApiKey: "sk-test",
            Tier: ModelTier.Vision,
            ReasoningEffort: ReasoningEffortLevel.Lowest);

        string json = OpenAIClient.BuildRequestJson(terraPayload);
        using (var doc = JsonDocument.Parse(json))
        {
            Assert.That(doc.RootElement.GetProperty("reasoning").GetProperty("effort").GetString(), Is.EqualTo("none"));
            Assert.That(doc.RootElement.GetProperty("max_output_tokens").GetInt32(), Is.EqualTo(4096));
            Assert.That(doc.RootElement.GetProperty("store").GetBoolean(), Is.False);
            Assert.That(doc.RootElement.GetProperty("input")[0].GetProperty("content")[1].GetProperty("detail").GetString(), Is.EqualTo("original"));
        }

        // If endpoint returns 400 rejecting detail:"original", client retries with detail:"high".
        var handler = new SequenceHttpHandler(
            (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Invalid image detail value: original"}}""", Encoding.UTF8, "application/json")
            },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"output":[{"type":"function_call","arguments":"{\"actions\":[],\"done\":true,\"say\":\"Saw screen\"}"}]}""", Encoding.UTF8, "application/json")
            });
        using var http = new HttpClient(handler);
        var client = new OpenAIClient(http);
        var res = await client.ExecutePlanAsync(terraPayload);
        Assert.That(res.Plan.Say, Is.EqualTo("Saw screen"));
        Assert.That(handler.RequestBodies.Count, Is.EqualTo(2));
        using (var retryDoc = JsonDocument.Parse(handler.RequestBodies[1]))
        {
            Assert.That(retryDoc.RootElement.GetProperty("input")[0].GetProperty("content")[1].GetProperty("detail").GetString(), Is.EqualTo("high"));
        }
    }

    [Test]
    public void AnthropicPerMessageEffortMarkerPlacementForIdx0AndIdxGreaterThan0()
    {
        // Case 1: idx == 0 marker -> top-level output_config.effort, NO role:"system" message, NO beta header.
        var idx0Payload = new LLMRequestPayload(
            SystemPrompt: "sys",
            Messages: [new ConversationMessage(ConversationRole.User, "first", effortMarker: "high")],
            ModelId: "claude-haiku-5-5",
            ApiKey: "sk-ant",
            Tier: ModelTier.Fast,
            ReasoningEffort: ReasoningEffortLevel.Lowest,
            TopLevelEffortToken: "low");

        using var req0 = AnthropicClient.BuildHttpRequest(idx0Payload);
        Assert.That(req0.Headers.Contains("anthropic-beta"), Is.False);
        using (var doc0 = JsonDocument.Parse(req0.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
        {
            Assert.That(doc0.RootElement.GetProperty("output_config").GetProperty("effort").GetString(), Is.EqualTo("high"));
            var msgs0 = doc0.RootElement.GetProperty("messages");
            Assert.That(msgs0.GetArrayLength(), Is.EqualTo(1));
            Assert.That(msgs0[0].GetProperty("role").GetString(), Is.EqualTo("user"));
            Assert.That(doc0.RootElement.GetProperty("max_tokens").GetInt32(), Is.EqualTo(16384));
            Assert.That(doc0.RootElement.GetProperty("tool_choice").GetProperty("type").GetString(), Is.EqualTo("auto"));
        }

        // Case 2: idx > 0 marker -> role:"system" entry emitted BEFORE that user message + beta header set!
        var idx2Payload = new LLMRequestPayload(
            SystemPrompt: "sys",
            Messages:
            [
                new ConversationMessage(ConversationRole.User, "turn 1"),
                new ConversationMessage(ConversationRole.Assistant, "ran step 1"),
                new ConversationMessage(ConversationRole.User, "turn 2", effortMarker: "high")
            ],
            ModelId: "claude-haiku-5-5",
            ApiKey: "sk-ant",
            Tier: ModelTier.Fast,
            ReasoningEffort: ReasoningEffortLevel.Lowest,
            TopLevelEffortToken: "low");

        using var req2 = AnthropicClient.BuildHttpRequest(idx2Payload);
        Assert.That(req2.Headers.GetValues("anthropic-beta").Single(), Is.EqualTo(AnthropicClient.PerMessageEffortBeta));
        using (var doc2 = JsonDocument.Parse(req2.Content!.ReadAsStringAsync().GetAwaiter().GetResult()))
        {
            Assert.That(doc2.RootElement.GetProperty("output_config").GetProperty("effort").GetString(), Is.EqualTo("low"));
            var msgs2 = doc2.RootElement.GetProperty("messages");
            Assert.That(msgs2.GetArrayLength(), Is.EqualTo(4));
            Assert.That(msgs2[0].GetProperty("role").GetString(), Is.EqualTo("user"));
            Assert.That(msgs2[1].GetProperty("role").GetString(), Is.EqualTo("assistant"));
            Assert.That(msgs2[2].GetProperty("role").GetString(), Is.EqualTo("system"));
            Assert.That(msgs2[2].GetProperty("content").GetArrayLength(), Is.EqualTo(0));
            Assert.That(msgs2[2].GetProperty("output_config").GetProperty("effort").GetString(), Is.EqualTo("high"));
            Assert.That(msgs2[3].GetProperty("role").GetString(), Is.EqualTo("user"));
        }
    }

    [Test]
    public async Task Anthropic400FallbacksHandleForcedToolThinkingAndMaxBeforePerMessageEffort()
    {
        // 1. Forced-tool thinking rejection switches to tool_choice: auto.
        var forcedToolHandler = new SequenceHttpHandler(
            (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"Thinking may not be enabled when tool_choice forces tool use"}}""", Encoding.UTF8, "application/json")
            },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"content":[{"type":"tool_use","name":"execute_batch","input":{"actions":[],"done":true,"say":"Recovered"}}]}""", Encoding.UTF8, "application/json")
            });
        using var http1 = new HttpClient(forcedToolHandler);
        var client1 = new AnthropicClient(http1);
        var res1 = await client1.ExecutePlanAsync(SamplePayload("claude-custom-thinking-1"));
        Assert.That(res1.Plan.Say, Is.EqualTo("Recovered"));
        Assert.That(forcedToolHandler.RequestBodies.Count, Is.EqualTo(2));
        using (var d1 = JsonDocument.Parse(forcedToolHandler.RequestBodies[1]))
        {
            Assert.That(d1.RootElement.GetProperty("tool_choice").GetProperty("type").GetString(), Is.EqualTo("auto"));
        }

        // 2. max -> high is tried BEFORE dropping perMessageEffort!
        var maxPayload = new LLMRequestPayload(
            SystemPrompt: "sys",
            Messages:
            [
                new ConversationMessage(ConversationRole.User, "t1"),
                new ConversationMessage(ConversationRole.Assistant, "a1"),
                new ConversationMessage(ConversationRole.User, "t2", effortMarker: "max")
            ],
            ModelId: "claude-haiku-5-5",
            ApiKey: "sk-ant",
            Tier: ModelTier.Fast,
            ReasoningEffort: ReasoningEffortLevel.Lowest,
            TopLevelEffortToken: "low");

        var maxHandler = new SequenceHttpHandler(
            (_, _) => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"type":"invalid_request_error","message":"output_config.effort max is not supported on this model"}}""", Encoding.UTF8, "application/json")
            },
            (_, _) => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"content":[{"type":"tool_use","name":"execute_batch","input":{"actions":[],"done":true,"say":"Stepped down"}}]}""", Encoding.UTF8, "application/json")
            });
        using var http2 = new HttpClient(maxHandler);
        var client2 = new AnthropicClient(http2);
        var res2 = await client2.ExecutePlanAsync(maxPayload);
        Assert.That(res2.Plan.Say, Is.EqualTo("Stepped down"));
        Assert.That(AnthropicClient.PerMessageEffortDisabled, Is.False, "Stepping max -> high succeeded without dropping perMessageEffort");
        using (var d2 = JsonDocument.Parse(maxHandler.RequestBodies[1]))
        {
            var msgs = d2.RootElement.GetProperty("messages");
            Assert.That(msgs[2].GetProperty("role").GetString(), Is.EqualTo("system"));
            Assert.That(msgs[2].GetProperty("output_config").GetProperty("effort").GetString(), Is.EqualTo("high"));
        }

        // 3. Unrelated 400 body must NOT drop perMessageEffort.
        var tried = new HashSet<string>();
        var highPayload = maxPayload with
        {
            Messages =
            [
                new ConversationMessage(ConversationRole.User, "t1"),
                new ConversationMessage(ConversationRole.Assistant, "a1"),
                new ConversationMessage(ConversationRole.User, "t2", effortMarker: "high")
            ]
        };
        var unrelatedNext = AnthropicClient.NextFallback("image exceeds 5 MB limit", highPayload, new AnthropicClient.RequestOptions(), tried);
        Assert.That(unrelatedNext, Is.Null);

        var betaRejectedNext = AnthropicClient.NextFallback("mid-conversation output_config beta not enabled", highPayload, new AnthropicClient.RequestOptions(), tried);
        Assert.That(betaRejectedNext, Is.Not.Null);
        Assert.That(betaRejectedNext!.PerMessageEffort, Is.False);
    }

    [Test]
    public void ClassifierPlainLanguageHasNoRawHttpJsonOrEmDashes()
    {
        var items = new[]
        {
            LlmErrorClassifier.Present(BadKey, "Anthropic"),
            LlmErrorClassifier.Present(LLMClientException.MissingApiKey(), "Anthropic"),
            LlmErrorClassifier.Present(RateLimited, "OpenAI"),
            LlmErrorClassifier.Present(Overloaded, "Anthropic", actionsAlreadyRan: true),
            LlmErrorClassifier.Present(new SocketException((int)SocketError.NetworkUnreachable), "OpenRouter")
        };

        Assert.That(items[3].ActionLabel, Is.EqualTo("Continue"));
        Assert.That(items[4].Kind, Is.EqualTo(LlmErrorKind.Offline));

        foreach (var p in items)
        {
            Assert.That(p.Message, Does.Not.Contain("HTTP"));
            Assert.That(p.Message, Does.Not.Contain("{"));
            Assert.That(p.Message, Does.Not.Contain("\u2014"));
            Assert.That(p.Message, Does.Not.Contain("\u2013"));
        }
    }

    [Test]
    public void UpdateCheckerDailyCadenceAndMcpHelpers()
    {
        var now = new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        Assert.That(UpdateChecker.ShouldCheck(now, null), Is.True);
        Assert.That(UpdateChecker.ShouldCheck(now, now.AddHours(-23)), Is.False);
        Assert.That(UpdateChecker.ShouldCheck(now, now.AddHours(-24)), Is.True);
        Assert.That(UpdateChecker.ShouldCheck(now, now.AddHours(2)), Is.True, "Clock moving backwards must not suppress update checks");

        Assert.That(JarvisMcpServer.ResolveServerVersion("0.5.8+abc123"), Is.EqualTo("0.5.8"));
        Assert.That(JarvisMcpServer.ResolveServerVersion(""), Is.EqualTo(JarvisMcpServer.FallbackServerVersion));
        Assert.That(JarvisMcpServer.ResolveServerVersion("0.0.0"), Is.EqualTo(JarvisMcpServer.FallbackServerVersion));

        var tools = JarvisMcpServer.BuildToolDefinitions();
        var names = tools.Select(t => t?["name"]?.GetValue<string>()).ToList();
        Assert.That(names, Does.Contain("benson_observe"));
        var clickTool = tools.First(t => t?["name"]?.GetValue<string>() == "benson_click")!.AsObject();
        Assert.That(clickTool["inputSchema"]?["properties"]?["observe"], Is.Not.Null);

        Assert.That(
            JarvisMcpServer.ShouldObserveAfter(
                "benson_click",
                new JsonObject { ["observe"] = true },
                new JsonObject { ["content"] = new JsonArray() }),
            Is.True);
        Assert.That(
            JarvisMcpServer.ShouldObserveAfter(
                "benson_click",
                new JsonObject { ["observe"] = true },
                new JsonObject { ["isError"] = true, ["content"] = new JsonArray() }),
            Is.False);

        var appended = JarvisMcpServer.AppendingObservation(
            new JsonObject { ["content"] = new JsonArray { new JsonObject { ["type"] = "text", ["text"] = "Clicked" } } },
            "Cursor: (1, 2)");
        Assert.That(appended["content"]!.AsArray().Count, Is.EqualTo(2));
        Assert.That(appended["content"]![1]!["text"]!.GetValue<string>(), Does.StartWith("AFTER THE ACTION:\nCursor: (1, 2)"));

        Assert.That(JarvisMcpServer.ClampedScrollDelta(JsonValue.Create(999_999_999.0), -6), Is.EqualTo(10_000));
        Assert.That(JarvisMcpServer.ClampedScrollDelta(JsonValue.Create(-999_999_999.0), -6), Is.EqualTo(-10_000));
        Assert.That(JarvisMcpServer.ClampedScrollDelta(JsonValue.Create(true), -6), Is.EqualTo(-6));
    }
}
