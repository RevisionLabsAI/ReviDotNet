// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json;

namespace Revi;

internal class InferenceHttpClient : IDisposable
{
    private readonly InferClientConfig _config;
    private readonly SemaphoreSlim _clientSemaphore;
    private readonly RateLimiter _rateLimiter;
    private readonly PayloadTransformer _payloadTransformer;
    private readonly HttpClient _httpClient;

    public InferenceHttpClient(
        InferClientConfig config,
        SemaphoreSlim clientSemaphore,
        RateLimiter rateLimiter,
        PayloadTransformer payloadTransformer,
        HttpClient httpClient)
    {
        _config = config;
        _clientSemaphore = clientSemaphore;
        _rateLimiter = rateLimiter;
        _payloadTransformer = payloadTransformer;
        _httpClient = httpClient;
    }

    public void Dispose()
    {
        return;
    }
    
        /// <summary>
    /// Executes a request to the AI inference service with the specified payload and cancellation token.
    /// </summary>
    /// <param name="endpoint">The endpoint of the AI inference service.</param>
    /// <param name="payload">The payload to be sent to the AI inference service. It should contain the necessary parameters for the request.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the request.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains a dictionary of the response parameters.</returns>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    public async Task<Dictionary<string, string>> ExecuteRequest(
        string endpoint,
        Dictionary<string, object> payload,
        CancellationToken cancellationToken,
        int? inactivityTimeoutSeconds = null)
    {
        await _clientSemaphore.WaitAsync(cancellationToken);
        try
        {
            await _rateLimiter.EnsureRateLimit(cancellationToken);

            // Read before the protocol transform: the Gemini payload drops "model" (Gemini takes it
            // from the URL), so reading afterwards credited every Gemini call to the provider's
            // default model.
            string modelName = ModelNameOf(payload);
            // Handle protocol-specific payload transformation
            if (_config.Protocol == Protocol.Gemini)
            {
                payload = _payloadTransformer.TransformToGeminiPayload(payload);
                // The Gemini API key travels in the x-goog-api-key header (configured on the
                // shared HttpClient in the InferClient ctor), never in the request URL.
            }
            else if (_config.Protocol == Protocol.Claude)
            {
                payload = _payloadTransformer.TransformToClaudePayload(payload);
            }

            string body = JsonConvert.SerializeObject(payload);
            int defaultInactivity = _config.TimeoutSeconds > 0 ? _config.TimeoutSeconds : _config.InactivityTimeoutSeconds;
            return await MakeRequestAsync(endpoint, body, cancellationToken, inactivityTimeoutSeconds ?? defaultInactivity, modelName);
        }
        finally
        {
            _clientSemaphore.Release();
        }
    }

    /// <summary>
    /// Sends an asynchronous HTTP POST request to the specified API endpoint with the given content.
    /// Implements a retry mechanism with exponential back-off in case of failures.
    /// </summary>
    /// <param name="endpoint">The API endpoint to which the request is sent.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the operation.</param>
    /// <returns>A dictionary object containing the parsed key-value pairs from the API response.</returns>
    /// <remarks>
    /// If the request fails due to reasons such as a non-success status code, the method retries with an exponential back-off
    /// delay until the maximum retry limit is reached. An exception is thrown if all retry attempts fail.
    /// </remarks>
    /// <param name="body">The serialized JSON request body.</param>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    /// <param name="modelName">The model identifier used for routing and reporting.</param>
    private async Task<Dictionary<string, string>> MakeRequestAsync(
        string endpoint,
        string body,
        CancellationToken cancellationToken,
        int? inactivityTimeoutSeconds = null,
        string? modelName = null)
    {
        modelName ??= _config.DefaultModel;
        int attempt = 0;
        int defaultInactivity = _config.TimeoutSeconds > 0 ? _config.TimeoutSeconds : _config.InactivityTimeoutSeconds;
        TimeSpan inactivity = TimeSpan.FromSeconds(Math.Max(1, inactivityTimeoutSeconds ?? defaultInactivity));
        // Allow slower response bodies while still preventing half-closed chunked responses from hanging forever.
        TimeSpan bodyReadTimeout = TimeSpan.FromSeconds(Math.Max(inactivity.TotalSeconds * 2, inactivity.TotalSeconds + 2));
        // Used only for logging/diagnostics below, never for the actual request (that uses `endpoint`).
        // Redact defensively: the Gemini key now travels in a header rather than the URL, but any
        // secret-bearing query parameter must still never reach a log sink.
        string uri = Util.RedactSecrets((_httpClient.BaseAddress?.ToString() ?? string.Empty) + endpoint);

        while (true)
        {
            try
            {
                // Build request and content fresh each attempt to avoid disposed content reuse
                using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };

                HttpResponseMessage response;
                using (CancellationTokenSource sendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    sendCts.CancelAfter(inactivity);
                    Task<HttpResponseMessage> sendTask = _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, sendCts.Token);
                    try
                    {
                        response = await sendTask.WaitAsync(sendCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        _ = sendTask.ContinueWith(
                            static t => t.Result.Dispose(),
                            CancellationToken.None,
                            TaskContinuationOptions.OnlyOnRanToCompletion,
                            TaskScheduler.Default);
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new TimeoutException($"[{attempt + 1}/{_config.RetryAttemptLimit}] Did not receive response headers from '{uri}' within {inactivity.TotalSeconds}s.");
                    }
                }

                using (response)
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        string responseContent = await ReadErrorBodyAsync(response, inactivity, uri, cancellationToken);
                        // The provider's own error code decides, not the status alone: a billing failure
                        // arrives as 429 and would otherwise be retried as if it were a rate limit.
                        InferenceFailure failure = InferenceErrorClassifier.Classify(response.StatusCode, responseContent);
                        if (!failure.IsRetryable || attempt >= _config.RetryAttemptLimit)
                        {
                            string msg = $"[{attempt + 1}] API request failed: {response.ReasonPhrase} ({(int)response.StatusCode}) from '{uri}'. Classified {failure}. Body: '{responseContent}'";
                            Util.Log(msg);
                            if (Util.IsDumpEnabled)
                                await Util.DumpLog(msg + $"\nResponse:\n'''\n{JsonConvert.SerializeObject(response, Formatting.Indented)}\n'''\n", "ic-api-failure");
                            InferenceProviderMonitor.ReportFailure(_config.ProviderName, modelName, failure, streaming: false);
                            throw new InferenceProviderException(_config.ProviderName, failure, msg);
                        }

                        double delaySeconds = RetryDelaySeconds(attempt, response);
                        string retryMsg = $"[{attempt + 1}] Non-success response from '{uri}' ({failure}), retrying in {delaySeconds:0.##}s: {response.ReasonPhrase} ({(int)response.StatusCode})";
                        Util.Log(retryMsg);
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                        attempt++;
                        continue; // retry
                    }

                    // Success -> read the body under both per-chunk inactivity watchdog and overall
                    // body-read timeout so stalled or half-closed chunked streams cannot hang forever.
                    await BufferBodyWithInactivityAsync(response, inactivity, uri, attempt, cancellationToken);
                    Dictionary<string, string> result = await ProcessHttpResponseAsync(response, bodyReadTimeout, uri, cancellationToken);
                    InferenceProviderMonitor.ReportSuccess(_config.ProviderName, modelName, streaming: false);
                    return result;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                Exception effectiveEx = ex is OperationCanceledException
                    ? new TimeoutException($"[{attempt + 1}/{_config.RetryAttemptLimit}] Request to '{uri}' timed out.", ex)
                    : ex;

                if (attempt >= _config.RetryAttemptLimit)
                {
                    string msg = $"[{attempt + 1}] Request to '{uri}' failed: {effectiveEx.Message}";
                    Util.Log(msg);
                    InferenceProviderMonitor.ReportFailure(
                        _config.ProviderName,
                        modelName,
                        new InferenceFailure(InferenceFailureKind.Transient, 0, effectiveEx.GetType().Name, effectiveEx.Message),
                        streaming: false);
                    if (ReferenceEquals(effectiveEx, ex))
                        throw;
                    throw effectiveEx;
                }
                double delaySeconds = ApplyJitter(_config.RetryInitialDelaySeconds * Math.Pow(2, attempt));
                Util.Log($"[{attempt + 1}] Transient exception contacting '{uri}', retrying in {delaySeconds:0.##}s: {effectiveEx.Message}");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                attempt++;
                continue;
            }
        }
    }

    /// <summary>
    /// The model a payload names, so an outcome is attributed to the model that was actually
    /// called rather than the provider's default. Must be read from the payload as built, before
    /// the protocol transform: the Gemini transform drops "model" because Gemini carries it in the
    /// URL. The provider default is only the fallback for a payload that never named a model.
    /// </summary>
    /// <param name="payload">The request payload.</param>
    /// <returns>The model name.</returns>
    private string ModelNameOf(Dictionary<string, object> payload)
        => payload.TryGetValue("model", out object? model) && model is string name && !string.IsNullOrWhiteSpace(name)
            ? name
            : _config.DefaultModel;

    /// <summary>
    /// The backoff before the next attempt: the provider's own <c>Retry-After</c> when it sent one
    /// (a rate limit is the provider telling us how long to wait, and guessing shorter just earns
    /// another 429), otherwise exponential backoff from the configured initial delay.
    /// </summary>
    /// <param name="attempt">The zero-based attempt that just failed.</param>
    /// <param name="response">The failed response, read for <c>Retry-After</c>.</param>
    /// <returns>The delay in seconds.</returns>
    private double RetryDelaySeconds(int attempt, HttpResponseMessage response)
    {
        double backoff = ApplyJitter(_config.RetryInitialDelaySeconds * Math.Pow(2, attempt));
        System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
        double? advised = retryAfter?.Delta?.TotalSeconds
            ?? (retryAfter?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : null);
        // Cap what a provider can ask for: a mis-set header must not park a request for an hour.
        return advised is > 0 and <= 120 ? Math.Max(advised.Value, backoff) : backoff;
    }

    internal static double ApplyJitter(double delaySeconds)
    {
        if (delaySeconds <= 0)
            return 0;
        double factor = 0.75 + (Random.Shared.NextDouble() * 0.5);
        return delaySeconds * factor;
    }

    private static async Task<string> ReadErrorBodyAsync(
        HttpResponseMessage response,
        TimeSpan timeout,
        string uri,
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource bodyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bodyCts.CancelAfter(timeout);
        try
        {
            return await response.Content.ReadAsStringAsync(bodyCts.Token).WaitAsync(bodyCts.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Timed out reading error response body from '{uri}' after {timeout.TotalSeconds}s.");
        }
    }

    /// <summary>
    /// Reads a successful response's body into memory, failing when no bytes arrive for longer than
    /// <paramref name="inactivity"/>, and replaces the response content with the buffered copy so the
    /// parser reads it without touching the network again.
    /// </summary>
    /// <param name="response">The response whose headers have arrived.</param>
    /// <param name="inactivity">The longest permitted gap between chunks of the body.</param>
    /// <param name="uri">The redacted request address, for the error message.</param>
    /// <param name="attempt">The zero-based attempt number, for the error message.</param>
    /// <param name="cancellationToken">The caller's token; its cancellation is rethrown as cancellation.</param>
    /// <exception cref="TimeoutException">The body stalled for longer than the inactivity window.</exception>
    private async Task BufferBodyWithInactivityAsync(
        HttpResponseMessage response,
        TimeSpan inactivity,
        string uri,
        int attempt,
        CancellationToken cancellationToken)
    {
        System.Net.Http.Headers.HttpContentHeaders headers = response.Content.Headers;
        using MemoryStream buffer = new();
        await using (Stream body = await response.Content.ReadAsStreamAsync(cancellationToken))
        {
            byte[] chunk = new byte[16 * 1024];
            while (true)
            {
                using CancellationTokenSource readCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                readCts.CancelAfter(inactivity);
                int read;
                try
                {
                    read = await body.ReadAsync(chunk.AsMemory(), readCts.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(
                        $"[{attempt + 1}/{_config.RetryAttemptLimit}] The response body from '{uri}' stopped arriving for {inactivity.TotalSeconds}s.");
                }

                if (read == 0) break;
                buffer.Write(chunk, 0, read);
            }
        }

        ByteArrayContent buffered = new(buffer.ToArray());
        foreach (KeyValuePair<string, IEnumerable<string>> header in headers)
            buffered.Headers.TryAddWithoutValidation(header.Key, header.Value);
        HttpContent original = response.Content;
        response.Content = buffered;
        original.Dispose();
    }

    /// <summary>
    /// Processes the HTTP response and extracts the required information.
    /// </summary>
    /// <param name="response">The HTTP response returned by the server.</param>
    /// <param name="bodyReadTimeout">Maximum duration allowed to finish reading the response body.</param>
    /// <param name="uri">Redacted request URI for diagnostic messages.</param>
    /// <param name="cancellationToken">Caller cancellation token.</param>
    /// <returns>A dictionary containing the extracted information from the response.</returns>
    private async Task<Dictionary<string, string>> ProcessHttpResponseAsync(
        HttpResponseMessage response,
        TimeSpan bodyReadTimeout,
        string uri,
        CancellationToken cancellationToken)
    {
        Dictionary<string, JsonElement>? data;
        using (CancellationTokenSource bodyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
        {
            bodyCts.CancelAfter(bodyReadTimeout);
            try
            {
                data = await response.Content
                    .ReadFromJsonAsync<Dictionary<string, JsonElement>>(cancellationToken: bodyCts.Token)
                    .WaitAsync(bodyCts.Token);
            }
            catch (OperationCanceledException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException($"Timed out reading response body from '{uri}' after {bodyReadTimeout.TotalSeconds}s.");
            }
        }
        
        if (data == null)
            throw new Exception($"ProcessHttpResponse: Invalid response (data null):\n'''\n{JsonConvert.SerializeObject(response, Formatting.Indented)}\n'''\n");

        Dictionary<string, string> result = new Dictionary<string, string>();

        // Handle Anthropic Claude response format
        if (_config.Protocol == Protocol.Claude)
        {
            // Anthropic messages response. With extended thinking enabled the content array contains
            // `thinking` block(s) before the final `text` block, e.g.
            // { content:[{type:"thinking", thinking:"..."}, {type:"text", text:"..."}], stop_reason, usage:{...} }
            // Capture the first text block (the answer / agent JSON) and any thinking block separately.
            if (data.TryGetValue("content", out var contentElem) && contentElem.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in contentElem.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("type", out var typeEl))
                        continue;
                    string? blockType = typeEl.GetString();
                    if (blockType == "text" && !result.ContainsKey("text") && item.TryGetProperty("text", out var textEl))
                        result["text"] = textEl.GetString() ?? string.Empty;
                    else if (blockType == "thinking" && !result.ContainsKey("thinking") && item.TryGetProperty("thinking", out var thinkEl))
                        result["thinking"] = thinkEl.GetString() ?? string.Empty;
                }
            }
            if (data.TryGetValue("stop_reason", out var stopReason))
                result["finish_reason"] = stopReason.GetString() ?? string.Empty;
            if (data.TryGetValue("usage", out var claudeUsage) && claudeUsage.ValueKind == JsonValueKind.Object)
            {
                if (claudeUsage.TryGetProperty("input_tokens", out var it)) result["input_tokens"] = it.GetInt32().ToString();
                if (claudeUsage.TryGetProperty("output_tokens", out var ot)) result["output_tokens"] = ot.GetInt32().ToString();
                if (claudeUsage.TryGetProperty("cache_creation_input_tokens", out var ccit)) result["cache_creation_input_tokens"] = ccit.GetInt32().ToString();
                if (claudeUsage.TryGetProperty("cache_read_input_tokens", out var crit)) result["cache_read_input_tokens"] = crit.GetInt32().ToString();
            }
            if (data.TryGetValue("model", out var claudeModel)) result["model"] = claudeModel.GetString() ?? string.Empty;
            return result;
        }

        // Handle Gemini response format
        if (_config.Protocol == Protocol.Gemini)
        {
            if (data.TryGetValue("candidates", out JsonElement candidates) &&
                candidates.ValueKind == JsonValueKind.Array && candidates.GetArrayLength() > 0)
            {
                JsonElement firstCandidate = candidates[0];
                if (firstCandidate.TryGetProperty("content", out JsonElement content) &&
                    content.TryGetProperty("parts", out JsonElement parts) &&
                    parts.ValueKind == JsonValueKind.Array && parts.GetArrayLength() > 0)
                {
                    StringBuilder textBuilder = new();
                    StringBuilder thinkingBuilder = new();
                    foreach (JsonElement part in parts.EnumerateArray())
                    {
                        if (part.ValueKind != JsonValueKind.Object)
                            continue;
                        bool isThought = part.TryGetProperty("thought", out JsonElement thoughtElem) &&
                                         thoughtElem.ValueKind == JsonValueKind.True;
                        if (part.TryGetProperty("text", out JsonElement textElement))
                        {
                            string partText = textElement.GetString() ?? "";
                            if (isThought)
                                thinkingBuilder.Append(partText);
                            else
                                textBuilder.Append(partText);
                        }
                    }
                    if (textBuilder.Length > 0)
                        result["text"] = textBuilder.ToString();
                    if (thinkingBuilder.Length > 0)
                        result["thinking"] = thinkingBuilder.ToString();
                }
                if (firstCandidate.TryGetProperty("finishReason", out JsonElement finishReason))
                    result.Add("finish_reason", finishReason.GetString() ?? string.Empty);
            }
            else if (data.TryGetValue("promptFeedback", out var pf) && pf.ValueKind == JsonValueKind.Object &&
                     pf.TryGetProperty("blockReason", out var blockReason))
            {
                // Safety-blocked or otherwise empty candidates: surface the reason and leave text
                // empty so the agent degrades to a clean parse-failure path rather than throwing.
                result["finish_reason"] = blockReason.GetString() ?? "blocked";
            }
            if (data.TryGetValue("usageMetadata", out var geminiMeta) && geminiMeta.ValueKind == JsonValueKind.Object)
            {
                if (geminiMeta.TryGetProperty("promptTokenCount", out var pt)) result["input_tokens"] = pt.GetInt32().ToString();
                if (geminiMeta.TryGetProperty("candidatesTokenCount", out var ct)) result["output_tokens"] = ct.GetInt32().ToString();
            }
            if (data.TryGetValue("modelVersion", out var geminiModel)) result["model"] = geminiModel.GetString() ?? string.Empty;
        }
        else
        {
            // OpenAI: support both Chat/Completions and new Responses API
            // First, try Responses API shape
            if (data.TryGetValue("output_text", out JsonElement outputText))
            {
                result["text"] = outputText.GetString() ?? string.Empty;
                if (data.TryGetValue("status", out JsonElement statusEl))
                    result["finish_reason"] = statusEl.GetString() ?? string.Empty;
                if (data.TryGetValue("usage", out var respUsage) && respUsage.ValueKind == JsonValueKind.Object)
                {
                    if (respUsage.TryGetProperty("input_tokens", out var it)) result["input_tokens"] = it.GetInt32().ToString();
                    if (respUsage.TryGetProperty("output_tokens", out var ot)) result["output_tokens"] = ot.GetInt32().ToString();
                }
                if (data.TryGetValue("model", out var respModel)) result["model"] = respModel.GetString() ?? string.Empty;
                return result;
            }

            // Fallback to legacy choices-based parsing (Chat/Completions or vLLM-compatible)
            if (!data.TryGetValue("choices", out JsonElement choices) || choices.ValueKind != JsonValueKind.Array)
                throw new Exception($"ProcessHttpResponse: Invalid response (missing choices and not Responses shape):\n'''\n{JsonConvert.SerializeObject(response, Formatting.Indented)}\n'''\n");

            // Guard against an empty choices array (a content filter / refusal can return one) so we
            // degrade to empty text rather than throwing IndexOutOfRange.
            if (choices.GetArrayLength() > 0)
            {
                JsonElement first = choices[0];
                if (first.TryGetProperty("text", out JsonElement textElement))
                {
                    result.Add("text", textElement.GetString() ?? "");
                }
                else if (first.TryGetProperty("message", out JsonElement messageElement) &&
                         messageElement.TryGetProperty("content", out JsonElement contentElement))
                {
                    // Extracting message content from the chat completion response
                    result.Add("text", contentElement.GetString() ?? "");
                }
                if (first.TryGetProperty("finish_reason", out JsonElement finishReason))
                    result.Add("finish_reason", finishReason.GetString() ?? string.Empty);
            }

            // OpenAI/vLLM usage: { prompt_tokens, completion_tokens }
            if (data.TryGetValue("usage", out var oaiUsage) && oaiUsage.ValueKind == JsonValueKind.Object)
            {
                if (oaiUsage.TryGetProperty("prompt_tokens", out var pt)) result["input_tokens"] = pt.GetInt32().ToString();
                if (oaiUsage.TryGetProperty("completion_tokens", out var ct)) result["output_tokens"] = ct.GetInt32().ToString();
            }
            if (data.TryGetValue("model", out var oaiModel)) result["model"] = oaiModel.GetString() ?? string.Empty;
        }

        return result;
    }
}