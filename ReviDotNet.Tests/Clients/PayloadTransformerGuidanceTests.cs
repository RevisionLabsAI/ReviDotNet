// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Revi;
using Xunit;

namespace ReviDotNet.Tests.Clients;

/// <summary>
/// Tests for the modernized per-protocol guidance emission: Claude structured outputs
/// (<c>output_config.format</c>), the current vLLM wire forms (<c>response_format json_schema</c>
/// for JSON, <c>structured_outputs</c> for regex — the legacy <c>guided_json</c>/
/// <c>guided_decoding_backend</c> fields were removed in vLLM v0.12), and the Responses-API
/// rewrite of <c>response_format</c> into the flattened <c>text.format</c> shape.
/// </summary>
public class PayloadTransformerGuidanceTests
{
    private const string Schema = """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}""";

    /// <summary>Builds a transformer for the given protocol with guidance enabled.</summary>
    /// <param name="protocol">The protocol under test.</param>
    /// <returns>The configured transformer.</returns>
    private static PayloadTransformer Transformer(Protocol protocol) => new(new InferClientConfig
    {
        ApiUrl = "https://api.example.com/",
        ApiKey = "test",
        Protocol = protocol,
        DefaultModel = "m",
        SupportsGuidance = true
    });

    /// <summary>Invokes AddOptionalParameters with only guidance-related arguments set.</summary>
    /// <param name="transformer">The transformer under test.</param>
    /// <param name="parameters">The payload dictionary to populate.</param>
    private static void AddJsonGuidance(PayloadTransformer transformer, Dictionary<string, object> parameters)
    {
        transformer.AddOptionalParameters(
            parameters,
            temperature: null, topK: null, topP: null, minP: null, bestOf: null,
            maxTokenType: null, maxTokens: null,
            frequencyPenalty: null, presencePenalty: null, repetitionPenalty: null,
            stopSequences: null,
            guidanceType: GuidanceType.Json,
            guidanceString: Schema,
            useSearchGrounding: null);
    }

    // ==========
    //  Claude
    // ==========

    [Fact]
    public void Claude_JsonGuidance_EmitsOutputConfigFormat()
    {
        Dictionary<string, object> payload = new() { ["messages"] = new List<Message> { new("user", "hi") } };
        PayloadTransformer transformer = Transformer(Protocol.Claude);

        AddJsonGuidance(transformer, payload);
        Dictionary<string, object> claude = transformer.TransformToClaudePayload(payload);

        claude.Should().ContainKey("output_config");
        var outputConfig = (Dictionary<string, object>)claude["output_config"];
        var format = (Dictionary<string, object>)outputConfig["format"];
        format["type"].Should().Be("json_schema");
        format.Should().ContainKey("schema");
        claude.Should().NotContainKey("guided_json", "the stash key must not leak onto the wire");
    }

    [Fact]
    public void Claude_JsonGuidance_MergesWithThinkingEffortOutputConfig()
    {
        Dictionary<string, object> payload = new()
        {
            ["messages"] = new List<Message> { new("user", "hi") },
            ["thinking_mode"] = "high"
        };
        PayloadTransformer transformer = Transformer(Protocol.Claude);

        AddJsonGuidance(transformer, payload);
        Dictionary<string, object> claude = transformer.TransformToClaudePayload(payload);

        var outputConfig = (Dictionary<string, object>)claude["output_config"];
        outputConfig.Should().ContainKey("effort", "the adaptive-thinking effort must survive the merge");
        outputConfig.Should().ContainKey("format", "structured outputs must coexist with effort");
    }

    [Theory]
    [InlineData("medium")]
    [InlineData("4096")]
    public void Claude_WithThinking_SendsNoSamplingParameters(string thinkingMode)
    {
        // Thinking requires the default temperature, and Claude Opus 5.5 rejects any temperature or top_p
        // at all, so neither is sent: leaving them out is the default on every model.
        Dictionary<string, object> payload = new()
        {
            ["messages"] = new List<Message> { new("user", "hi") },
            ["temperature"] = 0.2f,
            ["top_p"] = 0.9f,
            ["thinking_mode"] = thinkingMode
        };

        Dictionary<string, object> claude = Transformer(Protocol.Claude).TransformToClaudePayload(payload);

        claude.Should().NotContainKey("temperature");
        claude.Should().NotContainKey("top_p");
        claude.Should().ContainKey("thinking");
    }

    [Fact]
    public void Claude_WithoutThinking_KeepsTheConfiguredTemperature()
    {
        Dictionary<string, object> payload = new()
        {
            ["messages"] = new List<Message> { new("user", "hi") },
            ["temperature"] = 0.2f
        };

        Transformer(Protocol.Claude).TransformToClaudePayload(payload)["temperature"].Should().Be(0.2f);
    }

    [Fact]
    public void Claude_GuidanceUnsupported_EmitsNothing()
    {
        var transformer = new PayloadTransformer(new InferClientConfig
        {
            ApiUrl = "https://api.example.com/",
            ApiKey = "test",
            Protocol = Protocol.Claude,
            DefaultModel = "m",
            SupportsGuidance = false
        });
        Dictionary<string, object> payload = new() { ["messages"] = new List<Message> { new("user", "hi") } };

        AddJsonGuidance(transformer, payload);
        Dictionary<string, object> claude = transformer.TransformToClaudePayload(payload);

        claude.Should().NotContainKey("output_config");
    }

