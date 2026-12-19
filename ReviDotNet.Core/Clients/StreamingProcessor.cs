// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Newtonsoft.Json;

namespace Revi;

/// <summary>
/// Handles streaming requests to providers and emits parsed text chunks while tracking metadata.
/// Adds optional debug logging for partial responses when enabled via InferClientConfig.DebugStreaming.
/// </summary>
internal class StreamingProcessor
{
    private readonly InferClientConfig _config;
    private readonly SemaphoreSlim _clientSemaphore;
    private readonly RateLimiter _rateLimiter;
    private readonly PayloadTransformer _payloadTransformer;
    private readonly HttpClient _httpClient;

    public StreamingProcessor(InferClientConfig config, SemaphoreSlim clientSemaphore, RateLimiter rateLimiter, PayloadTransformer payloadTransformer, HttpClient httpClient)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _clientSemaphore = clientSemaphore ?? throw new ArgumentNullException(nameof(clientSemaphore));
        _rateLimiter = rateLimiter ?? throw new ArgumentNullException(nameof(rateLimiter));
        _payloadTransformer = payloadTransformer ?? throw new ArgumentNullException(nameof(payloadTransformer));
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
    }

    public void Dispose()
    {
        // Don't dispose _rateLimiter - it's owned by the main client
    }

    /// <summary>
    /// Creates a StreamingResult wrapper that tracks metadata without breaking streaming.
    /// </summary>
    public StreamingResult<string> CreateStreamingResultWrapper(
        IAsyncEnumerable<string> sourceStream,
        CancellationToken cancellationToken,
        Func<StreamingMetadata, string, Task>? onCompletionCallback = null,
        Func<Exception, Task>? onErrorCallback = null)
    {
        DateTime startTime = DateTime.UtcNow;
        StreamingMetadataTracker metadataTracker = new StreamingMetadataTracker(startTime);
        StringBuilder responseBuilder = new StringBuilder();
    
        IAsyncEnumerable<string> trackedStream = TrackStreamingMetadata(sourceStream, metadataTracker, cancellationToken, responseBuilder);
        
        // Set up completion task to handle callbacks when streaming finishes
        Task<StreamingMetadata> completionTask = HandleStreamingCompletion(metadataTracker.CompletionTask, responseBuilder, onCompletionCallback, onErrorCallback);
        
        // IMPORTANT: Ensure the completion task runs even if no one awaits it
        // This fire-and-forget approach ensures callbacks are executed
        _ = completionTask.ContinueWith(t => 
        {
            if (t.IsFaulted)
            {
                Util.Log($"StreamingProcessor completion task faulted: {t.Exception?.GetBaseException().Message}");
            }
            else if (t.IsCanceled)
            {
                Util.Log("StreamingProcessor completion task was canceled");
            }
            // Success case is handled by the callbacks themselves
        }, TaskScheduler.Default);
    
        return new StreamingResult<string>
        {
            Stream = trackedStream,
            Completion = completionTask
        };
    }

    /// <summary>
    /// Handles streaming completion callbacks without affecting the stream itself.
    /// </summary>
    private async Task<StreamingMetadata> HandleStreamingCompletion(
        Task<StreamingMetadata> originalCompletion,
        StringBuilder responseBuilder,
        Func<StreamingMetadata, string, Task>? onCompletionCallback,
        Func<Exception, Task>? onErrorCallback)
    {
        try
        {
            StreamingMetadata metadata = await originalCompletion;
            string fullResponse = responseBuilder.ToString();
            
            // Call completion callback for any completion that has response data (including cancellations)
            if (onCompletionCallback != null && !string.IsNullOrEmpty(fullResponse))
            {
                try
                {
                    //Util.Log("OnCompletionCallback!");
                    await onCompletionCallback(metadata, fullResponse);
                }
                catch (Exception ex)
                {
                    Util.Log($"Error in streaming completion callback: {ex.Message}");
                }
            }
            // Call error callback only for actual errors that don't have response data
            else if (!metadata.IsSuccess && metadata.Exception != null && onErrorCallback != null &&
                     !(metadata.Exception is OperationCanceledException) && string.IsNullOrEmpty(fullResponse))
            {
                try
                {
                    //Util.Log("OnErrorCallback!");
                    await onErrorCallback(metadata.Exception);
                }
                catch (Exception ex)
                {
                    Util.Log($"Error in streaming error callback: {ex.Message}");
                }
            }
            
            return metadata;
        }
        catch (Exception ex)
        {
            // If the completion task itself fails, call error callback
            if (onErrorCallback != null && !(ex is OperationCanceledException))
            {
                try
                {
                    //Util.Log("OnErrorCallback!");
                    await onErrorCallback(ex);
                }
                catch (Exception callbackEx)
                {
                    Util.Log($"Error in streaming error callback: {callbackEx.Message}");
                }
            }
            throw;
        }
    }

    /// <summary>
    /// Tracks streaming metadata without buffering the stream.
    /// </summary>
    private async IAsyncEnumerable<string> TrackStreamingMetadata(
        IAsyncEnumerable<string> sourceStream,
        StreamingMetadataTracker tracker,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        StringBuilder responseBuilder)
    {
        IAsyncEnumerator<string> enumerator = sourceStream.GetAsyncEnumerator(cancellationToken);
        bool completedSuccessfully = false;
        
        try
        {
            while (await MoveNextSafely(enumerator, tracker))
            {
                string chunk = enumerator.Current;
                responseBuilder.Append(chunk); // Collect chunks as they're yielded
                yield return chunk;
            }

            // MoveNextSafely ends the enumeration quietly on cancellation or a dropped connection
            // after recording that outcome; only an enumeration that ran out on its own is a success.
            completedSuccessfully = true;
            if (!tracker.IsCompleted)
                tracker.CompleteSuccessfully();
        }
        finally
        {
            // If we didn't complete successfully and the tracker hasn't been completed yet,
            // it means we exited due to an exception or cancellation
            if (!completedSuccessfully && !tracker.CompletionTask.IsCompleted)
            {
                // Check if it was cancellation
                if (cancellationToken.IsCancellationRequested)
                {
                    tracker.CompleteCanceled(new OperationCanceledException(cancellationToken));
                }
                else
                {
                    // Some other reason - complete with a generic error
                    tracker.CompleteWithError(new Exception("Stream ended unexpectedly"));
                }
            }
            
            await enumerator.DisposeAsync();
        }
    }

    /// <summary>
    /// Safely moves to the next item and handles errors.
    /// </summary>
    private async Task<bool> MoveNextSafely(
        IAsyncEnumerator<string> enumerator, 
        StreamingMetadataTracker tracker)
    {
        try
        {
            bool hasNext = await enumerator.MoveNextAsync();
            if (hasNext)
            {
                tracker.IncrementChunkCount();
            }
            return hasNext;
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken.IsCancellationRequested)
        {
            // Record the outcome, then let the cancellation reach the consumer. Ending the
            // enumeration quietly here made a cancelled stream indistinguishable from a model
            // that had nothing to say, and every consumer had to re-check its own token to tell
            // them apart (BetterNamer, 2026-09-04: a user Stop fell through to the fallback model).
            tracker.CompleteCanceled(ex);
            throw;
        }
        catch (System.Net.Http.HttpIOException ex)
        {
            tracker.CompleteWithError(ex);
            return false; // Return false instead of throwing to end the stream gracefully
        }
        catch (Exception ex)
        {
            tracker.CompleteWithError(ex);
            throw;
        }
    }



    /// <summary>
    /// Executes a streaming request to the AI inference service with the specified payload and cancellation token.
    /// </summary>
    /// <param name="endpoint">The endpoint of the AI inference service.</param>
    /// <param name="payload">The payload to be sent to the AI inference service.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the request.</param>
    /// <returns>An async enumerable that yields streaming text chunks.</returns>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    public async IAsyncEnumerable<string> ExecuteStreamingRequest(
        string endpoint,
        Dictionary<string, object> payload,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        int? inactivityTimeoutSeconds = null)
    {
        await _clientSemaphore.WaitAsync(cancellationToken);
        try
        {
            await _rateLimiter.EnsureRateLimit(cancellationToken);

            // Read before the protocol transform: the Gemini payload drops "model" (Gemini takes it
            // from the URL), so reading afterwards credited every Gemini call to the provider's
            // default model.
            string modelName = payload.TryGetValue("model", out object? model) && model is string name && !string.IsNullOrWhiteSpace(name)
                ? name
                : _config.DefaultModel;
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
            int effectiveInactivity = inactivityTimeoutSeconds ?? defaultInactivity;
            await foreach (string chunk in MakeStreamingRequestAsync(endpoint, body, cancellationToken, effectiveInactivity, modelName))
            {
                yield return chunk;
            }
        }
        finally
        {
            _clientSemaphore.Release();
        }
    }
    
    /// <summary>
    /// Sends a streaming HTTP POST request to the specified API endpoint and processes the Server-Sent Events (SSE) response.
    /// </summary>
    /// <param name="endpoint">The API endpoint to which the request is sent.</param>
    /// <param name="cancellationToken">A token that can be used to cancel the operation.</param>
    /// <returns>An async enumerable that yields text chunks from the streaming response.</returns>
    /// <param name="body">The serialized JSON request body.</param>
    /// <param name="inactivityTimeoutSeconds">Overrides the maximum interval without provider data, in seconds.</param>
    /// <param name="modelName">The model identifier used for routing and reporting.</param>
    private async IAsyncEnumerable<string> MakeStreamingRequestAsync(
        string endpoint,
        string body,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        int? inactivityTimeoutSeconds = null,
        string? modelName = null)
    {
        HttpResponseMessage? response = null;
        try
        {
            response = await EstablishStreamingConnection(endpoint, body, cancellationToken, inactivityTimeoutSeconds ?? _config.InactivityTimeoutSeconds, modelName);
            
            await foreach (string chunk in ProcessStreamingResponse(response, cancellationToken, inactivityTimeoutSeconds ?? _config.InactivityTimeoutSeconds, modelName ?? _config.DefaultModel))
            {
                yield return chunk;
            }
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>
    /// Establishes a streaming connection with retry logic.
    /// </summary>
    private async Task<HttpResponseMessage> EstablishStreamingConnection(
        string endpoint,
        string body,
        CancellationToken cancellationToken,
        int inactivityTimeoutSeconds,
        string? modelName = null)
    {
        modelName ??= _config.DefaultModel;
        int retryAttempt = 0;
        TimeSpan inactivity = TimeSpan.FromSeconds(Math.Max(1, inactivityTimeoutSeconds));
        string uri = Util.RedactSecrets((_httpClient.BaseAddress?.ToString() ?? string.Empty) + endpoint);

        while (retryAttempt <= _config.RetryAttemptLimit)
        {
            HttpResponseMessage? response = null;
            bool transferredOwnership = false;
            try
            {
                using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                // Ensure we negotiate for SSE
                request.Headers.Accept.Clear();
                request.Headers.Accept.Add(new System.Net.Http.Headers.MediaTypeWithQualityHeaderValue("text/event-stream"));

                // Wait for response headers with a scoped linked CTS so timers are disposed immediately
                using (CancellationTokenSource sendCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    sendCts.CancelAfter(inactivity);
                    Task<HttpResponseMessage> sendTask = _httpClient.SendAsync(
                        request,
                        HttpCompletionOption.ResponseHeadersRead,
                        sendCts.Token);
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
                        throw new TimeoutException($"[{retryAttempt + 1}/{_config.RetryAttemptLimit}] Did not receive streaming response headers from '{uri}' within {inactivity.TotalSeconds}s.");
                    }
                }
                
                if (response.IsSuccessStatusCode)
                {
                    InferenceProviderMonitor.ReportSuccess(_config.ProviderName, modelName, streaming: true);
                    transferredOwnership = true;
                    return response;
                }

                // Handle non-success status codes (bounded body read so a stalled error body cannot hang forever)
                string responseContent;
                using (CancellationTokenSource errorBodyCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    errorBodyCts.CancelAfter(inactivity);
                    try
                    {
                        responseContent = await response.Content.ReadAsStringAsync(errorBodyCts.Token).WaitAsync(errorBodyCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        throw new TimeoutException($"[{retryAttempt + 1}/{_config.RetryAttemptLimit}] Timed out reading streaming error body from '{uri}' within {inactivity.TotalSeconds}s.");
                    }
                }

                // Classify before deciding to retry. This loop used to retry EVERY non-success
                // status, so an account with no credits (HTTP 429, code credit_balance_exhausted)
                // cost five attempts and about 155 seconds per call and could never succeed
                // (observed on dev, 2026-09-02). A failure that cannot be fixed by repetition now
                // fails on the first attempt.
                InferenceFailure failure = InferenceErrorClassifier.Classify(response.StatusCode, responseContent);
                Util.Log($"EstablishStreamingConnection: Non-success response ({failure}): {responseContent}");

                if (!failure.IsRetryable || retryAttempt >= _config.RetryAttemptLimit)
                {
                    string errorMessage = $"Streaming API request failed after {retryAttempt} retries: \n" +
                                         $" - Reason: {response.ReasonPhrase} ({(int)response.StatusCode})\n" +
                                         $" - Classified: {failure}\n" +
                                         $" - Message: '{responseContent}'\n";

                    Util.Log(errorMessage);
                    if (Util.IsDumpEnabled)
                        await Util.DumpLog(errorMessage, "ic-streaming-api-failure");
                    InferenceProviderMonitor.ReportFailure(_config.ProviderName, modelName, failure, streaming: true);
                    throw new InferenceProviderException(_config.ProviderName, failure, errorMessage);
                }

                // Calculate delay for retry, honouring the provider's own Retry-After when it sent one.
                double delaySeconds = RetryDelaySeconds(retryAttempt, response);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                retryAttempt++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (InferenceProviderException)
            {
                // Already classified as hopeless: do not retry.
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                Exception effectiveEx = ex is OperationCanceledException
                    ? new TimeoutException($"[{retryAttempt + 1}/{_config.RetryAttemptLimit}] Streaming request to '{uri}' timed out.", ex)
                    : ex;

                if (retryAttempt >= _config.RetryAttemptLimit)
                {
                    InferenceProviderMonitor.ReportFailure(
                        _config.ProviderName,
                        modelName,
                        new InferenceFailure(InferenceFailureKind.Transient, 0, effectiveEx.GetType().Name, effectiveEx.Message),
                        streaming: true);
                    if (ReferenceEquals(effectiveEx, ex))
                        throw;
                    throw effectiveEx;
                }

                double delaySeconds = InferenceHttpClient.ApplyJitter(_config.RetryInitialDelaySeconds * Math.Pow(2, retryAttempt));
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                retryAttempt++;
            }
            finally
            {
                if (!transferredOwnership)
                    response?.Dispose();
            }
        }

        Util.Log($"EstablishStreamingConnection: Failed to establish connection after all retries");
        throw new Exception("Failed to establish streaming connection after all retries");
    }

    /// <summary>
    /// The backoff before the next streaming attempt: the provider's own <c>Retry-After</c> when it
    /// sent one, otherwise exponential backoff from the configured initial delay. Mirrors the
    /// non-streaming path so the two loops cannot drift apart.
    /// </summary>
    /// <param name="attempt">The zero-based attempt that just failed.</param>
    /// <param name="response">The failed response, read for <c>Retry-After</c>.</param>
    /// <returns>The delay in seconds.</returns>
    private double RetryDelaySeconds(int attempt, HttpResponseMessage response)
    {
        double backoff = InferenceHttpClient.ApplyJitter(_config.RetryInitialDelaySeconds * Math.Pow(2, attempt));
        System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter = response.Headers.RetryAfter;
        double? advised = retryAfter?.Delta?.TotalSeconds
            ?? (retryAfter?.Date is { } date ? (date - DateTimeOffset.UtcNow).TotalSeconds : null);
        return advised is > 0 and <= 120 ? Math.Max(advised.Value, backoff) : backoff;
    }

    /// <summary>
    /// Processes the streaming response and yields individual chunks. An error the provider
    /// reports inside the stream after a successful connection is classified and reported the
    /// same way a failed connection is, then thrown as <see cref="InferenceProviderException"/>.
    /// </summary>
    /// <param name="response">The established streaming response.</param>
    /// <param name="cancellationToken">A token that cancels the read.</param>
    /// <param name="inactivityTimeoutSeconds">Seconds of silence after which the stream is abandoned.</param>
    /// <param name="modelName">The model the request named, for outcome attribution.</param>
    /// <returns>The text chunks.</returns>
    private async IAsyncEnumerable<string> ProcessStreamingResponse(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        int inactivityTimeoutSeconds,
        string modelName)
    {
        using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using StreamReader reader = new StreamReader(stream);
        
        string? line;
        int lineCount = 0;
        TimeSpan inactivity = TimeSpan.FromSeconds(Math.Max(1, inactivityTimeoutSeconds));
        // Reuse a single linked CTS across SSE lines and disarm it in finally so we never leak
        // one un-cancelled Task.Delay timer per SSE line.
        using CancellationTokenSource lineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lineCts.CancelAfter(inactivity);
            try
            {
                ValueTask<string?> readTask = reader.ReadLineAsync(lineCts.Token);
                line = readTask.IsCompletedSuccessfully
                    ? readTask.Result
                    : await readTask.AsTask().WaitAsync(lineCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A cancelled read is a cancelled stream. Throw with the caller's token so
                // MoveNextSafely and callers see a cancellation tied to their token.
                cancellationToken.ThrowIfCancellationRequested();
                throw;
            }
            catch (OperationCanceledException)
            {
                string uri = response.RequestMessage?.RequestUri?.ToString() ?? "(unknown)";
                throw new TimeoutException($"No streaming data received from '{Util.RedactSecrets(uri)}' for {inactivity.TotalSeconds} seconds.");
            }
            finally
            {
                lineCts.CancelAfter(Timeout.Infinite);
            }

            if (line is null)
                yield break;
            
            lineCount++;

            string trimmed = line.Trim();

            // Skip keep-alives or empty event lines (valid in SSE)
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith(":"))
            {
                continue;
            }

            // Handle Server-Sent Events data lines (per WHATWG SSE spec: "data:" with optional single space)
            if (TryExtractSseData(trimmed, out string payload))
            {
                // Explicitly handle OpenAI end-of-stream sentinel (both "data: [DONE]" and "data:[DONE]")
                if (string.Equals(payload.Trim(), "[DONE]", StringComparison.OrdinalIgnoreCase))
                {
                    yield break;
                }

                // A provider that accepted the request can still fail it mid-stream — an
                // overloaded backend, a quota that ran out between the connection and the first
                // token — and reports that as an error object on a data line rather than a status.
                // Without this, such a line was parsed as a chunk with no text and silently dropped,
                // so the stream ended empty and the outcome never reached the provider monitor.
                if (TryReadStreamError(payload, out string errorBody))
                {
                    InferenceFailure failure = InferenceErrorClassifier.Classify(response.StatusCode, errorBody);
                    InferenceProviderMonitor.ReportFailure(_config.ProviderName, modelName, failure, streaming: true);
                    string uri = response.RequestMessage?.RequestUri?.ToString() ?? "(unknown)";
                    Util.Log($"Streaming error from '{Util.RedactSecrets(uri)}' after {lineCount} line(s): {failure} — {Util.RedactSecrets(errorBody)}");
                    throw new InferenceProviderException(
                        _config.ProviderName,
                        failure,
                        $"The provider reported an error inside the stream: {failure}");
                }

                string chunk = ProcessStreamingChunk(payload);
                if (!string.IsNullOrEmpty(chunk))
                {
                    yield return chunk;
                }
            }
        }
    }

    /// <summary>
    /// Extracts the payload from an SSE <c>data:</c> line, stripping at most one optional leading space
    /// per the Server-Sent Events specification (accepts both <c>data: {...}</c> and <c>data:{...}</c>).
    /// </summary>
    private static bool TryExtractSseData(string trimmed, out string payload)
    {
        if (trimmed.StartsWith("data:", StringComparison.Ordinal))
        {
            payload = trimmed.Length > 5 && trimmed[5] == ' ' ? trimmed[6..] : trimmed[5..];
            return true;
        }
        payload = string.Empty;
        return false;
    }

    /// <summary>
    /// Whether an SSE data payload is an error object rather than a content chunk: an OpenAI-shaped
    /// <c>{"error": {...}}</c> (also what Gemini and Groq send), or an Anthropic
    /// <c>{"type": "error", "error": {...}}</c> event. A content chunk never carries a non-null
    /// <c>error</c> object, so the check is on the object being present rather than on its shape.
    /// </summary>
    /// <param name="payload">The data line without its <c>data: </c> prefix.</param>
    /// <param name="errorBody">The payload, when it is an error, for the classifier.</param>
    /// <returns><see langword="true"/> when the payload is an error.</returns>
    private static bool TryReadStreamError(string payload, out string errorBody)
    {
        errorBody = string.Empty;
        string trimmed = payload.Trim();
        if (trimmed.Length == 0 || trimmed[0] != '{' || !trimmed.Contains("error", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            Newtonsoft.Json.Linq.JObject root = Newtonsoft.Json.Linq.JObject.Parse(trimmed);
            bool isError = root["error"] is Newtonsoft.Json.Linq.JObject
                || string.Equals(root["type"]?.ToString(), "error", StringComparison.OrdinalIgnoreCase);
            if (!isError)
                return false;

            errorBody = trimmed;
            return true;
        }
        catch (Newtonsoft.Json.JsonException)
        {
            return false; // Not JSON: ProcessStreamingChunk will treat it as it always has.
        }
    }

    /// <summary>
    /// Processes a single streaming chunk and extracts the text content.
    /// </summary>
    /// <param name="data">The raw JSON data from the streaming response.</param>
    /// <returns>The extracted text content from the chunk.</returns>
    private string ProcessStreamingChunk(string data)
    {
        if (string.IsNullOrWhiteSpace(data))
        {
            //Util.Log($"[DEBUG] ProcessStreamingChunk: empty or null data");
            return string.Empty;
        }

        try
        {
            // Remove optional "data:" prefix (with optional single leading space) if caller passed raw line
            string jsonString = TryExtractSseData(data, out string stripped) ? stripped : data;
            jsonString = jsonString.Trim();

            // Guard for sentinel or empty payloads arriving here
            if (jsonString.Length == 0 || string.Equals(jsonString, "[DONE]", StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            // Use Newtonsoft.Json throughout for consistency
            var jsonData = JsonConvert.DeserializeObject<Dictionary<string, object>>(jsonString);
            if (jsonData == null)
            {
                //Util.Log($"[DEBUG] Failed to deserialize JSON data");
                return string.Empty;
            }

            // Handle Gemini streaming response format (including multi-part responses and thought filtering)
            if (_config.Protocol == Protocol.Gemini)
            {
                if (jsonData.TryGetValue("candidates", out var candidatesObj) && 
                    candidatesObj is Newtonsoft.Json.Linq.JArray candidates &&
                    candidates.Count > 0)
                {
                    var firstCandidate = candidates[0] as Newtonsoft.Json.Linq.JObject;
                    if (firstCandidate != null &&
                        firstCandidate.TryGetValue("content", out var contentToken) &&
                        contentToken is Newtonsoft.Json.Linq.JObject content &&
                        content.TryGetValue("parts", out var partsToken) &&
                        partsToken is Newtonsoft.Json.Linq.JArray parts &&
                        parts.Count > 0)
                    {
                        StringBuilder textBuilder = new();
                        foreach (Newtonsoft.Json.Linq.JToken partToken in parts)
                        {
                            if (partToken is not Newtonsoft.Json.Linq.JObject partObj)
                                continue;
                            if (partObj.TryGetValue("thought", out var thoughtToken) &&
                                thoughtToken.Type == Newtonsoft.Json.Linq.JTokenType.Boolean &&
                                (bool)thoughtToken)
                                continue;
                            if (partObj.TryGetValue("text", out var textToken) && textToken != null)
                                textBuilder.Append(textToken.ToString());
                        }
                        return textBuilder.ToString();
                    }
                }
            }
            else if (_config.Protocol == Protocol.Claude)
            {
                // Anthropic SSE format. Typical events: content_block_delta with {"delta":{"type":"text_delta","text":"..."}}
                if (jsonData.TryGetValue("type", out var typeObj) && typeObj is string typeStr)
                {
                    if (typeStr == "content_block_delta")
                    {
                        if (jsonData.TryGetValue("delta", out var deltaObj) && deltaObj is Newtonsoft.Json.Linq.JObject delta &&
                            delta.TryGetValue("type", out var deltaTypeToken) && deltaTypeToken?.ToString() == "text_delta" &&
                            delta.TryGetValue("text", out var textToken) && textToken != null)
                        {
                            return textToken.ToString();
                        }
                    }
                    else if (typeStr == "message_delta")
                    {
                        // message_delta may contain stop_reason; nothing to yield
                        return string.Empty;
                    }
                }
            }
            else
            {
                // OpenAI/vLLM format
                if (jsonData.TryGetValue("choices", out var choicesObj) && 
                    choicesObj is Newtonsoft.Json.Linq.JArray choices &&
                    choices.Count > 0)
                {
                    var firstChoice = choices[0] as Newtonsoft.Json.Linq.JObject;
                    if (firstChoice != null)
                    {
                        // Completion (legacy / text) streaming
                        if (firstChoice.TryGetValue("text", out var textToken))
                        {
                            var text = textToken?.ToString() ?? string.Empty;
                            return text;
                        }

                        // Chat streaming
                        if (firstChoice.TryGetValue("delta", out var deltaToken) &&
                            deltaToken is Newtonsoft.Json.Linq.JObject delta)
                        {
                            // 1) Regular assistant content
                            if (delta.TryGetValue("content", out var contentToken) && contentToken != null)
                            {
                                var text = contentToken.ToString();
                                return text;
                            }

                            // 2) Tool/function call streaming arguments
                            //    OpenAI: choices[].delta.tool_calls[i].function.arguments (streamed incrementally)
                            if (delta.TryGetValue("tool_calls", out var toolCallsToken) &&
                                toolCallsToken is Newtonsoft.Json.Linq.JArray toolCalls &&
                                toolCalls.Count > 0)
                            {
                                var sb = new System.Text.StringBuilder();
                                foreach (var tc in toolCalls)
                                {
                                    if (tc is Newtonsoft.Json.Linq.JObject tcObj &&
                                        tcObj.TryGetValue("function", out var fnToken) &&
                                        fnToken is Newtonsoft.Json.Linq.JObject fnObj &&
                                        fnObj.TryGetValue("arguments", out var argsToken) &&
                                        argsToken != null)
                                    {
                                        sb.Append(argsToken.ToString());
                                    }
                                }
                                return sb.ToString();
                            }

                            // 3) Legacy function_call (older models)
                            if (delta.TryGetValue("function_call", out var fnCallToken) &&
                                fnCallToken is Newtonsoft.Json.Linq.JObject fnCallObj &&
                                fnCallObj.TryGetValue("arguments", out var fnArgsToken) &&
                                fnArgsToken != null)
                            {
                                return fnArgsToken.ToString();
                            }

                            // Role changes carry no content to yield
                            if (delta.TryGetValue("role", out _))
                            {
                                return string.Empty;
                            }
                        }
                    }
                }
            }
        }
        catch (Newtonsoft.Json.JsonException ex)
        {
            //Util.Log($"[DEBUG] JSON parsing error: {ex.Message}");
            Util.Log($"Warning: Failed to parse streaming JSON chunk: {ex.Message}");
        }

        return string.Empty;
    }
}