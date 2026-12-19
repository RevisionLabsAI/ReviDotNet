// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

namespace Revi;

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;

/// <summary>
/// Provides asynchronous client functionality for interacting with an AI embeddings service.
/// </summary>
public class EmbedClient : IDisposable
{
    // ==============
    //  Declarations
    // ==============
    
    #region Declarations
    private readonly HttpClient _client;
    private readonly string _defaultModel;
    private readonly string _apiKey;
    private readonly bool _useApiKey;
    private readonly Protocol _protocol;
    
    private readonly SemaphoreSlim _clientSemaphore;
    private readonly RateLimiter _rateLimiter;
    private readonly int _timeoutSeconds;
    private readonly int _retryAttemptLimit;
    private readonly int _retryInitialDelaySeconds;
    private int _disposed;
    #endregion
    

    // =============
    //  Constructor
    // =============
    
    #region Constructor
    /// <summary>
    /// Initializes a new instance of the EmbedClient class that handles requests to an AI embeddings API.
    /// </summary>
    /// <param name="apiUrl">The base URL of the AI embeddings API.</param>
    /// <param name="apiKey">The API key used for authenticating with the embeddings API. If not specified, authentication is disabled.</param>
    /// <param name="protocol">The protocol to use (OpenAI or Gemini).</param>
    /// <param name="defaultModel">The identifier for the default model used for embedding requests. Default is "text-embedding-ada-002".</param>
    /// <param name="timeoutSeconds">The timeout in seconds for HTTP requests to the API. Default is 100 seconds.</param>
    /// <param name="delayBetweenRequestsMs">The minimum delay in milliseconds between subsequent requests to the API to avoid rate limits. Default is 0 ms.</param>
    /// <param name="retryAttemptLimit">The maximum number of retry attempts for a request in case of failures. Default is 5 attempts.</param>
    /// <param name="retryInitialDelaySeconds">The initial delay in seconds before the first retry attempt. Default is 5 seconds.</param>
    /// <param name="simultaneousRequests">The maximum number of simultaneous requests allowed to the API. Default is 10.</param>
    /// <param name="httpClientOverride">Optional HttpClient to use instead of creating a new one (for testing purposes).</param>
    public EmbedClient(
        string apiUrl,
        string apiKey = "",
        Protocol protocol = Protocol.OpenAI,
        string defaultModel = "text-embedding-ada-002",
        int timeoutSeconds = 100,
        int delayBetweenRequestsMs = 0,
        int retryAttemptLimit = 5,
        int retryInitialDelaySeconds = 5,
        int simultaneousRequests = 10,
        HttpClient? httpClientOverride = null)
    {
        // Rate Limiting
        _timeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 100;
        _retryAttemptLimit = retryAttemptLimit;
        _retryInitialDelaySeconds = retryInitialDelaySeconds;

        _rateLimiter = new RateLimiter(delayBetweenRequestsMs);
        _clientSemaphore = new SemaphoreSlim(simultaneousRequests);
        
        // API Key
        _apiKey = apiKey;
        _useApiKey = !string.IsNullOrEmpty(apiKey);
        
        // Model 
        _defaultModel = defaultModel;
        
        // HTTP Client Setup
        _protocol = protocol;
        string trimmedUrl = apiUrl.TrimEnd('/');
        if (trimmedUrl.EndsWith("/v1/embeddings", StringComparison.OrdinalIgnoreCase))
            throw new Exception("Please remove /v1/embeddings from the end of API URL");

        // Keep trailing '/' so BaseAddress preserves any sub-path when resolving relative endpoints.
        string baseUrl = trimmedUrl + "/";
        
        // Use provided HttpClient if available (for testing), otherwise create a new one with connection rotation
        _client = httpClientOverride ?? new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        }) { BaseAddress = new Uri(baseUrl) };
        if (_client.BaseAddress is null)
        {
            _client.BaseAddress = new Uri(baseUrl);
        }
        
        if (!_client.DefaultRequestHeaders.Contains("Accept"))
            _client.DefaultRequestHeaders.Add("Accept", "application/json");
        
        if (_useApiKey)
        {
            if (_protocol == Protocol.Gemini)
            {
                // Gemini (Google Generative Language API) authenticates via the x-goog-api-key
                // header, keeping the key out of the request URL where it could otherwise leak.
                if (!_client.DefaultRequestHeaders.Contains("x-goog-api-key"))
                    _client.DefaultRequestHeaders.Add("x-goog-api-key", _apiKey);
            }
            else if (!_client.DefaultRequestHeaders.Contains("Authorization"))
            {
                _client.DefaultRequestHeaders.Add("Authorization", $"Bearer {_apiKey}");
            }
        }
        
        _client.Timeout = Timeout.InfiniteTimeSpan;
    }
    #endregion

    
    // ======================
    //  Supporting Functions
    // ======================
    
    #region Supporting Functions
    /// <summary>
    /// Disposes the HttpClient and internal synchronization primitives. Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _client.Dispose();
        _clientSemaphore.Dispose();
        _rateLimiter.Dispose();
    }

    /// <summary>
    /// Gets the appropriate endpoint path for the embedding request based on protocol.
    /// </summary>
    /// <returns>The endpoint path string.</returns>
    private string GetEmbeddingEndpoint()
    {
        switch (_protocol)
        {
            case Protocol.OpenAI:
            case Protocol.OpenRouter:
                return "v1/embeddings";
            
            case Protocol.Gemini:
                // Gemini uses a different endpoint structure
                return "v1beta/models/{model}:embedContent";
            
            default:
                return "v1/embeddings";
        }
    }

    /// <summary>
    /// Processes the HTTP response and extracts embedding data asynchronously.
    /// </summary>
    /// <param name="response">The HTTP response returned by the server.</param>
    /// <param name="cancellationToken">Cancellation token for reading the response body.</param>
    /// <returns>An EmbeddingResponse object containing the embedding vectors.</returns>
    private async Task<EmbeddingResponse> ProcessHttpResponseAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        Dictionary<string, JsonElement>? data = await response.Content
            .ReadFromJsonAsync<Dictionary<string, JsonElement>>(cancellationToken: cancellationToken);
        
        if (data == null)
            throw new Exception("Invalid server response: null data");

        // Handle different protocol response formats
        switch (_protocol)
        {
            case Protocol.OpenAI:
            case Protocol.OpenRouter:
                return ProcessOpenAIResponse(data);
            
            case Protocol.Gemini:
                return ProcessGeminiResponse(data);
            
            default:
                return ProcessOpenAIResponse(data); // Default to OpenAI format
        }
    }

    /// <summary>
    /// Processes OpenAI-format embedding response.
    /// </summary>
    private EmbeddingResponse ProcessOpenAIResponse(Dictionary<string, JsonElement> data)
    {
        if (!data.TryGetValue("data", out var dataArray))
            throw new Exception("Invalid OpenAI embedding response: missing 'data' field");

        var embeddingResponse = new EmbeddingResponse
        {
            Data = new List<EmbeddingData>(),
            Inputs = new List<string>(),
            Model = data.TryGetValue("model", out var modelElement) ? modelElement.GetString() ?? "" : "",
            Object = data.TryGetValue("object", out var objectElement) ? objectElement.GetString() ?? "list" : "list"
        };

        // Parse usage if available
        if (data.TryGetValue("usage", out var usageElement))
        {
            embeddingResponse.Usage = new Dictionary<string, int>();
            if (usageElement.TryGetProperty("prompt_tokens", out var promptTokens))
                embeddingResponse.Usage["prompt_tokens"] = promptTokens.GetInt32();
            if (usageElement.TryGetProperty("total_tokens", out var totalTokens))
                embeddingResponse.Usage["total_tokens"] = totalTokens.GetInt32();
        }

        // Parse embedding data
        foreach (var item in dataArray.EnumerateArray())
        {
            var embeddingData = new EmbeddingData
            {
                Index = item.TryGetProperty("index", out var indexElement) ? indexElement.GetInt32() : 0,
                Object = item.TryGetProperty("object", out var objElement) ? objElement.GetString() ?? "embedding" : "embedding"
            };

            if (item.TryGetProperty("embedding", out var embeddingElement))
            {
                var embeddingList = new List<float>();
                foreach (var value in embeddingElement.EnumerateArray())
                {
                    embeddingList.Add((float)value.GetDouble());
                }
                embeddingData.Embedding = embeddingList.ToArray();
            }

            embeddingResponse.Data.Add(embeddingData);
        }

        return embeddingResponse;
    }

    /// <summary>
    /// Processes Gemini-format embedding response.
    /// </summary>
    private EmbeddingResponse ProcessGeminiResponse(Dictionary<string, JsonElement> data)
    {
        var embeddingResponse = new EmbeddingResponse
        {
            Data = new List<EmbeddingData>(),
            Inputs = new List<string>(),
            Model = "gemini",
            Object = "list"
        };

        // Gemini returns embedding in a different format
        if (data.TryGetValue("embedding", out var embeddingElement))
        {
            var embeddingData = new EmbeddingData
            {
                Index = 0,
                Object = "embedding"
            };

            if (embeddingElement.TryGetProperty("values", out var valuesElement))
            {
                var embeddingList = new List<float>();
                foreach (var value in valuesElement.EnumerateArray())
                {
                    embeddingList.Add((float)value.GetDouble());
                }
                embeddingData.Embedding = embeddingList.ToArray();
            }

            embeddingResponse.Data.Add(embeddingData);
        }

        return embeddingResponse;
    }
    
    /// <summary>
    /// Makes an asynchronous HTTP POST request with the provided JSON body to the API.
    /// </summary>
    /// <param name="endpoint">The relative endpoint path to post to.</param>
    /// <param name="body">The serialized JSON request body (re-wrapped in fresh StringContent per attempt).</param>
    /// <param name="timeout">Per-attempt timeout duration.</param>
    /// <param name="retryAttemptLimitOverride">Optional per-model override for maximum retry attempts.</param>
    /// <param name="cancellationToken">A token to cancel the request.</param>
    /// <returns>An EmbeddingResponse containing the embedding vectors from the API.</returns>
    private async Task<EmbeddingResponse> MakeRequestAsync(
        string endpoint,
        string body,
        TimeSpan timeout,
        int? retryAttemptLimitOverride,
        CancellationToken cancellationToken)
    {
        int retryAttempt = 0;
        int retryLimit = retryAttemptLimitOverride ?? _retryAttemptLimit;

        while (true)
        {
            using HttpRequestMessage request = new(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };

            using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            requestCts.CancelAfter(timeout);

            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, requestCts.Token);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is HttpRequestException || ex is TimeoutException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested))
            {
                Exception effectiveEx = ex is OperationCanceledException
                    ? new TimeoutException($"Embedding request to '{endpoint}' timed out after {timeout.TotalSeconds}s.", ex)
                    : ex;

                if (retryAttempt >= retryLimit)
                {
                    if (ReferenceEquals(effectiveEx, ex))
                        throw;
                    throw effectiveEx;
                }

                double delaySeconds = InferenceHttpClient.ApplyJitter(_retryInitialDelaySeconds * Math.Pow(2, retryAttempt));
                Util.Log($"Embedding API request failed ({effectiveEx.Message}). Retrying in {delaySeconds:0.##} seconds.");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                retryAttempt++;
                continue;
            }

            using (response)
            {
                if (response.IsSuccessStatusCode)
                {
                    try
                    {
                        return await ProcessHttpResponseAsync(response, requestCts.Token);
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        throw new TimeoutException($"Timed out reading embedding response body from '{endpoint}' after {timeout.TotalSeconds}s.");
                    }
                }

                string errorMessage = await response.Content.ReadAsStringAsync(requestCts.Token);

                if (retryAttempt >= retryLimit)
                {
                    throw new Exception(
                        $"API request failed after {retryAttempt} retries: " +
                        $"{response.StatusCode} {response.ReasonPhrase}. Details: {errorMessage}");
                }

                double delaySeconds = InferenceHttpClient.ApplyJitter(_retryInitialDelaySeconds * Math.Pow(2, retryAttempt));
                Util.Log($"API request failed: {response.StatusCode}: {errorMessage}\nTrying again in {delaySeconds:0.##} seconds.");
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                retryAttempt++;
            }
        }
    }

    /// <summary>
    /// Executes a request to the AI embeddings service with the specified payload and cancellation token.
    /// </summary>
    /// <param name="endpoint">The endpoint of the AI embeddings service.</param>
    /// <param name="payload">The payload to be sent to the AI embeddings service. It should contain the necessary parameters for the request.</param>
    /// <param name="cancellationToken">A cancellation token that can be used to cancel the request.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains an EmbeddingResponse.</returns>
    /// <param name="timeoutSecondsOverride">Overrides the total request timeout, in seconds.</param>
    /// <param name="retryAttemptLimitOverride">Overrides the configured number of retries for this call.</param>
    private async Task<EmbeddingResponse> ExecuteRequest(
        string endpoint,
        Dictionary<string, object> payload,
        int? timeoutSecondsOverride,
        int? retryAttemptLimitOverride,
        CancellationToken cancellationToken)
    {
        await _clientSemaphore.WaitAsync(cancellationToken);
        try
        {
            await _rateLimiter.EnsureRateLimit(cancellationToken);
            string body = JsonConvert.SerializeObject(payload);
            int effectiveTimeout = timeoutSecondsOverride is > 0 ? timeoutSecondsOverride.Value : _timeoutSeconds;
            return await MakeRequestAsync(endpoint, body, TimeSpan.FromSeconds(effectiveTimeout), retryAttemptLimitOverride, cancellationToken);
        }
        finally
        {
            _clientSemaphore.Release();
        }
    }
    #endregion
    
    
    // ======================
    //  Embedding Functions 
    // ======================
    
    #region Embedding Functions
    /// <summary>
    /// Generates embeddings for a single text input.
    /// </summary>
    /// <param name="input">The text to generate embeddings for.</param>
    /// <param name="model">The model identifier to use for the request. Defaults to the configured default model.</param>
    /// <param name="dimensions">The number of dimensions for the embedding (if supported by the model).</param>
    /// <param name="encodingFormat">The format of the encoding (e.g., "float" or "base64").</param>
    /// <param name="cancellationToken">Cancellation token to cancel the request.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the <see cref="EmbeddingResponse"/> object.</returns>
    /// <param name="taskType">The optional embedding task type.</param>
    /// <param name="timeoutSecondsOverride">Overrides the total request timeout, in seconds.</param>
    /// <param name="retryAttemptLimitOverride">Overrides the configured number of retries for this call.</param>
    public async Task<EmbeddingResponse> GenerateEmbeddingAsync(
        string input,
        string model = "default",
        int? dimensions = null,
        string? encodingFormat = null,
        string? taskType = null,
        int? timeoutSecondsOverride = null,
        int? retryAttemptLimitOverride = null,
        CancellationToken cancellationToken = default)
    {
        return await GenerateEmbeddingsAsync(new[] { input }, model, dimensions, encodingFormat, taskType, timeoutSecondsOverride, retryAttemptLimitOverride, cancellationToken);
    }

    /// <summary>
    /// Generates embeddings for multiple text inputs.
    /// </summary>
    /// <param name="inputs">The array of texts to generate embeddings for.</param>
    /// <param name="model">The model identifier to use for the request. Defaults to the configured default model.</param>
    /// <param name="dimensions">The number of dimensions for the embedding (if supported by the model).</param>
    /// <param name="encodingFormat">The format of the encoding (e.g., "float" or "base64").</param>
    /// <param name="cancellationToken">Cancellation token to cancel the request.</param>
    /// <returns>A task that represents the asynchronous operation. The task result contains the <see cref="EmbeddingResponse"/> object.</returns>
    /// <param name="taskType">The optional embedding task type.</param>
    /// <param name="timeoutSecondsOverride">Overrides the total request timeout, in seconds.</param>
    /// <param name="retryAttemptLimitOverride">Overrides the configured number of retries for this call.</param>
    public async Task<EmbeddingResponse> GenerateEmbeddingsAsync(
        string[] inputs,
        string model = "default",
        int? dimensions = null,
        string? encodingFormat = null,
        string? taskType = null,
        int? timeoutSecondsOverride = null,
        int? retryAttemptLimitOverride = null,
        CancellationToken cancellationToken = default)
    {
        model = model == "default" ? _defaultModel : model;

        // Build the request based on protocol
        Dictionary<string, object> parameters;
        string endpoint;

        switch (_protocol)
        {
            case Protocol.OpenAI:
            case Protocol.OpenRouter:
                endpoint = GetEmbeddingEndpoint();
                parameters = new Dictionary<string, object>
                {
                    { "model", model },
                    { "input", inputs.Length == 1 ? (object)inputs[0] : inputs }
                };

                if (dimensions.HasValue)
                    parameters.Add("dimensions", dimensions.Value);

                if (!string.IsNullOrEmpty(encodingFormat))
                    parameters.Add("encoding_format", encodingFormat);

                // OpenAI's embeddings endpoint has no task-type concept; it is intentionally not sent here.
                break;

            case Protocol.Gemini:
                // Gemini has different endpoint and payload structure
                endpoint = GetEmbeddingEndpoint().Replace("{model}", model);
                
                // Gemini expects different payload format
                parameters = new Dictionary<string, object>
                {
                    { "content", new Dictionary<string, object>
                        {
                            { "parts", new[] { new Dictionary<string, string> { { "text", inputs[0] } } } }
                        }
                    }
                };
                
                // Gemini's embedContent accepts an optional top-level taskType
                // (e.g. RETRIEVAL_QUERY, RETRIEVAL_DOCUMENT, SEMANTIC_SIMILARITY, CLASSIFICATION).
                if (!string.IsNullOrEmpty(taskType))
                    parameters.Add("taskType", taskType);

                // Note: Gemini currently doesn't support batch embeddings in the same way
                if (inputs.Length > 1)
                {
                    Util.Log("Warning: Gemini embedding client processes only the first input in batch requests");
                }

                break;

            default:
                // Default to OpenAI format
                endpoint = GetEmbeddingEndpoint();
                parameters = new Dictionary<string, object>
                {
                    { "model", model },
                    { "input", inputs.Length == 1 ? (object)inputs[0] : inputs }
                };
                break;
        }

        var response = await ExecuteRequest(endpoint, parameters, timeoutSecondsOverride, retryAttemptLimitOverride, cancellationToken);
        
        // Store the original inputs in the response
        response.Inputs = inputs.ToList();
        
        return response;
    }
    #endregion
}