    [Fact]
    public void Claude_TrailingAssistantMessage_AppendsUserContinuation_AndMergesConsecutiveRoles()
    {
        Dictionary<string, object> payload = new()
        {
            ["messages"] = new List<Message>
            {
                new("system", "State 2 instructions"),
                new("user", "topic A"),
                new("user", "extra context"),
                new("assistant", "{\"signal\":\"QUERIES_READY\"}"),
                new("assistant", "{\"signal\":\"CONTINUE\"}")
            }
        };

        Dictionary<string, object> claude = Transformer(Protocol.Claude).TransformToClaudePayload(payload);
        var msgs = ((List<object>)claude["messages"]).Cast<Dictionary<string, object>>().ToList();

        msgs.Should().HaveCount(3);
        msgs[0]["role"].Should().Be("user");
        ((List<object>)msgs[0]["content"]).Should().HaveCount(2);
        msgs[1]["role"].Should().Be("assistant");
        ((List<object>)msgs[1]["content"]).Should().HaveCount(2);
        msgs[2]["role"].Should().Be("user");
        claude["fallbacks"].Should().Be("default");

        var systemBlocks = ((List<object>)claude["system"]).Cast<Dictionary<string, object>>().ToList();
        systemBlocks.Should().ContainSingle();
        systemBlocks[0].Should().ContainKey("cache_control");

        // Sliding cache breakpoints on conv[^3] (msgs[0]) and conv[^1] (msgs[2]) -> 3 total breakpoints.
        var firstMsgBlocks = ((List<object>)msgs[0]["content"]).Cast<Dictionary<string, object>>().ToList();
        firstMsgBlocks[^1].Should().ContainKey("cache_control");
        var lastMsgBlocks = ((List<object>)msgs[2]["content"]).Cast<Dictionary<string, object>>().ToList();
        lastMsgBlocks[^1].Should().ContainKey("cache_control");
    }

    [Fact]
    public void AgentStepSchema_OmitsThinkingField_ToAvoidClaudeReasoningExtractionRefusals()
    {
        JObject schema = JObject.Parse(AgentStepSchema.Schema);
        var props = (JObject)schema["properties"]!;
        props.Should().ContainKey("signal");
        props.Should().ContainKey("tool_calls");
        props.Should().ContainKey("content");
        props.Should().NotContainKey("thinking",
            "asking Claude 5.x for a JSON thinking/reasoning field trips its reasoning_extraction classifier");
    }

    // ==========
    //  vLLM
    // ==========

    [Fact]
    public void Vllm_JsonGuidance_UsesOpenAiResponseFormat_NotLegacyGuidedJson()
    {
        Dictionary<string, object> parameters = new();

        AddJsonGuidance(Transformer(Protocol.vLLM), parameters);

        parameters.Should().NotContainKey("guided_json", "removed in vLLM v0.12");
        parameters.Should().NotContainKey("guided_decoding_backend", "removed in vLLM v0.12; backend is server-side config now");
        parameters.Should().ContainKey("response_format");
        JObject responseFormat = JObject.FromObject(parameters["response_format"]);
        responseFormat["type"]!.Value<string>().Should().Be("json_schema");
    }

    [Fact]
    public void Vllm_RegexGuidance_UsesStructuredOutputs()
    {
        Dictionary<string, object> parameters = new();

        Transformer(Protocol.vLLM).AddOptionalParameters(
            parameters,
            temperature: null, topK: null, topP: null, minP: null, bestOf: null,
            maxTokenType: null, maxTokens: null,
            frequencyPenalty: null, presencePenalty: null, repetitionPenalty: null,
            stopSequences: null,
            guidanceType: GuidanceType.Regex,
            guidanceString: "[a-z]+",
            useSearchGrounding: null);

        parameters.Should().NotContainKey("guided_regex", "removed in vLLM v0.12");
        parameters.Should().ContainKey("structured_outputs");
        var structured = (Dictionary<string, object>)parameters["structured_outputs"];
        structured["regex"].Should().Be("[a-z]+");
    }

    // =====================
    //  Responses API shape
    // =====================

    [Fact]
    public void ResponsesApi_JsonSchemaResponseFormat_IsFlattenedUnderTextFormat()
    {
        Dictionary<string, object> parameters = new();
        AddJsonGuidance(Transformer(Protocol.OpenAI), parameters);

        PayloadTransformer.ConvertResponseFormatForResponsesApi(parameters);

        parameters.Should().NotContainKey("response_format", "the Responses API rejects it");
        parameters.Should().ContainKey("text");
        var text = (Dictionary<string, object>)parameters["text"];
        var format = (Dictionary<string, object>)text["format"];
        format["type"].Should().Be("json_schema");
        format["name"].Should().Be("response_schema");
        format["strict"].Should().Be(true);
        format.Should().ContainKey("schema", "the schema is flattened directly under format — no nested json_schema object");
        format.Should().NotContainKey("json_schema");
    }

    [Fact]
    public void ResponsesApi_JsonObjectResponseFormat_IsConverted()
    {
        Dictionary<string, object> parameters = new()
        {
            ["response_format"] = new { type = "json_object" }
        };

        PayloadTransformer.ConvertResponseFormatForResponsesApi(parameters);

        var text = (Dictionary<string, object>)parameters["text"];
        var format = (Dictionary<string, object>)text["format"];
        format["type"].Should().Be("json_object");
    }

    [Fact]
    public void ResponsesApi_NoResponseFormat_IsANoOp()
    {
        Dictionary<string, object> parameters = new() { ["model"] = "m" };

        PayloadTransformer.ConvertResponseFormatForResponsesApi(parameters);

        parameters.Should().NotContainKey("text");
        parameters["model"].Should().Be("m");
    }
}
