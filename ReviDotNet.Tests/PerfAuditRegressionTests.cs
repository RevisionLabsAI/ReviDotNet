// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Newtonsoft.Json.Linq;
using Revi;
using Revi.Tests.Helpers;
using ReviDotNet.Tests.Agents;
using Xunit;

namespace ReviDotNet.Tests;

/// <summary>
/// Regression tests covering the performance and reliability audit fixes across
/// InferClient, InferenceHttpClient, StreamingProcessor, PayloadTransformer, ProviderProfile,
/// EmbedClient, AgentRunner, InferService, StepJsonParser, CompletionChat/Prompt,
/// RepetitionDetector, tools, and Rlog/ReviLogger.
/// </summary>
public sealed class PerfAuditRegressionTests
{
    // ── #1: Claude chat streaming hits v1/messages ─────────────────────────────────────────

    [Fact]
    public async Task ClaudeChatStreaming_PostsToV1MessagesAndStreamsDeltas()
    {
        const string sse =
            "event: message_start\n" +
            "data: {\"type\":\"message_start\"}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Hello \"}}\n\n" +
            "event: content_block_delta\n" +
            "data: {\"type\":\"content_block_delta\",\"delta\":{\"type\":\"text_delta\",\"text\":\"Claude\"}}\n\n" +
            "event: message_stop\n" +
            "data: {\"type\":\"message_stop\"}\n\n";

        List<Uri> uris = [];
        List<string> bodies = [];
        DelegateHandler handler = new(async (req, ct) =>
        {
            uris.Add(req.RequestUri!);
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.anthropic.com/") };
        using InferClient client = new(
            apiUrl: "https://api.anthropic.com/",
            apiKey: "sk-ant-test",
            protocol: Protocol.Claude,
            defaultModel: "claude-sonnet-4-5",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        List<string> chunks = [];
        StreamingResult<string> result = client.GenerateStreamAsync([new Message("user", "hi")]);
        await foreach (string chunk in result.Stream)
            chunks.Add(chunk);

        StreamingMetadata meta = await result.Completion;
        meta.IsSuccess.Should().BeTrue();
        uris.Should().ContainSingle().Which.ToString().Should().Be("https://api.anthropic.com/v1/messages");
        chunks.Should().Equal("Hello ", "Claude");
    }

    // ── #2: [[_system]] placeholder substitution in AgentRunner ───────────────────────────

    [Fact]
    public async Task AgentRunner_SubstitutesPlaceholdersInsideInlineSystemBlock()
    {
        const string agentText = """
            [[information]]
            name = unused

            [[_system]]
            Product: {productName} | Locale: {locale} | Guardrails: {guardrails} | Tone: {toneSpec}

            [[loop]]
            entry = work

            [[state.work]]
            description = work

            [[_state.work.instruction]]
            Emit DONE.

            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script = [new("DONE", [], "ok")];
        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);

        AgentResult result = await Agent.Run(harness.AgentName, new Dictionary<string, object>
        {
            ["productName"] = "WonderBase",
            ["locale"] = "en-US",
            ["guardrails"] = "cite-sources",
            ["toneSpec"] = "neutral"
        });

        result.ExitReason.Should().Be(AgentExitReason.Completed);
        string request = harness.Requests.Should().ContainSingle().Which;
        request.Should().Contain("Product: WonderBase | Locale: en-US | Guardrails: cite-sources | Tone: neutral");
        request.Should().NotContain("{productName}").And.NotContain("{guardrails}");
    }

    // ── #3: InferService.CallInference emits llm-response usage trace event ────────────────

    [Fact]
    public async Task InferService_CallInference_EmitsLlmResponseTraceEventWithTokenCounts()
    {
        const string responseJson =
            "{\"choices\":[{\"message\":{\"content\":\"{\\\"answer\\\":\\\"yes\\\"}\"},\"finish_reason\":\"stop\"}]," +
            "\"model\":\"gpt-test\"," +
            "\"usage\":{\"prompt_tokens\":123,\"completion_tokens\":45,\"total_tokens\":168}}";

        DelegateHandler handler = new((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new StringContent(responseJson, Encoding.UTF8, "application/json")
        }));

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient inferClient = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "gpt-test",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        ProviderProfile provider = new() { Name = "p", Enabled = true, Protocol = Protocol.OpenAI, InferenceClient = inferClient };
        ModelProfile model = new()
        {
            Name = "m",
            Enabled = true,
            ModelString = "gpt-test",
            ProviderName = "p",
            Provider = provider,
            Tier = ModelTier.A,
            ContextWindow = 8192
        };
        Prompt prompt = new()
        {
            Name = "usage-prompt",
            Version = 1,
            System = "System",
            Instruction = "Say yes",
            RequestJson = true,
            CompletionType = "chat-only"
        };

        StubPromptManager prompts = new(prompt);
        StubModelManager models = new(model);
        StubProviderManager providers = new(provider);
        CapturingUsageLogger<InferService> logger = new();

        InferService service = new(prompts, models, providers, logger);
        CompletionResult? result = await service.Completion(prompt, modelProfile: model);

        result.Should().NotBeNull();
        result!.InputTokens.Should().Be(123);
        result.OutputTokens.Should().Be(45);

        CapturingUsageLogger<InferService>.CapturedEvent evt = logger.Events
            .Should().ContainSingle(e => e.Identifier == AgentReviLogger.Step.LlmResponse).Which;
        evt.Object2.Should().NotBeNull();
        ReadIntProp(evt.Object2!, "inputTokens").Should().Be(123);
        ReadIntProp(evt.Object2!, "outputTokens").Should().Be(45);
    }

    // ── #4: HttpClient.Timeout never undercuts larger per-call inactivity timeout ──────────

    [Fact]
    public async Task InferClient_LargePerCallInactivityTimeout_IsNotUndercutBySmallerProviderTimeout()
    {
        DelegateHandler handler = new(async (req, ct) =>
        {
            await Task.Delay(1200, ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"slow-ok\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient client = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            timeoutSeconds: 1, // small provider default
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        CompletionResult result = await client.GenerateAsync(
            [new Message("user", "hi")],
            inactivityTimeoutSeconds: 5);

        result.Selected.Should().Be("slow-ok");
    }

    [Fact]
    public async Task InferenceHttpClient_InternalCancellationIsClassifiedAsRetryableTimeout()
    {
        int attempts = 0;
        DelegateHandler handler = new((req, _) =>
        {
            attempts++;
            if (attempts == 1)
                throw new TaskCanceledException("simulated internal timeout");

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"recovered\"},\"finish_reason\":\"stop\"}]}",
                    Encoding.UTF8,
                    "application/json")
            });
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient client = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 1,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        CompletionResult result = await client.GenerateAsync([new Message("user", "hi")]);
        result.Selected.Should().Be("recovered");
        attempts.Should().Be(2);
    }

    // ── #5: Body-read timeout & ProviderProfile lazy EmbeddingClient + Dispose ─────────────

    [Fact]
    public async Task InferenceHttpClient_StalledResponseBody_ThrowsTimeoutException()
    {
        DelegateHandler handler = new((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new NeverEndingContent()
        }));

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient client = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        Func<Task> act = () => client.GenerateAsync([new Message("user", "hi")], inactivityTimeoutSeconds: 1);
        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*response body*");
    }

    [Fact]
    public void ProviderProfile_LazilyInstantiatesEmbeddingClientAndDisposesOwnedClients()
    {
        ProviderProfile profile = new(
            name: "lazy-test",
            enabled: true,
            protocol: Protocol.OpenAI,
            apiURL: "https://api.example.com/",
            apiKey: "k");

        profile.InferenceClient.Should().NotBeNull();
        profile.IsEmbeddingClientCreated.Should().BeFalse("inference-only providers must not eagerly create EmbedClient");

        // Accessing EmbeddingClient instantiates it on demand.
        EmbedClient? embed = profile.EmbeddingClient;
        embed.Should().NotBeNull();
        profile.IsEmbeddingClientCreated.Should().BeTrue();

        // Dispose releases both InferenceClient and EmbeddingClient and prevents lazy re-creation.
        profile.Dispose();
        profile.InferenceClient.Should().BeNull();
        profile.EmbeddingClient.Should().BeNull();
    }

    [Fact]
    public void ProviderProfile_DisposeWithoutEmbeddingAccess_NeverInstantiatesEmbeddingClient()
    {
        ProviderProfile profile = new(
            name: "lazy-dispose-test",
            enabled: true,
            protocol: Protocol.OpenAI,
            apiURL: "https://api.example.com/",
            apiKey: "k");

        profile.IsEmbeddingClientCreated.Should().BeFalse();
        profile.Dispose();
        profile.IsEmbeddingClientCreated.Should().BeFalse();
        profile.EmbeddingClient.Should().BeNull();
    }

    // ── #6: AgentRunner context compaction & overflow guardrail ───────────────────────────

    [Fact]
    public async Task AgentRunner_CompactsOldLargeToolResultsWhenApproachingContextWindow()
    {
        const string agentText = """
            [[information]]
            name = unused

            [[loop]]
            entry = work

            [[state.work]]
            description = work
            tools = big-tool

            [[_state.work.instruction]]
            Call tools and finish.

            [[_loop]]
            work
              -> self [when: CONTINUE]
              -> [end] [when: DONE]
            """;

        string bigPayload = "HEAD_MARKER_" + new string('X', 8000) + "_TAIL_MARKER";
        FakeAgentTurn[] script =
        [
            new("CONTINUE", [("big-tool", "1")], "step1"),
            new("CONTINUE", [("big-tool", "2")], "step2"),
            new("CONTINUE", [("big-tool", "3")], "step3"),
            new("CONTINUE", [("big-tool", "4")], "step4"),
            new("DONE", [], "all-done")
        ];

        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        // Set a modest context window so accumulated tool results cross the 80% compaction threshold.
        harness.Model.ContextWindow = 6000;
        harness.RegisterTool(new FakeBuiltInTool("big-tool", _ => bigPayload));

        AgentResult result = await Agent.Run(harness.AgentName, new Dictionary<string, object> { ["task"] = "INITIAL_TASK_SENTINEL" });

        result.ExitReason.Should().Be(AgentExitReason.Completed);
        result.FinalOutput.Should().Be("all-done");
        string lastRequest = harness.Requests.Last();
        lastRequest.Should().Contain("INITIAL_TASK_SENTINEL", "initial user message must be preserved");
        lastRequest.Should().Contain("shortened to fit the context budget", "oldest large tool result should be compacted");
    }

    [Fact]
    public async Task AgentRunner_FailsCleanlyWithGuardrailViolation_WhenStillOverContextWindow()
    {
        const string agentText = """
            [[information]]
            name = unused

            [[loop]]
            entry = work

            [[state.work]]
            description = work

            [[_state.work.instruction]]
            Work.

            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script = [new("DONE", [], "should-not-run")];
        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        harness.Model.ContextWindow = 100; // Smaller than system + initial user message

        AgentResult result = await Agent.Run(harness.AgentName, new Dictionary<string, object> { ["task"] = new string('A', 2000) });

        result.ExitReason.Should().Be(AgentExitReason.GuardrailViolation);
        result.GuardrailViolationMessage.Should().Contain("context window");
        harness.Requests.Should().BeEmpty("must not fire a doomed HTTP 400 when input already overflows context window");
    }

    // ── #7: Empty assistant message safety in PayloadTransformer & AgentRunner ─────────────

    [Fact]
    public void PayloadTransformer_EmptyAssistantMessage_NeverEmitsEmptyContentOrParts()
    {
        List<Message> messages =
        [
            new("system", "sys"),
            new("user", "hello"),
            new("assistant", ""),
            new("user", "retry please")
        ];

        PayloadTransformer claudeTx = new(new InferClientConfig { ApiUrl = "https://a/", ApiKey = "k", Protocol = Protocol.Claude, DefaultModel = "c" });
        Dictionary<string, object> claudePayload = claudeTx.TransformToClaudePayload(new Dictionary<string, object>
        {
            ["model"] = "c",
            ["messages"] = messages
        });
        JObject claudeJson = JObject.FromObject(claudePayload);
        claudeJson["messages"]![1]!["content"]!.Should().HaveCount(1);
        claudeJson["messages"]![1]!["content"]![0]!["text"]!.Value<string>().Should().NotBeNullOrWhiteSpace();

        PayloadTransformer geminiTx = new(new InferClientConfig { ApiUrl = "https://g/", ApiKey = "k", Protocol = Protocol.Gemini, DefaultModel = "g" });
        Dictionary<string, object> geminiPayload = geminiTx.TransformToGeminiPayload(new Dictionary<string, object>
        {
            ["messages"] = messages
        });
        JObject geminiJson = JObject.FromObject(geminiPayload);
        geminiJson["contents"]![1]!["parts"]!.Should().HaveCount(1);
        geminiJson["contents"]![1]!["parts"]![0]!["text"]!.Value<string>().Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task AgentRunner_EmptyModelReply_DoesNotAppendEmptyAssistantMessageOnRetry()
    {
        int call = 0;
        List<string> bodies = [];
        DelegateHandler handler = new(async (req, ct) =>
        {
            call++;
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            string content = call == 1
                ? ""
                : "{\"signal\":\"DONE\",\"tool_calls\":[],\"content\":\"recovered\"}";
            string resp = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                choices = new[] { new { message = new { content }, finish_reason = "stop" } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient inferClient = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        ProviderProfile provider = new() { Name = "p", Enabled = true, Protocol = Protocol.OpenAI, InferenceClient = inferClient };
        ModelProfile model = new() { Name = "m", Enabled = true, ModelString = "m", ProviderName = "p", Provider = provider, Tier = ModelTier.A, ContextWindow = 8192 };

        const string agentText = """
            [[information]]
            name = empty-reply-agent
            [[loop]]
            entry = work
            [[state.work]]
            description = work
            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        AgentProfile profile = AgentBuilder.FromText(agentText)!;
        AgentRunner runner = new(
            profile,
            new Dictionary<string, object>(),
            CancellationToken.None,
            AgentRunContext.Root(),
            new StubModelManager(model),
            new StubPromptManager(),
            new StubToolManager(),
            modelOverride: model);

        AgentResult result = await runner.RunAsync();
        result.ExitReason.Should().Be(AgentExitReason.Completed);
        result.FinalOutput.Should().Be("recovered");

        bodies.Should().HaveCount(2);
        JObject secondReq = JObject.Parse(bodies[1]);
        secondReq["messages"]!.Select(m => m["content"]!.Value<string>())
            .Should().OnlyContain(c => !string.IsNullOrWhiteSpace(c));
    }

    // ── #8: Self-loop DetectLoop() catches identical steps while keeping cumulative limits ─

    [Fact]
    public async Task AgentRunner_SelfLoop_DetectLoopCatchesRepeatedIdenticalToolCalls()
    {
        const string agentText = """
            [[information]]
            name = unused

            [[loop]]
            entry = research

            [[state.research]]
            description = research
            tools = search-tool

            [[state.research.guardrails]]
            max-steps = 10
            loop-detection = true

            [[_loop]]
            research
              -> self [when: CONTINUE]
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script =
        [
            new("CONTINUE", [("search-tool", "same-query")], "s1"),
            new("CONTINUE", [("search-tool", "same-query")], "s2"),
            new("DONE", [], "should-not-reach")
        ];

        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        harness.RegisterTool(new FakeBuiltInTool("search-tool", "hit"));

        AgentResult result = await Agent.Run(harness.AgentName);

        result.ExitReason.Should().Be(AgentExitReason.LoopDetected);
        result.TotalSteps.Should().Be(2);
    }

    [Fact]
    public async Task AgentRunner_SelfLoop_AllowsDifferentWorkAndKeepsCumulativeMaxSteps()
    {
        const string agentText = """
            [[information]]
            name = unused

            [[loop]]
            entry = research

            [[state.research]]
            description = research
            tools = search-tool

            [[state.research.guardrails]]
            max-steps = 3
            loop-detection = true

            [[_loop]]
            research
              -> self [when: CONTINUE]
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script =
        [
            new("CONTINUE", [("search-tool", "query-1")], "s1"),
            new("CONTINUE", [("search-tool", "query-2")], "s2"),
            new("CONTINUE", [("search-tool", "query-3")], "s3"),
            new("DONE", [], "should-not-reach")
        ];

        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        harness.RegisterTool(new FakeBuiltInTool("search-tool", "hit"));

        AgentResult result = await Agent.Run(harness.AgentName);

        // Self-loop must NOT reset max-steps: terminates on max-steps = 3 (not LoopDetected, not infinite).
        result.ExitReason.Should().Be(AgentExitReason.GuardrailViolation);
        result.GuardrailViolationMessage.Should().Contain("max-steps");
        result.TotalSteps.Should().Be(3);
    }

    // ── #9: StreamingProcessor HttpIOException, non-transient non-retry, SSE data:, Gemini ─

    [Fact]
    public async Task StreamingProcessor_HttpIOExceptionMidStream_MarksCompletionFailed()
    {
        DelegateHandler handler = new((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new TruncatingHttpIoContent(
                "data: {\"choices\":[{\"delta\":{\"content\":\"part1\"},\"index\":0}]}\n\n")
        }));

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient client = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        StreamingResult<string> result = client.GenerateStreamAsync([new Message("user", "hi")]);
        List<string> chunks = [];
        await foreach (string chunk in result.Stream)
            chunks.Add(chunk);

        StreamingMetadata meta = await result.Completion;
        chunks.Should().Equal("part1");
        meta.IsSuccess.Should().BeFalse("truncated stream with HttpIOException must NOT be marked IsSuccess = true");
        meta.Exception.Should().BeOfType<HttpIOException>();
    }

    [Fact]
    public async Task StreamingProcessor_NonTransientHandlerException_IsNotRetried()
    {
        int calls = 0;
        DelegateHandler handler = new((_, _) =>
        {
            calls++;
            throw new SimulatedProviderGateRefusedException("budget gate refused");
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient client = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 5,
            retryInitialDelaySeconds: 10,
            httpClientOverride: http);

        Func<Task> act = async () =>
        {
            await foreach (string _ in client.GenerateStreamAsync([new Message("user", "hi")]).Stream) { }
        };

        await act.Should().ThrowAsync<SimulatedProviderGateRefusedException>();
        calls.Should().Be(1, "non-transient host/gate exceptions must never be retried");
    }

    [Fact]
    public async Task StreamingProcessor_ParsesSseDataWithoutSpaceAndGeminiMultiPartSkippingThoughts()
    {
        const string geminiSse =
            "data:{\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"internal reasoning\",\"thought\":true},{\"text\":\"Hello \"},{\"text\":\"World\"}]}}]}\n\n" +
            "data:[DONE]\n\n";

        DelegateHandler handler = new((req, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = req,
            Content = new StringContent(geminiSse, Encoding.UTF8, "text/event-stream")
        }));

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://generativelanguage.googleapis.com/") };
        using InferClient client = new(
            apiUrl: "https://generativelanguage.googleapis.com/",
            apiKey: "k",
            protocol: Protocol.Gemini,
            defaultModel: "gemini-2.5-pro",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        List<string> chunks = [];
        await foreach (string chunk in client.GenerateStreamAsync([new Message("user", "hi")]).Stream)
            chunks.Add(chunk);

        string.Concat(chunks).Should().Be("Hello World");
    }

    // ── #10: Dump gating & ReviLogger O(1) unique dump paths ──────────────────────────────

    [Fact]
    public void ReviLogger_IsDumpEnabledDefaultsFalseAndUniquePathsNeverCollide()
    {
        ReviLogger defaultLogger = new(new NoOpPublisher(), new ConfigurationBuilder().Build());
        defaultLogger.IsDumpEnabled.Should().BeFalse();

        IConfiguration enabledConfig = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>("ReviLogger:EnableDumpLog", "true")])
            .Build();
        ReviLogger enabledLogger = new(new NoOpPublisher(), enabledConfig);
        enabledLogger.IsDumpEnabled.Should().BeTrue();

        HashSet<string> paths = new(StringComparer.Ordinal);
        for (int i = 0; i < 1000; i++)
            paths.Add(ReviLogger.BuildUniqueDumpPath("/tmp", "session", "prefix", "txt")).Should().BeTrue();
    }

    // ── #11: Thinking/SafetyThreshold in AgentRunner, StepJsonParser, ExtractJson, Selector ─

    [Fact]
    public async Task AgentRunner_ForwardsResolvedThinkingAndGeminiSafetyThreshold()
    {
        List<string> bodies = [];
        DelegateHandler handler = new(async (req, ct) =>
        {
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            string resp = Newtonsoft.Json.JsonConvert.SerializeObject(new
            {
                candidates = new[]
                {
                    new
                    {
                        content = new
                        {
                            parts = new object[]
                            {
                                new { text = "hidden thought", thought = true },
                                new { text = "{\"signal\":\"DONE\",\"tool_calls\":[],\"content\":\"safe-ok\"}" }
                            }
                        },
                        finishReason = "STOP"
                    }
                }
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(resp, Encoding.UTF8, "application/json")
            };
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://generativelanguage.googleapis.com/") };
        using InferClient inferClient = new(
            apiUrl: "https://generativelanguage.googleapis.com/",
            apiKey: "k",
            protocol: Protocol.Gemini,
            defaultModel: "gemini-2.5-flash",
            supportsGuidance: true,
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        ProviderProfile provider = new() { Name = "gemini", Enabled = true, Protocol = Protocol.Gemini, InferenceClient = inferClient };
        ModelProfile model = new()
        {
            Name = "gemini-2.5-flash",
            Enabled = true,
            ModelString = "gemini-2.5-flash",
            ProviderName = "gemini",
            Provider = provider,
            Tier = ModelTier.A,
            ContextWindow = 100_000,
            Thinking = "low",
            ThinkingConversionLow = "2048",
            GeminiSafetyThreshold = "BLOCK_NONE"
        };

        const string agentText = """
            [[information]]
            name = gemini-agent
            [[loop]]
            entry = work
            [[state.work]]
            description = work
            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        AgentRunner runner = new(
            AgentBuilder.FromText(agentText)!,
            new Dictionary<string, object>(),
            CancellationToken.None,
            AgentRunContext.Root(),
            new StubModelManager(model),
            new StubPromptManager(),
            new StubToolManager(),
            modelOverride: model);

        AgentResult result = await runner.RunAsync();
        result.ExitReason.Should().Be(AgentExitReason.Completed);
        result.FinalOutput.Should().Be("safe-ok");

        JObject sent = JObject.Parse(bodies.Should().ContainSingle().Which);
        sent["generationConfig"]!["thinkingConfig"]!["thinkingBudget"]!.Value<int>().Should().Be(2048);
        sent["safetySettings"]!.Should().HaveCount(4);
    }

    [Fact]
    public void StepJsonParser_RequiresContractKeyAndHandlesEmbeddedCodeFencesAndLeadingBrackets()
    {
        StepJsonParser.Parse("{}").Should().BeNull("empty object has no step contract keys");
        StepJsonParser.Parse("{\"error\":\"oops\"}").Should().BeNull("unrelated JSON object must be rejected");

        string embeddedFence = """{"signal":"DONE","tool_calls":[],"content":"Example:\n```python\nprint(1)\n```\nEnd"}""";
        AgentStepResponse? parsed1 = StepJsonParser.Parse(embeddedFence);
        parsed1.Should().NotBeNull();
        parsed1!.Content.Should().Contain("```python");

        string outerAndInnerFence = "```json\n" + embeddedFence + "\n```";
        AgentStepResponse? parsed2 = StepJsonParser.Parse(outerAndInnerFence);
        parsed2.Should().NotBeNull();
        parsed2!.Signal.Should().Be("DONE");
        parsed2.Content.Should().Contain("```python");

        string bracketProse = "[Note] Here is my step: {\"signal\":\"DONE\",\"tool_calls\":[],\"content\":\"ok\"}";
        AgentStepResponse? parsed3 = StepJsonParser.Parse(bracketProse);
        parsed3.Should().NotBeNull();
        parsed3!.Signal.Should().Be("DONE");
        parsed3.Content.Should().Be("ok");
    }

    [Fact]
    public async Task AgentRunner_CachesSelectorFailureWithinActivation()
    {
        const string agentText = """
            [[information]]
            name = unused
            [[loop]]
            entry = work
            [[state.work]]
            tools = t1, t2
            tool-selector = ctx-select
            [[_loop]]
            work
              -> self [when: CONTINUE]
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script =
        [
            new("CONTINUE", [], "step1"),
            new("CONTINUE", [], "step2"),
            new("DONE", [], "done")
        ];

        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        StubToolManager tools = new(new FakeBuiltInTool("t1", "ok"), new FakeBuiltInTool("t2", "ok"));
        FailingSelector selector = new();

        AgentRunner runner = new(
            harness.Agent,
            new Dictionary<string, object>(),
            CancellationToken.None,
            AgentRunContext.Root(),
            new StubModelManager(harness.Model),
            new StubPromptManager(),
            tools,
            modelOverride: harness.Model,
            contextSelector: selector);

        AgentResult result = await runner.RunAsync();
        result.ExitReason.Should().Be(AgentExitReason.Completed);
        selector.Calls.Should().Be(1, "a failed selector should be cached for the rest of the activation");
    }

    [Fact]
    public async Task AgentRunner_NonRetryableProviderException_SkipsRetryLoop()
    {
        int calls = 0;
        DelegateHandler handler = new((req, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)429)
            {
                RequestMessage = req,
                Content = new StringContent(
                    "{\"error\":{\"code\":\"credit_balance_exhausted\",\"message\":\"No credits\"}}",
                    Encoding.UTF8,
                    "application/json")
            });
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient inferClient = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        ProviderProfile provider = new() { Name = "p", Enabled = true, Protocol = Protocol.OpenAI, InferenceClient = inferClient };
        ModelProfile model = new() { Name = "m", Enabled = true, ModelString = "m", ProviderName = "p", Provider = provider, Tier = ModelTier.A, ContextWindow = 8192 };

        const string agentText = """
            [[information]]
            name = non-retryable-test
            [[loop]]
            entry = work
            [[state.work]]
            description = work
            [[state.work.guardrails]]
            retry-limit = 4
            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        AgentRunner runner = new(
            AgentBuilder.FromText(agentText)!,
            new Dictionary<string, object>(),
            CancellationToken.None,
            AgentRunContext.Root(),
            new StubModelManager(model),
            new StubPromptManager(),
            new StubToolManager(),
            modelOverride: model);

        AgentResult result = await runner.RunAsync();
        result.ExitReason.Should().Be(AgentExitReason.Error);
        calls.Should().Be(1, "non-retryable InferenceProviderException must not be retried by AgentRunner");
    }

    // ── #12: CompletionChat & CompletionPrompt preserve $ replacement tokens literally ────

    [Fact]
    public void CompletionChatAndPrompt_PreserveDollarSequencesLiterally()
    {
        const string tricky = "Price is $100, vars $_, $$, $&, $1, $', $` stay literal.";
        ModelProfile model = new()
        {
            Name = "m",
            Enabled = true,
            DefaultSystemInputType = InputType.Filled,
            DefaultInstructionInputType = InputType.Filled,
            SystemMessage = true,
            SystemInUser = false,
            PromptInUser = true,
            Structure = "{system}{instruction}{output}",
            SystemSection = "SYS:{content}\n",
            InstructionSection = "INS:{content}\n",
            OutputSection = "OUT:"
        };
        Prompt prompt = new()
        {
            Name = "dollar-test",
            Version = 1,
            System = "System sees {payload}",
            Instruction = "Instruction sees {payload}"
        };

        List<Input> inputs = [new Input("payload", tricky)];

        List<Message> chat = CompletionChat.BuildMessages(prompt, model, inputs);
        chat[0].Content.Should().Be("System sees " + tricky);
        chat[1].Content.Should().Be("Instruction sees " + tricky);

        string flat = CompletionPrompt.BuildString(prompt, model, inputs);
        flat.Should().Contain("System sees " + tricky);
        flat.Should().Contain("Instruction sees " + tricky);
    }

    // ── #13: RepetitionDetector O(1) tail slicing & AgentRunner repetition exit ───────────

    [Fact]
    public void RepetitionDetector_LargeInputTailSlicing_DetectsTrailingLoopQuickly()
    {
        StringBuilder sb = new(200_000);
        for (int i = 0; i < 4000; i++)
            sb.Append($"Unique paragraph {i} with distinct facts {i * 17}.\n");
        string hugeNonLooping = sb.ToString();

        Stopwatch sw = Stopwatch.StartNew();
        RepetitionDetector.TryDetect(hugeNonLooping, "repeat-512", out _).Should().BeFalse();

        string hugeLooping = hugeNonLooping + string.Concat(Enumerable.Repeat("stuck in a repeating tail phrase. ", 30));
        RepetitionDetector.TryDetect(hugeLooping, "repeat-512", out string evidence).Should().BeTrue();
        sw.Stop();

        evidence.Should().Contain("trailing loop");
        sw.ElapsedMilliseconds.Should().BeLessThan(2000, "tail slicing keeps RepetitionDetector O(1) bounded");
    }

    [Fact]
    public async Task AgentRunner_RepetitionFinishReason_TerminatesAsLoopDetected()
    {
        string loopedRawContent = "{\"signal\":null,\"tool_calls\":[],\"content\":\"" +
            string.Concat(Enumerable.Repeat("repeating phrase forever. ", 40));

        DelegateHandler handler = new((req, _) =>
        {
            JObject payload = new()
            {
                ["id"] = "cmpl-loop",
                ["choices"] = new JArray
                {
                    new JObject
                    {
                        ["index"] = 0,
                        ["message"] = new JObject { ["role"] = "assistant", ["content"] = loopedRawContent },
                        ["finish_reason"] = "length"
                    }
                },
                ["usage"] = new JObject { ["prompt_tokens"] = 10, ["completion_tokens"] = 500 }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(payload.ToString(), Encoding.UTF8, "application/json")
            });
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient inferClient = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        ProviderProfile provider = new() { Name = "p", Enabled = true, Protocol = Protocol.OpenAI, InferenceClient = inferClient };
        ModelProfile model = new()
        {
            Name = "m",
            Enabled = true,
            ModelString = "m",
            ProviderName = "p",
            Provider = provider,
            Tier = ModelTier.A,
            ContextWindow = 8192,
            LoopDetection = "repeat-512"
        };

        const string agentText = """
            [[information]]
            name = rep-loop-test
            [[loop]]
            entry = work
            [[state.work]]
            description = work
            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        AgentRunner runner = new(
            AgentBuilder.FromText(agentText)!,
            new Dictionary<string, object>(),
            CancellationToken.None,
            AgentRunContext.Root(),
            new StubModelManager(model),
            new StubPromptManager(),
            new StubToolManager(),
            modelOverride: model);

        AgentResult result = await runner.RunAsync();
        result.ExitReason.Should().Be(AgentExitReason.LoopDetected);
    }

    // ── #14: InferService cancellation, EmbedClient path/retry, InvokeAgentTool cost, Rlog ─

    [Fact]
    public async Task InferService_CallInference_RethrowsCallerCancellation()
    {
        using CancellationTokenSource cts = new();
        DelegateHandler handler = new(async (_, ct) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
        using InferClient inferClient = new(
            apiUrl: "https://api.test/",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "m",
            retryAttemptLimit: 0,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        ProviderProfile provider = new() { Name = "p", Enabled = true, Protocol = Protocol.OpenAI, InferenceClient = inferClient };
        ModelProfile model = new() { Name = "m", Enabled = true, ModelString = "m", ProviderName = "p", Provider = provider, Tier = ModelTier.A, ContextWindow = 8192 };
        Prompt prompt = new() { Name = "cancel-prompt", Version = 1, System = "sys", Instruction = "hi", CompletionType = "chat-only" };

        InferService service = new(new StubPromptManager(prompt), new StubModelManager(model), new StubProviderManager(provider), new RecordingReviLogger<InferService>());
        cts.CancelAfter(50);

        Func<Task> act = () => service.Completion(prompt, modelProfile: model, token: cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task EmbedClient_PreservesBaseSubPathAndRetriesWithFreshContent()
    {
        List<string> uris = [];
        List<string> bodies = [];
        int attempt = 0;
        DelegateHandler handler = new(async (req, ct) =>
        {
            attempt++;
            uris.Add(req.RequestUri!.ToString());
            bodies.Add(await req.Content!.ReadAsStringAsync(ct));
            if (attempt == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("busy") };

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"object\":\"list\",\"data\":[{\"object\":\"embedding\",\"index\":0,\"embedding\":[0.5,0.25]}],\"model\":\"emb\"}",
                    Encoding.UTF8,
                    "application/json")
            };
        });

        using HttpClient http = new(handler); // BaseAddress left null so EmbedClient sets it with trailing '/'
        using EmbedClient client = new(
            apiUrl: "https://api.example.com/proxy",
            apiKey: "k",
            protocol: Protocol.OpenAI,
            defaultModel: "emb",
            retryAttemptLimit: 2,
            retryInitialDelaySeconds: 0,
            httpClientOverride: http);

        EmbeddingResponse resp = await client.GenerateEmbeddingAsync("hello");
        resp.Data.Should().ContainSingle();
        uris.Should().HaveCount(2).And.OnlyContain(u => u == "https://api.example.com/proxy/v1/embeddings");
        bodies.Should().HaveCount(2).And.OnlyContain(b => b.Contains("hello"));
    }

    [Fact]
    public async Task InvokeAgentTool_PropagatesChildCostIntoParentAgentResult()
    {
        const string agentText = """
            [[information]]
            name = unused
            [[loop]]
            entry = work
            [[state.work]]
            tools = invoke_agent
            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script =
        [
            new(null, [("invoke_agent", "{\"agent\":\"child\",\"task\":\"subtask\"}")], "delegating"),
            new("DONE", [], "parent-done")
        ];

        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        harness.RegisterTool(new InvokeAgentTool(new Lazy<IAgentService>(() => new FixedCostAgentService(0.125m))));

        AgentResult result = await Agent.Run(harness.AgentName);
        result.ExitReason.Should().Be(AgentExitReason.Completed);
        result.Cost.Should().BeGreaterThanOrEqualTo(0.125m);
    }

    [Fact]
    public void Rlog_BuilderIsLazyAndBounded()
    {
        Rlog leaf = new(null, LogLevel.Info, "leaf-message");
        leaf.Builder.Should().BeNull("leaf Rlogs must not allocate a StringBuilder");
        leaf.ToString().Should().Be("leaf-message");

        Rlog root = new(null, LogLevel.Info, "root");
        string bigLine = new string('z', 2000);
        for (int i = 0; i < 100; i++)
            root.AppendChildMessage(bigLine);

        root.Builder.Should().NotBeNull();
        root.Builder!.Length.Should().BeLessThanOrEqualTo(Rlog.MaxBuilderChars + 64);
        root.Builder.ToString().Should().Contain("[log buffer truncated]");
    }

    [Fact]
    public async Task AgentRunner_StateTimeout_CancelsLongRunningTool()
    {
        const string agentText = """
            [[information]]
            name = unused
            [[loop]]
            entry = work
            [[state.work]]
            tools = slow_tool
            [[state.work.guardrails]]
            timeout = 1
            [[_loop]]
            work
              -> [end] [when: DONE]
            """;

        FakeAgentTurn[] script =
        [
            new(null, [("slow_tool", "{}")], "calling slow tool"),
            new("DONE", [], "done")
        ];

        TaskCompletionSource toolSawCancel = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using AgentTestHarness harness = new(script, _ => AgentBuilder.FromText(agentText)!);
        harness.RegisterTool(new SlowCancellableTool(() => toolSawCancel.TrySetResult()));

        Stopwatch sw = Stopwatch.StartNew();
        AgentResult result = await Agent.Run(harness.AgentName);
        sw.Stop();

        // ExecuteToolAsync stops waiting via WaitAsync(toolToken) as soon as the deadline fires,
        // so the cooperative tool's cancellation continuation may finish a tick after Agent.Run returns.
        await toolSawCancel.Task.WaitAsync(TimeSpan.FromSeconds(2));
        toolSawCancel.Task.IsCompletedSuccessfully.Should().BeTrue("remaining state timeout must be linked into tool execution token");
        result.ExitReason.Should().Be(AgentExitReason.GuardrailViolation);
        sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WebExtractTool_CapsHugeOutputAndRethrowsCancellation()
    {
        List<WebChunk> hugeChunks = Enumerable.Range(0, 60)
            .Select(i => new WebChunk
            {
                Index = i,
                HeadingTrail = $"Section {i}",
                Text = new string('w', 2000),
                EstimatedTokens = 500
            })
            .ToList();

        WebDocument hugeDoc = new()
        {
            Url = "https://example.com/huge",
            Title = "Huge Page",
            Markdown = new string('w', 120_000),
            Chunks = hugeChunks,
            FetchInfo = new WebFetchInfo { StatusCode = 200 }
        };

        WebExtractTool tool = new(new StubWebContentService(_ => Task.FromResult(hugeDoc)));
        ToolCallResult res = await tool.ExecuteAsync("https://example.com/huge", CancellationToken.None);
        res.Failed.Should().BeFalse();
        res.Output.Should().NotBeNull();
        res.Output!.Length.Should().BeLessThanOrEqualTo(50_000);
        JObject parsed = JObject.Parse(res.Output!);
        parsed["truncated"]!.Value<bool>().Should().BeTrue();

        using CancellationTokenSource cts = new();
        WebExtractTool cancellingTool = new(new StubWebContentService(async ct =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
            return hugeDoc;
        }));
        cts.CancelAfter(30);
        Func<Task> act = () => cancellingTool.ExecuteAsync("https://example.com/huge", cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task InferenceHttpClient_ReportsTransportExhaustionToProviderMonitor()
    {
        List<InferenceProviderOutcome> observed = [];
        void OnOutcome(InferenceProviderOutcome outcome)
        {
            if (outcome.ProviderName == "mon-exhaust-test")
                observed.Add(outcome);
        }

        InferenceProviderMonitor.OutcomeObserved += OnOutcome;
        try
        {
            DelegateHandler handler = new((_, _) => throw new HttpRequestException("connection reset"));
            using HttpClient http = new(handler) { BaseAddress = new Uri("https://api.test/") };
            using InferClient client = new(
                apiUrl: "https://api.test/",
                apiKey: "k",
                protocol: Protocol.OpenAI,
                defaultModel: "m",
                retryAttemptLimit: 1,
                retryInitialDelaySeconds: 0,
                providerName: "mon-exhaust-test",
                httpClientOverride: http);

            Func<Task> act = () => client.GenerateAsync([new Message("user", "hi")], model: "m");
            await act.Should().ThrowAsync<HttpRequestException>();

            observed.Should().ContainSingle(o => !o.Succeeded && !o.Streaming && o.Failure.Kind == InferenceFailureKind.Transient);
        }
        finally
        {
            InferenceProviderMonitor.OutcomeObserved -= OnOutcome;
        }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────

    private static long ReadIntProp(object metadata, string name)
    {
        PropertyInfo? prop = metadata.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
        object? val = prop?.GetValue(metadata);
        return val switch { int n => n, long n => n, _ => 0 };
    }

    private sealed class SimulatedProviderGateRefusedException(string message) : Exception(message);

    private sealed class DelegateHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }

    private sealed class NeverEndingContent : HttpContent
    {
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new BlockingStream());
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => CreateContentReadStreamAsync();
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
        protected override bool TryComputeLength(out long length) { length = -1; return false; }

        private sealed class BlockingStream : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
                return 0;
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class TruncatingHttpIoContent(string firstChunk) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(firstChunk);
        protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new TruncatingStream(_bytes));
        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) => CreateContentReadStreamAsync();
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes, 0, _bytes.Length);
        protected override bool TryComputeLength(out long length) { length = -1; return false; }

        private sealed class TruncatingStream(byte[] first) : Stream
        {
            private bool _sent;
            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (!_sent)
                {
                    _sent = true;
                    first.CopyTo(buffer);
                    return ValueTask.FromResult(first.Length);
                }
                throw new HttpIOException(HttpRequestError.ResponseEnded, "The response ended prematurely.");
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
                => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class NoOpPublisher : IRlogEventPublisher
    {
        public void PublishLogEvent(RlogEvent rlogEvent) { }
        public Task PublishLogEventAsync(RlogEvent rlogEvent) => Task.CompletedTask;
    }

    private sealed class FailingSelector : IContextSelector
    {
        public int Calls;
        public Task<ContextSelectionResult> SelectAsync(object state, IReadOnlyList<ContextCandidate> candidates, ContextSelectionOptions options, CancellationToken token = default)
        {
            Calls++;
            throw new TimeoutException("selector timed out");
        }
    }

    private sealed class FixedCostAgentService(decimal childCost) : IAgentService
    {
        public Task<AgentResult> Run(string agentName, Dictionary<string, object>? inputs, AgentRunContext ctx, CancellationToken token = default)
            => Task.FromResult(new AgentResult { FinalOutput = "child-ok", ExitReason = AgentExitReason.Completed, Cost = childCost });
        public Task<AgentResult> Run(string agentName, Dictionary<string, object>? inputs = null, CancellationToken token = default) => throw new NotSupportedException();
        public Task<AgentResult> Run(AgentProfile profile, IReadOnlyDictionary<string, object> inputs, AgentRunContext? context = null, CancellationToken token = default, IToolManager? toolOverride = null, ModelProfile? modelOverride = null) => throw new NotSupportedException();
        public Task<AgentResult> Run(string agentName, string input, CancellationToken token = default) => throw new NotSupportedException();
        public Task<string?> ToString(string agentName, Dictionary<string, object>? inputs = null, CancellationToken token = default) => throw new NotSupportedException();
        public Task<string?> ToString(string agentName, string input, CancellationToken token = default) => throw new NotSupportedException();
    }

    private sealed class CapturingUsageLogger<T> : IReviLogger<T>
    {
        public readonly record struct CapturedEvent(LogLevel Level, string? Identifier, object? Object2);
        public List<CapturedEvent> Events { get; } = [];

        private Rlog Record(LogLevel level, string message, string? identifier, object? object2)
        {
            Events.Add(new CapturedEvent(level, identifier, object2));
            return new Rlog(null, level, message, identifier, object2: object2);
        }

        public Rlog LogInfo(string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Info, message, identifier, object2);
        public Rlog LogInfo(Rlog parent, string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Info, message, identifier, object2);
        public Rlog LogDebug(string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Debug, message, identifier, object2);
        public Rlog LogDebug(Rlog parent, string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Debug, message, identifier, object2);
        public Rlog LogWarning(string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Warning, message, identifier, object2);
        public Rlog LogWarning(Rlog parent, string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Warning, message, identifier, object2);
        public Rlog LogError(string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Error, message, identifier, object2);
        public Rlog LogError(Rlog parent, string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Error, message, identifier, object2);
        public Rlog LogFatal(string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Fatal, message, identifier, object2);
        public Rlog LogFatal(Rlog parent, string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(LogLevel.Fatal, message, identifier, object2);
        public Rlog Log(Rlog? parent, LogLevel level, string message, string? identifier = "", int cycle = 0, string? tags = null, object? object1 = null, string? object1Name = null, object? object2 = null, string? object2Name = null, string? file = "", string? member = "", int? line = 0) => Record(level, message, identifier, object2);
        public Task DumpLog(StringBuilder sb, string fileNamePrefix) => Task.CompletedTask;
        public Task DumpLog(string? textToDump, string fileNamePrefix, Rlog? record = null) => Task.CompletedTask;
        public Task DumpImage(byte[] imageBytes, string fileNamePrefix, string extension = "png") => Task.CompletedTask;
        public bool IsEnabled(LogLevel level) => true;
    }

    private sealed class StubPromptManager(params Prompt[] prompts) : IPromptManager
    {
        private readonly Dictionary<string, Prompt> _map = prompts.ToDictionary(p => p.Name!, StringComparer.OrdinalIgnoreCase);
        public Task LoadAsync(Assembly assembly, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void LoadDirectory(string rootDirectory) { }
        public void LoadFromFile(string filePath) { }
        public Prompt? Get(string name) => _map.GetValueOrDefault(name);
        public List<Prompt> GetAll() => [.. _map.Values];
        public void Add(Prompt prompt) => _map[prompt.Name!] = prompt;
        public void AddOrUpdate(Prompt prompt) => _map[prompt.Name!] = prompt;
        public Prompt? GetSystem(string name) => _map.GetValueOrDefault(name);
    }

    private sealed class StubModelManager(params ModelProfile[] models) : IModelManager
    {
        private readonly List<ModelProfile> _list = [.. models];
        public Task LoadAsync(Assembly assembly, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void LoadDirectory(string rootDirectory) { }
        public ModelProfile? Get(string name) => _list.FirstOrDefault(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase));
        public List<ModelProfile> GetAll() => [.. _list];
        public ModelProfile? Find(string? minTier, bool needsPromptCompletion = false) => _list.FirstOrDefault(m => m.Enabled);
        public ModelProfile? Find(string? minTier, bool needsPromptCompletion, List<string>? blockedModels) => _list.FirstOrDefault(m => m.Enabled);
        public ModelProfile? Find(ModelTier? minTier, bool needsPromptCompletion = false) => _list.FirstOrDefault(m => m.Enabled);
        public ModelProfile? Find(ModelTier? minTier, bool needsPromptCompletion, List<string>? blockedModels) => _list.FirstOrDefault(m => m.Enabled);
        public void Add(ModelProfile model) => _list.Add(model);
    }

    private sealed class StubProviderManager(params ProviderProfile[] providers) : IProviderManager
    {
        private readonly List<ProviderProfile> _list = [.. providers];
        public Task LoadAsync(Assembly assembly, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void LoadDirectory(string rootDirectory) { }
        public ProviderProfile? Get(string name) => _list.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        public List<ProviderProfile> GetAll() => [.. _list];
        public void Add(ProviderProfile provider) => _list.Add(provider);
    }

    private sealed class StubToolManager(params IBuiltInTool[] tools) : IToolManager
    {
        private readonly Dictionary<string, IBuiltInTool> _builtIns = tools.ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);
        public Task LoadAsync(Assembly assembly, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void LoadDirectory(string rootDirectory) { }
        public void Register(IBuiltInTool tool) => _builtIns[tool.Name] = tool;
        public bool Unregister(string name) => _builtIns.Remove(name);
        public IBuiltInTool? GetBuiltIn(string name) => _builtIns.GetValueOrDefault(name);
        public IReadOnlyCollection<string> GetBuiltInNames() => _builtIns.Keys;
        public IReadOnlyList<IBuiltInTool> GetAllBuiltIns() => [.. _builtIns.Values];
        public ToolProfile? GetCustom(string name) => null;
        public List<ToolProfile> GetAllCustom() => [];
        public void AddCustom(ToolProfile tool) { }
    }

    private sealed class SlowCancellableTool(Action onCanceled) : IBuiltInTool
    {
        public string Name => "slow_tool";
        public string Description => "Sleeps until cancelled.";
        public async Task<ToolCallResult> ExecuteAsync(string input, CancellationToken token)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), token);
                return new ToolCallResult { ToolName = Name, Output = "done" };
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                onCanceled();
                throw;
            }
        }
    }

    private sealed class StubWebContentService(Func<CancellationToken, Task<WebDocument>> fetch) : IWebContentService
    {
        public Task<WebDocument> FetchAsync(string url, WebFetchOptions? options = null, CancellationToken cancellationToken = default)
            => fetch(cancellationToken);

        public async IAsyncEnumerable<WebDocument> CrawlAsync(WebCrawlRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
