// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

namespace Revi;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

/// <summary>
/// Provides asynchronous client functionality for interacting with an AI inference service.
/// </summary>
public class InferClient : IDisposable
{
    // ==============
    //  Declarations
    // ==============
    
    #region Declarations
    private readonly HttpClient _httpClient;
    private readonly InferClientConfig _config;
    private readonly SemaphoreSlim _clientSemaphore;
    private readonly RateLimiter _rateLimiter;
    private readonly InferenceHttpClient _inferenceHttpClient;
    private readonly StreamingProcessor _streamingProcessor;
    private readonly PayloadTransformer _payloadTransformer;
    private int _disposed;
    #endregion
    

    // =============
    //  Constructor
    // =============
    
    #region Constructor
    /// <summary>
    /// Initializes a new instance of the AsyncInferenceClient class that handles requests to an AI model inference API.
    /// </summary>
    /// <param name="apiUrl">The base URL of the AI inference API.</param>
    /// <param name="apiKey">The API key used for authenticating with the inference API. If not specified, authentication is disabled.</param>
    /// <param name="defaultModel">The identifier for the default model used for inference requests. Default is "mistralai/Mistral-7B-Instruct-v0.1".</param>
    /// <param name="timeoutSeconds">The timeout in seconds for HTTP requests to the API. Default is 100 seconds.</param>
    /// <param name="delayBetweenRequestsMs">The minimum delay in milliseconds between subsequent requests to the API to avoid rate limits. Default is 0 ms.</param>
    /// <param name="retryAttemptLimit">The maximum number of retry attempts for a request in case of failures. Default is 5 attempts.</param>
    /// <param name="retryInitialDelaySeconds">The initial delay in seconds before the first retry attempt. Default is 5 seconds.</param>
    /// <param name="simultaneousRequests">The maximum number of simultaneous requests allowed to the API. Default is 10.</param>
    /// <param name="supportsCompletion">Indicates whether the client supports prompt completion instead of just chat completion. Default is false.</param>
    /// <param name="providerName">
    /// The provider profile's name, carried so a failure can be attributed to the provider that
    /// produced it when reported to <see cref="InferenceProviderMonitor"/>. Optional: a client built
    /// without a profile (tests, ad-hoc callers) reports as "unknown".
    /// </param>
    /// <param name="routingPolicy">Optional adapter-neutral gateway routing policy.</param>
    /// <param name="protocol">The provider protocol used to encode the request.</param>
    /// <param name="supportsResponseCompletion">Whether the provider supports the Responses completion endpoint.</param>
    /// <param name="supportsGuidance">Whether the provider supports constrained output guidance.</param>
    /// <param name="defaultGuidanceType">The optional provider-default guidance mode.</param>
    /// <param name="defaultGuidanceString">The optional provider-default guidance schema or expression.</param>
    /// <param name="jsonSchemaMode">Selects strict JSON schema or JSON object guidance.</param>
    /// <param name="apiVersionPath">The optional API version path prepended to provider endpoints.</param>
    /// <param name="httpClientOverride">An optional caller-owned HTTP client.</param>
    public InferClient(
        string apiUrl,
        string apiKey = "",
        Protocol protocol = Protocol.vLLM,
        string defaultModel = "mistralai/Mistral-7B-Instruct-v0.1",
        int timeoutSeconds = 100,
        int delayBetweenRequestsMs = 0,
        int retryAttemptLimit = 5,
        int retryInitialDelaySeconds = 5,
        int simultaneousRequests = 10,
        bool supportsCompletion = false,
        bool supportsResponseCompletion = false,
        bool supportsGuidance = false,
        GuidanceType? defaultGuidanceType = GuidanceType.Disabled,
        string? defaultGuidanceString = null,
        JsonSchemaMode jsonSchemaMode = JsonSchemaMode.JsonSchema,
        string? apiVersionPath = null,
        HttpClient? httpClientOverride = null,
        string providerName = "",
        ProviderRoutingPolicy? routingPolicy = null)
    {
        // Normalize the OpenAI-style endpoint version segment: null/unset keeps the standard "v1";
        // "none" (or an explicit empty value) removes the segment entirely for hosts whose base URL
        // already carries the full version path (e.g. Z.ai's /api/paas/v4/).
        string normalizedVersionPath = (apiVersionPath ?? "v1").Trim().Trim('/');
        if (normalizedVersionPath.Equals("none", StringComparison.OrdinalIgnoreCase))
            normalizedVersionPath = string.Empty;

        // Create configuration
        _config = new InferClientConfig
        {
            ApiUrl = apiUrl,
            ApiKey = apiKey,
            UseApiKey = !string.IsNullOrEmpty(apiKey),
            Protocol = protocol,
            DefaultModel = defaultModel,
            TimeoutSeconds = timeoutSeconds,
            DelayBetweenRequestsMs = delayBetweenRequestsMs,
            RetryAttemptLimit = retryAttemptLimit,
            RetryInitialDelaySeconds = retryInitialDelaySeconds,
            SimultaneousRequests = simultaneousRequests,
            SupportsCompletion = supportsCompletion,
            SupportsResponseCompletion = supportsResponseCompletion,
            SupportsGuidance = supportsGuidance,
            DefaultGuidanceType = defaultGuidanceType,
            DefaultGuidanceString = defaultGuidanceString,
            JsonSchemaMode = jsonSchemaMode,
            ApiVersionPath = normalizedVersionPath,
            ProviderName = providerName,
            RoutingPolicy = routingPolicy,
            InactivityTimeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 60
        };
        
        // Create shared resources
        _clientSemaphore = new SemaphoreSlim(simultaneousRequests);

        // HTTP Client Setup
        apiUrl = apiUrl.TrimEnd('/') + "/";
        
        if (apiUrl.EndsWith("v1/chat/completions"))
            throw new Exception("Please remove v1/chat/completions from the end of API URL");
        
        if (apiUrl.EndsWith("v1/completions"))
            throw new Exception("Please remove v1/completions from the end of API URL"); 
        
        if (apiUrl.EndsWith("v1/responses"))
            throw new Exception("Please remove v1/responses from the end of API URL");
        
        // Use provided HttpClient if available (for testing), otherwise create a new one with
        // PooledConnectionLifetime so long-lived clients respect DNS changes without socket exhaustion.
        _httpClient = httpClientOverride ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        }) { BaseAddress = new Uri(apiUrl) };
        if (_httpClient.BaseAddress is null)
        {
            _httpClient.BaseAddress = new Uri(apiUrl);
        }
        if (!_httpClient.DefaultRequestHeaders.Contains("Accept"))
        {
            _httpClient.DefaultRequestHeaders.Add("Accept", "application/json");
        }
        //_client.DefaultRequestHeaders.Add("Content-Type", "application/json");
        if (_config.UseApiKey)
        {
            if (_config.Protocol == Protocol.Gemini)
            {
                // Gemini (Google Generative Language API) authenticates via the x-goog-api-key
                // header. Sending the key in a header keeps it out of the request URL, where it
                // could otherwise leak through proxy logs, server access logs, and browser history.
                if (!_httpClient.DefaultRequestHeaders.Contains("x-goog-api-key"))
                    _httpClient.DefaultRequestHeaders.Add("x-goog-api-key", _config.ApiKey);
            }
            else if (_config.Protocol == Protocol.Claude)
            {
                // Anthropic uses x-api-key header, requires anthropic-version, and supports
                // server-side refusal fallback routing via the refusal-fallback beta header.
                if (!_httpClient.DefaultRequestHeaders.Contains("x-api-key"))
                    _httpClient.DefaultRequestHeaders.Add("x-api-key", _config.ApiKey);
                if (!_httpClient.DefaultRequestHeaders.Contains("anthropic-version"))
                    _httpClient.DefaultRequestHeaders.Add("anthropic-version", "2023-06-01");
                if (!_httpClient.DefaultRequestHeaders.Contains("anthropic-beta"))
                    _httpClient.DefaultRequestHeaders.Add("anthropic-beta", Revi.ToolUse.ClaudePayloads.RefusalFallbackBeta);
            }
            else if (!_httpClient.DefaultRequestHeaders.Contains("Authorization"))
            {
                _httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {_config.ApiKey}");
            }
        }
        // Enforce timeouts per call via scoped inactivity/body CancellationTokenSources rather than
        // HttpClient.Timeout, so provider timeout-seconds never undercuts a larger per-call inactivity timeout.
        _httpClient.Timeout = Timeout.InfiniteTimeSpan;
        
        // Initialize components with shared dependencies
        _rateLimiter = new RateLimiter(delayBetweenRequestsMs);
        _payloadTransformer = new PayloadTransformer(_config);
        
        _inferenceHttpClient = new InferenceHttpClient(
            _config, 
            _clientSemaphore, 
            _rateLimiter, 
            _payloadTransformer, 
            _httpClient);
        
        _streamingProcessor = new StreamingProcessor(
            _config,
            _clientSemaphore,
            _rateLimiter,
            _payloadTransformer,
            _httpClient);

    }
    #endregion

    /// <summary>
    /// Builds an OpenAI-style endpoint path with the configured version segment ("v1/chat/completions"
    /// by default, or just "chat/completions" when the provider's base URL already carries the version,
    /// e.g. Z.ai's /api/paas/v4/).
    /// </summary>
    /// <param name="path">The endpoint path without a version segment (e.g. "chat/completions").</param>
    /// <returns>The endpoint path to resolve against the client's base address.</returns>
    private string OpenAiEndpoint(string path) =>
        string.IsNullOrEmpty(_config.ApiVersionPath) ? path : _config.ApiVersionPath + "/" + path;

    /// <summary>
    /// Resolves the protocol-specific relative endpoint path for prompt/chat, streaming/non-streaming requests.
    /// </summary>
    private string ResolveEndpoint(string model, bool isChat, bool isStreaming)
    {
        if (_config.Protocol == Protocol.Gemini)
            return isStreaming
                ? $"v1beta/models/{model}:streamGenerateContent?alt=sse"
                : $"v1beta/models/{model}:generateContent";
        if (_config.Protocol == Protocol.Claude)
            return "v1/messages";
        return OpenAiEndpoint(isChat ? "chat/completions" : "completions");
    }

    private int DefaultInactivityTimeoutSeconds =>
        _config.TimeoutSeconds > 0 ? _config.TimeoutSeconds : _config.InactivityTimeoutSeconds;

    /// <summary>
    /// Opens a native tool-use chat client on this provider's connection. Only the Claude protocol
    /// supports it today; other protocols throw <see cref="NotSupportedException"/>.
    /// </summary>
    /// <returns>A client sharing this provider's base address, key and provider name.</returns>
    public Revi.ToolUse.ToolChatClient CreateToolChat()
    {
        if (_config.Protocol != Protocol.Claude)
            throw new NotSupportedException($"Native tool use is implemented for the Claude protocol only; this client uses {_config.Protocol}.");
        if (!_config.UseApiKey)
            throw new InvalidOperationException("The provider has no API key.");
        return new Revi.ToolUse.ToolChatClient(
            Revi.ToolUse.ClaudeAuth.ApiKey(_config.ApiKey),
            new Revi.ToolUse.ToolChatClientOptions
            {
                BaseAddress = _httpClient.BaseAddress ?? new Uri(_config.ApiUrl.TrimEnd('/') + "/"),
                ProviderName = string.IsNullOrEmpty(_config.ProviderName) ? "anthropic" : _config.ProviderName,
                RetryAttemptLimit = _config.RetryAttemptLimit,
                RetryInitialDelay = TimeSpan.FromSeconds(Math.Max(1, _config.RetryInitialDelaySeconds)),
                InactivityTimeout = TimeSpan.FromSeconds(Math.Max(1, _config.InactivityTimeoutSeconds))
            });
    }
    
    
    // ==========
    //  Disposal
    // ==========
    
    #region Disposal
    /// <summary>
    /// Disposes the HttpClient instance and internal synchronization primitives. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _httpClient?.Dispose();
        _inferenceHttpClient?.Dispose();
        _streamingProcessor?.Dispose();
        _clientSemaphore?.Dispose();
        _rateLimiter?.Dispose();
    }
    #endregion

    
    // ===================
    //  Prompt Completion
    // ===================
    
    #region Prompt Completion

    /// <summary>
    /// Generates a text completion based on the provided prompt and optional parameters using the specified AI model.
    /// </summary>
    /// <param name="prompt">The input text that serves as the prompt for the completion generation.</param>
    /// <param name="model">The model to be used for generating the completion. If set to "default", the default model configured for the client is used.</param>
    /// <param name="temperature">Controls the randomness of the output. Higher values generate more creative responses, while lower values yield more focused responses. Optional.</param>
    /// <param name="topP">Limits the sampling to a subset of the most likely tokens where the sum of their probabilities is greater than the specified threshold. Optional.</param>
    /// <param name="topK">Limits the sampling to the top K most probable tokens. Optional.</param>
    /// <param name="bestOf">Generates multiple completions server-side and returns the one with the highest log-probability per token. Optional.</param>
    /// <param name="maxTokens">Specifies the maximum number of tokens to generate in the completion. Optional.</param>
    /// <param name="frequencyPenalty">Applies a penalty to discourage repeated phrases or tokens based on their frequency in the completion. Optional.</param>
    /// <param name="presencePenalty">Applies a penalty to encourage the inclusion of new tokens not already in the text. Optional.</param>
    /// <param name="stopSequences">An array of strings where the completion generation stops if any of the specified sequences is encountered. Optional.</param>
    /// <param name="guidanceType">Specifies the type of guidance to apply during completion generation, if applicable. Default is Disabled.</param>
    /// <param name="guidanceString">Specifies a guidance configuration string, if applicable, for AI-generated results. Optional.</param>
    /// <param name="cancellationToken">Token to observe cancellation requests, allowing the operation to be aborted. Default is none.</param>
    /// <returns>Returns a <see cref="CompletionResult"/> containing the generated text completion and related information.</returns>
    /// <exception cref="Exception">Throws an exception if the client does not support prompt completion.</exception>
    /// <param name="minP">The optional minimum-probability sampling threshold.</param>
    /// <param name="maxTokenType">Selects how the output token budget is interpreted.</param>
    /// <param name="repetitionPenalty">The optional penalty for repeated tokens.</param>
    /// <param name="useSearchGrounding">Whether provider-native search grounding is requested.</param>
    /// <param name="geminiSafetyThreshold">The optional Gemini safety threshold.</param>
    /// <param name="thinking">The optional provider reasoning configuration.</param>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    public async Task<CompletionResult> GenerateAsync(
        string prompt,
        string model = "default",
        float? temperature = null,
        int? topK = null,
        float? topP = null,
        float? minP = null,
        int? bestOf = null,
        MaxTokenType? maxTokenType = null,
        int? maxTokens = null,
        float? frequencyPenalty = null,
        float? presencePenalty = null,
        float? repetitionPenalty = null,
        string[]? stopSequences = null,
        GuidanceType? guidanceType = GuidanceType.Disabled,
        string? guidanceString = null,
        bool? useSearchGrounding = null,
        string? geminiSafetyThreshold = null,
        string? thinking = null,
        CancellationToken cancellationToken = default,
        int? inactivityTimeoutSeconds = null)
    {
        if (_config.SupportsCompletion is false)
            throw new Exception("Attempting prompt completion on provider that does not support it");

        model = model == "default" ? _config.DefaultModel : model;
        Dictionary<string, object> parameters = new Dictionary<string, object>
        {
            { "model", model },
            { "prompt", prompt }
        };

        _payloadTransformer.AddOptionalParameters(
            parameters,
            temperature,
            topK,
            topP,
            minP,
            bestOf,
            maxTokenType,
            maxTokens,
            frequencyPenalty,
            presencePenalty,
            repetitionPenalty,
            stopSequences,
            guidanceType,
            guidanceString,
            useSearchGrounding,
            thinking,
            geminiSafetyThreshold);
        
        // Use appropriate endpoint based on protocol
        string endpoint = ResolveEndpoint(model, isChat: false, isStreaming: false);

        CompletionResult result;
        string? payloadDebug = Util.IsDumpEnabled
            ? $"'''\n{JsonConvert.SerializeObject(parameters, Formatting.Indented)}\n'''"
            : null;
        
        try
        {
            Dictionary<string, string> serverResponse = await _inferenceHttpClient.ExecuteRequest(endpoint, parameters, cancellationToken, inactivityTimeoutSeconds ?? DefaultInactivityTimeoutSeconds);
            result = BuildResponse(prompt, serverResponse);
        }

        // Dump error message if an exception occurred
        catch (Exception e)
        {
            string redactedUrl = Util.RedactSecrets(_httpClient.BaseAddress + endpoint);
            if (payloadDebug is not null)
            {
                string errorMessage = $"### ReviDotNet.GenerateAsync() Error Generating Completion\n" +
                                     $"# URL\n{redactedUrl}\n\n" +
                                     $"# Payload\n{payloadDebug}\n\n" +
                                     $"# Exception\n{e.Message}\n\n";
                Util.Log(errorMessage);
                await Util.DumpLog(errorMessage, "ic-generate-prompt-error");
            }
            else
            {
                Util.Log($"ReviDotNet.GenerateAsync() Error Generating Completion ({redactedUrl}): {e.Message}");
            }
            throw;
        }
        
        // Dump successful logging only when debug dumping is enabled
        if (payloadDebug is not null)
        {
            string responseDebug = $"'''\n{JsonConvert.SerializeObject(result, Formatting.Indented)}\n'''";
            string dumpMessage = $"### ReviDotNet.GenerateAsync() Prompt Completion\n" +
                                 $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                 $"# Payload\n{payloadDebug}\n\n" +
                                 $"# Response\n{responseDebug}\n\n";
            await Util.DumpLog(dumpMessage, "ic-generate-prompt");
        }
        
        return result;
    }
    
    /// <summary>
    /// This method processes the server response and creates a Response object.
    /// </summary>
    /// <param name="prompt">The prompt used as input to the inference.</param>
    /// <param name="serverResponse">The response received from the server.</param>
    /// <returns>A CompletionResponse object containing the processed response.</returns>
    private CompletionResult BuildResponse(string prompt, Dictionary<string, string> serverResponse)
    {
        // This method processes the server response and creates a Response object
        List<string> outputs = new List<string>();
        string selected = serverResponse.GetValueOrDefault("text", "");
        string finishReason = serverResponse.GetValueOrDefault("finish_reason", "");
        int? inputTokens = serverResponse.TryGetValue("input_tokens", out string? itStr) && int.TryParse(itStr, out int itVal) ? itVal : null;
        int? cacheCreationInputTokens = serverResponse.TryGetValue("cache_creation_input_tokens", out string? ccitStr) && int.TryParse(ccitStr, out int ccitVal) ? ccitVal : null;
        int? cacheReadInputTokens = serverResponse.TryGetValue("cache_read_input_tokens", out string? critStr) && int.TryParse(critStr, out int critVal) ? critVal : null;
        int? outputTokens = serverResponse.TryGetValue("output_tokens", out string? otStr) && int.TryParse(otStr, out int otVal) ? otVal : null;
        string? model = serverResponse.TryGetValue("model", out string? m) && !string.IsNullOrEmpty(m) ? m : null;
        string? thinking = serverResponse.TryGetValue("thinking", out string? th) && !string.IsNullOrEmpty(th) ? th : null;

        outputs.Add(selected);

        return new CompletionResult
        {
            FullPrompt = prompt,
            Outputs = outputs,
            Selected = selected,
            FinishReason = finishReason,
            InputTokens = inputTokens,
            CacheCreationInputTokens = cacheCreationInputTokens,
            CacheReadInputTokens = cacheReadInputTokens,
            OutputTokens = outputTokens,
            Model = model,
            Thinking = thinking
        };
    }
    #endregion
    
    
    // =================
    //  Chat Completion
    // =================
    
    #region Chat Completion

    /// <summary>
    /// Generates a chat completion response asynchronously based on the provided input messages and optional configuration parameters.
    /// </summary>
    /// <param name="messages">A list of messages constituting the conversation input for the AI model.</param>
    /// <param name="model">The identifier of the AI model to use. If not specified, the default model is used.</param>
    /// <param name="temperature">The sampling temperature parameter that affects randomness in the response. Higher values yield more random outputs.</param>
    /// <param name="topP">The top-p sampling parameter that limits the response to the smallest set of tokens with a cumulative probability ≥ topP.</param>
    /// <param name="topK">The top-k sampling parameter that limits the response to the k most probable next tokens.</param>
    /// <param name="bestOf">The number of best completions to consider. The highest-ranking result is returned.</param>
    /// <param name="maxTokens">The maximum number of tokens allowed in the response.</param>
    /// <param name="frequencyPenalty">The penalty applied to reduce the likelihood of token repetition.</param>
    /// <param name="presencePenalty">The penalty applied to encourage the inclusion of new tokens in the response.</param>
    /// <param name="stopSequences">An array of strings that, if generated, will halt further output generation.</param>
    /// <param name="guidanceType">The type of guidance to apply when generating responses. Default is <see cref="GuidanceType.Disabled"/>.</param>
    /// <param name="guidanceString">Additional guidance instructions for customizing the behavior of the AI model during generation.</param>
    /// <param name="cancellationToken">A cancellation token to observe for cancellation requests during execution.</param>
    /// <returns>A task that represents the asynchronous operation and resolves with a <see cref="CompletionResult"/> containing the generated output.</returns>
    /// <param name="minP">The optional minimum-probability sampling threshold.</param>
    /// <param name="maxTokenType">Selects how the output token budget is interpreted.</param>
    /// <param name="repetitionPenalty">The optional penalty for repeated tokens.</param>
    /// <param name="useSearchGrounding">Whether provider-native search grounding is requested.</param>
    /// <param name="geminiSafetyThreshold">The optional Gemini safety threshold.</param>
    /// <param name="thinking">The optional provider reasoning configuration.</param>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    public async Task<CompletionResult> GenerateAsync(
        List<Message> messages,
        string model = "default",
        float? temperature = null,
        int? topK = null,
        float? topP = null,
        float? minP = null,
        int? bestOf = null,
        MaxTokenType? maxTokenType = null,
        int? maxTokens = null,
        float? frequencyPenalty = null,
        float? presencePenalty = null,
        float? repetitionPenalty = null,
        string[]? stopSequences = null,
        GuidanceType? guidanceType = GuidanceType.Disabled,
        string? guidanceString = null,
        bool? useSearchGrounding = null,
        string? geminiSafetyThreshold = null,
        string? thinking = null,
        CancellationToken cancellationToken = default,
        int? inactivityTimeoutSeconds = null)
    {
        model = model == "default" ? _config.DefaultModel : model;
        Dictionary<string, object> parameters = new Dictionary<string, object>
        {
            { "model", model },
            { "messages", messages }
        };

        // Add optional parameters if they are not null
        _payloadTransformer.AddOptionalParameters(
            parameters,
            temperature,
            topK,
            topP,
            minP,
            bestOf,
            maxTokenType,
            maxTokens,
            frequencyPenalty,
            presencePenalty,
            repetitionPenalty,
            stopSequences,
            guidanceType,
            guidanceString,
            useSearchGrounding,
            thinking,
            geminiSafetyThreshold);

        string endpoint = ResolveEndpoint(model, isChat: true, isStreaming: false);

        CompletionResult result;
        string? payloadDebug = Util.IsDumpEnabled
            ? $"'''\n{JsonConvert.SerializeObject(parameters, Formatting.Indented)}\n'''"
            : null;

        try
        {
            Dictionary<string, string> serverResponse = await _inferenceHttpClient.ExecuteRequest(endpoint, parameters, cancellationToken, inactivityTimeoutSeconds ?? DefaultInactivityTimeoutSeconds);
            result = BuildResponse(messages, serverResponse);
        }
        
        // Dump error message if exception occurred
        catch (Exception e)
        {
            string redactedUrl = Util.RedactSecrets(_httpClient.BaseAddress + endpoint);
            if (payloadDebug is not null)
            {
                string errorMessage = $"### ReviDotNet.GenerateAsync() Error Generating Chat Completion\n" +
                                      $"# URL\n{redactedUrl}\n\n" +
                                      $"# Payload\n{payloadDebug}\n\n" +
                                      $"# Exception\n{e.Message}\n\n";
                Util.Log(errorMessage);
                await Util.DumpLog(errorMessage, "ic-generate-chat-error");
            }
            else
            {
                Util.Log($"ReviDotNet.GenerateAsync() Error Generating Chat Completion ({redactedUrl}): {e.Message}");
            }
            throw;
        }

        // Dump successful logging only when debug dumping is enabled
        if (payloadDebug is not null)
        {
            string responseDebug = $"'''\n{JsonConvert.SerializeObject(result, Formatting.Indented)}\n'''";
            string dumpMessage = $"### ReviDotNet.GenerateAsync() Chat Completion\n" +
                                 $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                 $"# Payload\n{payloadDebug}\n\n" +
                                 $"# Response\n{responseDebug}\n\n";
            await Util.DumpLog(dumpMessage, "ic-generate-chat");
        }
        
        return result;
    }
    
    /// <summary>
    /// This method processes the server response and creates a Response object.
    /// </summary>
    /// <param name="messages">The list of messages.</param>
    /// <param name="serverResponse">The response received from the server.</param>
    /// <returns>A Response object containing the processed response.</returns>
    private CompletionResult BuildResponse(List<Message> messages, Dictionary<string, string> serverResponse)
    {
        string fullPrompt = JsonConvert.SerializeObject(messages, Formatting.Indented);
        return BuildResponse(fullPrompt, serverResponse);
    }
    #endregion


    // ======================
    //  Responses Completion
    // ======================

    #region Responses Completion
    /// <summary>
    /// Generates a Responses API completion using a list of response items.
    /// </summary>
    /// <param name="items">The list of response items to send as input to the Responses API.</param>
    /// <param name="model">The identifier of the AI model to use. If not specified, the default model is used.</param>
    /// <param name="temperature">The sampling temperature parameter that affects randomness in the response. Higher values yield more random outputs.</param>
    /// <param name="topP">The top-p sampling parameter that limits the response to the smallest set of tokens with a cumulative probability ≥ topP.</param>
    /// <param name="topK">The top-k sampling parameter that limits the response to the k most probable next tokens.</param>
    /// <param name="bestOf">The number of best completions to consider. The highest-ranking result is returned.</param>
    /// <param name="maxTokens">The maximum number of tokens allowed in the response.</param>
    /// <param name="frequencyPenalty">The penalty applied to reduce the likelihood of token repetition.</param>
    /// <param name="presencePenalty">The penalty applied to encourage the inclusion of new tokens in the response.</param>
    /// <param name="stopSequences">An array of strings that, if generated, will halt further output generation.</param>
    /// <param name="guidanceType">The type of guidance to apply when generating responses. Default is <see cref="GuidanceType.Disabled"/>.</param>
    /// <param name="guidanceString">Additional guidance instructions for customizing the behavior of the AI model during generation.</param>
    /// <param name="cancellationToken">A cancellation token to observe for cancellation requests during execution.</param>
    /// <param name="inactivityTimeoutSeconds">Optional inactivity timeout in seconds for the request.</param>
    /// <returns>A task that represents the asynchronous operation and resolves with a <see cref="CompletionResult"/> containing the generated output.</returns>
    /// <exception cref="Exception">Throws an exception if the provider does not support the Responses API.</exception>
    /// <param name="minP">The optional minimum-probability sampling threshold.</param>
    /// <param name="maxTokenType">Selects how the output token budget is interpreted.</param>
    /// <param name="repetitionPenalty">The optional penalty for repeated tokens.</param>
    /// <param name="useSearchGrounding">Whether provider-native search grounding is requested.</param>
    /// <param name="geminiSafetyThreshold">The optional Gemini safety threshold.</param>
    /// <param name="thinking">The optional provider reasoning configuration.</param>
    public async Task<CompletionResult> GenerateAsync(
        List<Item> items,
        string model = "default",
        float? temperature = null,
        int? topK = null,
        float? topP = null,
        float? minP = null,
        int? bestOf = null,
        MaxTokenType? maxTokenType = null,
        int? maxTokens = null,
        float? frequencyPenalty = null,
        float? presencePenalty = null,
        float? repetitionPenalty = null,
        string[]? stopSequences = null,
        GuidanceType? guidanceType = GuidanceType.Disabled,
        string? guidanceString = null,
        bool? useSearchGrounding = null,
        string? geminiSafetyThreshold = null,
        string? thinking = null,
        CancellationToken cancellationToken = default,
        int? inactivityTimeoutSeconds = null)
    {
        if (!_config.Protocol.UsesOpenAiResponsesApi() || _config.SupportsResponseCompletion is false)
        {
            throw new Exception("Attempting Responses API completion on provider that does not support it");
        }

        model = model == "default" ? _config.DefaultModel : model;
        Dictionary<string, object> parameters = new Dictionary<string, object>
        {
            { "model", model },
            { "input", items }
        };

        _payloadTransformer.AddOptionalParameters(
            parameters,
            temperature,
            topK,
            topP,
            minP,
            bestOf,
            maxTokenType,
            maxTokens,
            frequencyPenalty,
            presencePenalty,
            repetitionPenalty,
            stopSequences,
            guidanceType,
            guidanceString,
            useSearchGrounding,
            thinking,
            geminiSafetyThreshold);

        // The Responses API rejects the Chat-Completions response_format parameter — structured
        // output lives under text.format there. Rewrite before sending.
        PayloadTransformer.ConvertResponseFormatForResponsesApi(parameters);

        string endpoint = OpenAiEndpoint("responses");

        CompletionResult result;
        string? payloadDebug = Util.IsDumpEnabled
            ? $"'''\n{JsonConvert.SerializeObject(parameters, Formatting.Indented)}\n'''"
            : null;

        try
        {
            Dictionary<string, string> serverResponse = await _inferenceHttpClient.ExecuteRequest(endpoint, parameters, cancellationToken, inactivityTimeoutSeconds ?? DefaultInactivityTimeoutSeconds);
            result = BuildResponse(items, serverResponse);
        }
        catch (Exception e)
        {
            string redactedUrl = Util.RedactSecrets(_httpClient.BaseAddress + endpoint);
            if (payloadDebug is not null)
            {
                string errorMessage = $"### ReviDotNet.GenerateAsync() Error Generating Responses Completion\n" +
                                      $"# URL\n{redactedUrl}\n\n" +
                                      $"# Payload\n{payloadDebug}\n\n" +
                                      $"# Exception\n{e.Message}\n\n";
                Util.Log(errorMessage);
                await Util.DumpLog(errorMessage, "ic-generate-responses-error");
            }
            else
            {
                Util.Log($"ReviDotNet.GenerateAsync() Error Generating Responses Completion ({redactedUrl}): {e.Message}");
            }
            throw;
        }

        if (payloadDebug is not null)
        {
            string responseDebug = $"'''\n{JsonConvert.SerializeObject(result, Formatting.Indented)}\n'''";
            string dumpMessage = $"### ReviDotNet.GenerateAsync() Responses Completion\n" +
                                 $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                 $"# Payload\n{payloadDebug}\n\n" +
                                 $"# Response\n{responseDebug}\n\n";
            await Util.DumpLog(dumpMessage, "ic-generate-responses");
        }

        return result;
    }

    /// <summary>
    /// This method processes the server response and creates a Response object.
    /// </summary>
    /// <param name="items">The list of response items.</param>
    /// <param name="serverResponse">The response received from the server.</param>
    /// <returns>A Response object containing the processed response.</returns>
    private CompletionResult BuildResponse(List<Item> items, Dictionary<string, string> serverResponse)
    {
        string fullPrompt = JsonConvert.SerializeObject(items, Formatting.Indented);
        return BuildResponse(fullPrompt, serverResponse);
    }
    #endregion


    // ==================
    //  Prompt Streaming
    // ==================
    
    #region Prompt Streaming
    /// <summary>
    /// Generates a streaming text completion based on the provided prompt and optional parameters using the specified AI model.
    /// </summary>
    /// <param name="prompt">The input text that serves as the prompt for the completion generation.</param>
    /// <param name="model">The model to be used for generating the completion. If set to "default", the default model configured for the client is used.</param>
    /// <param name="temperature">Controls the randomness of the output. Higher values generate more creative responses, while lower values yield more focused responses. Optional.</param>
    /// <param name="topP">Limits the sampling to a subset of the most likely tokens where the sum of their probabilities is greater than the specified threshold. Optional.</param>
    /// <param name="topK">Limits the sampling to the top K most probable tokens. Optional.</param>
    /// <param name="bestOf">Generates multiple completions server-side and returns the one with the highest log-probability per token. Optional.</param>
    /// <param name="maxTokens">Specifies the maximum number of tokens to generate in the completion. Optional.</param>
    /// <param name="frequencyPenalty">Applies a penalty to discourage repeated phrases or tokens based on their frequency in the completion. Optional.</param>
    /// <param name="presencePenalty">Applies a penalty to encourage the inclusion of new tokens not already in the text. Optional.</param>
    /// <param name="stopSequences">An array of strings where the completion generation stops if any of the specified sequences is encountered. Optional.</param>
    /// <param name="guidanceType">Specifies the type of guidance to apply during completion generation, if applicable. Default is Disabled.</param>
    /// <param name="guidanceString">Specifies a guidance configuration string, if applicable, for AI-generated results. Optional.</param>
    /// <param name="cancellationToken">Token to observe cancellation requests, allowing the operation to be aborted. Default is none.</param>
    /// <returns>Returns an async enumerable that yields streaming text chunks as they are generated.</returns>
    /// <exception cref="Exception">Throws an exception if the client does not support prompt completion.</exception>
    /// <param name="minP">The optional minimum-probability sampling threshold.</param>
    /// <param name="maxTokenType">Selects how the output token budget is interpreted.</param>
    /// <param name="repetitionPenalty">The optional penalty for repeated tokens.</param>
    /// <param name="useSearchGrounding">Whether provider-native search grounding is requested.</param>
    /// <param name="geminiSafetyThreshold">The optional Gemini safety threshold.</param>
    /// <param name="thinking">The optional provider reasoning configuration.</param>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    public StreamingResult<string> GenerateStreamAsync(
        string prompt,
        string model = "default",
        float? temperature = null,
        int? topK = null,
        float? topP = null,
        float? minP = null,
        int? bestOf = null,
        MaxTokenType? maxTokenType = null,
        int? maxTokens = null,
        float? frequencyPenalty = null,
        float? presencePenalty = null,
        float? repetitionPenalty = null,
        string[]? stopSequences = null,
        GuidanceType? guidanceType = GuidanceType.Disabled,
        string? guidanceString = null,
        bool? useSearchGrounding = null,
        string? geminiSafetyThreshold = null,
        string? thinking = null,
        CancellationToken cancellationToken = default,
        int? inactivityTimeoutSeconds = null)
    {
        if (_config.SupportsCompletion is false)
        {
            string errorMessage = $"### ReviDotNet.GenerateStreamAsync() Error - Prompt Streaming Not Supported\n" +
                                 $"# Error\nAttempting prompt completion on provider that does not support it\n\n";
            Util.Log(errorMessage);
            if (Util.IsDumpEnabled)
                _ = Task.Run(async () => await Util.DumpLog(errorMessage, "ic-stream-prompt-error"));
            throw new Exception("Attempting prompt completion on provider that does not support it");
        }

        model = model == "default" ? _config.DefaultModel : model;
        var parameters = new Dictionary<string, object>
        {
            { "model", model },
            { "prompt", prompt },
            { "stream", true }
        };

        _payloadTransformer.AddOptionalParameters(
            parameters,
            temperature,
            topK,
            topP,
            minP,
            bestOf,
            maxTokenType,
            maxTokens,
            frequencyPenalty,
            presencePenalty,
            repetitionPenalty,
            stopSequences,
            guidanceType,
            guidanceString,
            useSearchGrounding,
            thinking,
            geminiSafetyThreshold);
        
        // Use appropriate endpoint based on protocol
        string endpoint = ResolveEndpoint(model, isChat: false, isStreaming: true);

        bool dumpEnabled = Util.IsDumpEnabled;
        string? payloadDebug = dumpEnabled
            ? $"'''\n{JsonConvert.SerializeObject(parameters, Formatting.Indented)}\n'''"
            : null;
        
        try
        {
            IAsyncEnumerable<string> streamingEnumerable = _streamingProcessor.ExecuteStreamingRequest(endpoint, parameters, cancellationToken, inactivityTimeoutSeconds ?? DefaultInactivityTimeoutSeconds);
            return _streamingProcessor.CreateStreamingResultWrapper(
                streamingEnumerable,
                cancellationToken,
                dumpEnabled
                    ? async (completion, fullResponse) =>
                    {
                        string completionMessage = $"### ReviDotNet.GenerateStreamAsync() Prompt Streaming - Completed\n" +
                                                 $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                                 $"# Payload\n{payloadDebug}\n\n" +
                                                 $"# Response\n'''\n{fullResponse}\n'''\n\n" +
                                                 $"# Completion Info\n{JsonConvert.SerializeObject(completion, Formatting.Indented)}\n\n";
                        await Util.DumpLog(completionMessage, "ic-stream-prompt");
                    }
                    : null,
                dumpEnabled
                    ? async (ex) =>
                    {
                        string errorMessage = $"### ReviDotNet.GenerateStreamAsync() Prompt Streaming - Error\n" +
                                             $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                             $"# Payload\n{payloadDebug}\n\n" +
                                             $"# Exception\n{ex.Message}\n\n";
                        await Util.DumpLog(errorMessage, "ic-stream-prompt-error");
                    }
                    : null);
        }
        catch (Exception e)
        {
            string redactedUrl = Util.RedactSecrets(_httpClient.BaseAddress + endpoint);
            if (payloadDebug is not null)
            {
                string errorMessage = $"### ReviDotNet.GenerateStreamAsync() Prompt Streaming - Setup Error\n" +
                                     $"# URL\n{redactedUrl}\n\n" +
                                     $"# Payload\n{payloadDebug}\n\n" +
                                     $"# Exception\n{e.Message}\n\n";
                Util.Log(errorMessage);
                _ = Task.Run(async () => await Util.DumpLog(errorMessage, "ic-stream-prompt-error"));
            }
            else
            {
                Util.Log($"ReviDotNet.GenerateStreamAsync() Prompt Streaming - Setup Error ({redactedUrl}): {e.Message}");
            }
            throw;
        }
    }
    #endregion
    
    
    // ================
    //  Chat Streaming
    // ================
    
    #region Chat Streaming
    /// <summary>
    /// Generates a streaming chat completion response asynchronously based on the provided input messages and optional configuration parameters.
    /// </summary>
    /// <param name="messages">A list of messages constituting the conversation input for the AI model.</param>
    /// <param name="model">The identifier of the AI model to use. If not specified, the default model is used.</param>
    /// <param name="temperature">The sampling temperature parameter that affects randomness in the response. Higher values yield more random outputs.</param>
    /// <param name="topP">The top-p sampling parameter that limits the response to the smallest set of tokens with a cumulative probability ≥ topP.</param>
    /// <param name="topK">The top-k sampling parameter that limits the response to the k most probable next tokens.</param>
    /// <param name="bestOf">The number of best completions to consider. The highest-ranking result is returned.</param>
    /// <param name="maxTokens">The maximum number of tokens allowed in the response.</param>
    /// <param name="frequencyPenalty">The penalty applied to reduce the likelihood of token repetition.</param>
    /// <param name="presencePenalty">The penalty applied to encourage the inclusion of new tokens in the response.</param>
    /// <param name="stopSequences">An array of strings that, if generated, will halt further output generation.</param>
    /// <param name="guidanceType">The type of guidance to apply when generating responses. Default is <see cref="GuidanceType.Disabled"/>.</param>
    /// <param name="guidanceString">Additional guidance instructions for customizing the behavior of the AI model during generation.</param>
    /// <param name="cancellationToken">A cancellation token to observe for cancellation requests during execution.</param>
    /// <returns>An async enumerable that yields streaming text chunks as they are generated.</returns>
    /// <param name="minP">The optional minimum-probability sampling threshold.</param>
    /// <param name="maxTokenType">Selects how the output token budget is interpreted.</param>
    /// <param name="repetitionPenalty">The optional penalty for repeated tokens.</param>
    /// <param name="useSearchGrounding">Whether provider-native search grounding is requested.</param>
    /// <param name="geminiSafetyThreshold">The optional Gemini safety threshold.</param>
    /// <param name="thinking">The optional provider reasoning configuration.</param>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    public StreamingResult<string> GenerateStreamAsync(
        List<Message> messages,
        string model = "default",
        float? temperature = null,
        int? topK = null,
        float? topP = null,
        float? minP = null,
        int? bestOf = null,
        MaxTokenType? maxTokenType = null,
        int? maxTokens = null,
        float? frequencyPenalty = null,
        float? presencePenalty = null,
        float? repetitionPenalty = null,
        string[]? stopSequences = null,
        GuidanceType? guidanceType = GuidanceType.Disabled,
        string? guidanceString = null,
        bool? useSearchGrounding = null,
        string? geminiSafetyThreshold = null,
        string? thinking = null,
        CancellationToken cancellationToken = default,
        int? inactivityTimeoutSeconds = null)
    {
        model = model == "default" ? _config.DefaultModel : model;
        var parameters = new Dictionary<string, object>
        {
            { "model", model },
            { "messages", messages },
            { "stream", true }
        };

        _payloadTransformer.AddOptionalParameters(
            parameters,
            temperature,
            topK,
            topP,
            minP,
            bestOf,
            maxTokenType,
            maxTokens,
            frequencyPenalty,
            presencePenalty,
            repetitionPenalty,
            stopSequences,
            guidanceType,
            guidanceString,
            useSearchGrounding,
            thinking,
            geminiSafetyThreshold);

        string endpoint = ResolveEndpoint(model, isChat: true, isStreaming: true);

        bool dumpEnabled = Util.IsDumpEnabled;
        string? payloadDebug = dumpEnabled
            ? $"'''\n{JsonConvert.SerializeObject(parameters, Formatting.Indented)}\n'''"
            : null;

        try
        {
            IAsyncEnumerable<string> streamingEnumerable = _streamingProcessor.ExecuteStreamingRequest(endpoint, parameters, cancellationToken, inactivityTimeoutSeconds ?? DefaultInactivityTimeoutSeconds);
            return _streamingProcessor.CreateStreamingResultWrapper(
                streamingEnumerable,
                cancellationToken,
                dumpEnabled
                    ? async (completion, fullResponse) =>
                    {
                        string completionMessage = $"### ReviDotNet.GenerateStreamAsync() Chat Streaming - Completed\n" +
                                                 $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                                 $"# Payload\n{payloadDebug}\n\n" +
                                                 $"# Response\n'''\n{fullResponse}\n'''\n\n" +
                                                 $"# Completion Info\n{JsonConvert.SerializeObject(completion, Formatting.Indented)}\n\n";
                        await Util.DumpLog(completionMessage, "ic-stream-chat");
                    }
                    : null,
                dumpEnabled
                    ? async (ex) =>
                    {
                        string errorMessage = $"### ReviDotNet.GenerateStreamAsync() Chat Streaming - Error\n" +
                                             $"# URL\n{Util.RedactSecrets(_httpClient.BaseAddress + endpoint)}\n\n" +
                                             $"# Payload\n{payloadDebug}\n\n" +
                                             $"# Exception\n{ex.Message}\n\n";
                        await Util.DumpLog(errorMessage, "ic-stream-chat-error");
                    }
                    : null);
        }
        catch (Exception ex)
        {
            string redactedUrl = Util.RedactSecrets(_httpClient.BaseAddress + endpoint);
            if (payloadDebug is not null)
            {
                string errorMessage = $"### ReviDotNet.GenerateStreamAsync() Chat Streaming - Setup Error\n" +
                                     $"# URL\n{redactedUrl}\n\n" +
                                     $"# Payload\n{payloadDebug}\n\n" +
                                     $"# Exception\n{ex.Message}\n\n";
                Util.Log(errorMessage);
                _ = Task.Run(async () => await Util.DumpLog(errorMessage, "ic-stream-chat-error"));
            }
            else
            {
                Util.Log($"ReviDotNet.GenerateStreamAsync() Chat Streaming - Setup Error ({redactedUrl}): {ex.Message}");
            }
            throw;
        }
    }
    #endregion
}
