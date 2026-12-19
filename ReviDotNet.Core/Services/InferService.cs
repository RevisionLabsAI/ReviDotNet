// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Collections;
using System.Data;
using System.Runtime.CompilerServices;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;

namespace Revi;

/// <summary>
/// DI service implementation of <see cref="IInferService"/>. Wraps LLM completion logic that was
/// previously on the static <c>Infer</c> class, using injected registry services instead of
/// static manager calls.
/// </summary>
/// <param name="prompts">The prompt registry.</param>
/// <param name="models">The model registry.</param>
/// <param name="providers">The provider registry.</param>
/// <param name="logger">The logger.</param>
/// <param name="providerAvailability">
/// Optional host-supplied provider health. When registered, automatic model selection skips a model
/// whose provider is out of service, and a non-streaming call whose provider fails in a way that
/// reflects its health is retried once on the next available provider. Without it, selection is
/// unchanged. See <see cref="IInferenceProviderAvailability"/>.
/// </param>
public sealed class InferService(
    IPromptManager prompts,
    IModelManager models,
    IProviderManager providers,
    IReviLogger<InferService> logger,
    IInferenceProviderAvailability? providerAvailability = null) : IInferService
{
    /// <summary>The validated logger dependency retained by the service constructor.</summary>
    private readonly IReviLogger<InferService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    // ===================
    //  Inference Calling
    // ===================

    #region Completion Inference

    /// <inheritdoc/>
    public async Task<CompletionResult?> Completion(
        Prompt prompt,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        Type? outputType = null,
        CancellationToken token = default,
        bool directRoute = false)
    {
        // The explicit modelName rides along so Forge can honor it the way a direct route would;
        // without it an explicit model request silently degrades to Forge's own routing choice.
        if (ForgeManager.IsConfigured && ForgeManager.Client is not null && !directRoute)
            return await ForgeManager.Client.GenerateAsync(prompt, inputs, token, modelName);

        CompletionResult? result = null;

        ModelProfile foundModel = FindModel(prompt, modelProfile, modelName);

        if (await FilterCheck(prompt, inputs, token))
            throw new SecurityException("FilterCheck failed!");

        // Only an automatically routed call may move to another model; a caller that named a model
        // asked for that model, and substituting it would change quality and cost behind their back.
        bool autoSelected = modelProfile is null && string.IsNullOrEmpty(modelName);

        DateTime startTime = DateTime.UtcNow;
        bool inferenceSuccess = false;
        try
        {
            InferenceAttempt attempt = await RunCompletionAttempt(prompt, foundModel, inputs, outputType, token);

            // One failover, to the next available provider, when the provider itself failed — no
            // credits, a rejected key, a rate limit that outlasted its retries. Before this, a Gemini
            // account with no credit failed every search submission for two days while every other
            // provider was healthy. The failed provider is excluded outright (not just reported to the
            // host's health tracker) so the retry cannot land back on it.
            if (attempt.Result is null && autoSelected && !token.IsCancellationRequested
                && ShouldFailOver(attempt.ProviderFailure))
            {
                string failedProvider = AutomaticModelSelector.ProviderOf(foundModel);
                ModelProfile? alternative = SelectAutomaticModel(prompt, excludedProviders: [failedProvider]);
                if (alternative is not null)
                {
                    Util.Log($"InferService: prompt '{prompt.Name}' failed on provider '{failedProvider}' " +
                             $"({attempt.ProviderFailure!.Kind}); retrying once on '{alternative.Name}' " +
                             $"(provider '{AutomaticModelSelector.ProviderOf(alternative)}').");
                    foundModel = alternative;
                    attempt = await RunCompletionAttempt(prompt, foundModel, inputs, outputType, token);
                }
            }

            result = attempt.Result;
            inferenceSuccess = result is not null;
        }
        finally
        {
            if (directRoute && ForgeManager.Reporter is not null)
            {
                ForgeManager.Reporter.ReportAndForget(new ForgeDirectUsageReport
                {
                    ClientId = ForgeManager.Config?.ClientId ?? "unknown",
                    PromptName = prompt.Name,
                    ModelName = foundModel.Name,
                    ProviderName = foundModel.Provider?.Name ?? string.Empty,
                    Success = inferenceSuccess,
                    InputTokens = result?.InputTokens ?? 0,
                    OutputTokens = result?.OutputTokens ?? 0,
                    LatencyMs = (long)(DateTime.UtcNow - startTime).TotalMilliseconds,
                    WasStreaming = false
                });
            }
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task<CompletionResult?> Completion(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        Type? outputType = null,
        CancellationToken token = default)
    {
        return await Completion(
            FindPrompt(promptName),
            inputs,
            modelProfile,
            modelName,
            outputType,
            token);
    }

    #endregion

    #region Streaming Inference

    /// <inheritdoc/>
    public async IAsyncEnumerable<string> CompletionStream(
        Prompt prompt,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        Type? outputType = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default,
        bool directRoute = false)
    {
        // The explicit modelName rides along so Forge can honor it the way a direct route would;
        // without it an explicit model request silently degrades to Forge's own routing choice.
        if (ForgeManager.IsConfigured && ForgeManager.Client is not null && !directRoute)
        {
            await foreach (string chunk in ForgeManager.Client.GenerateStreamAsync(prompt, inputs, cancellationToken, modelName))
                yield return chunk;
            yield break;
        }

        ModelProfile foundModel = FindModel(prompt, modelProfile, modelName);

        if (await FilterCheck(prompt, inputs, cancellationToken))
            throw new SecurityException("FilterCheck failed!");

        // Model-level [[override-settings]] completion-type overrides the prompt's value when set.
        CompletionType type = foundModel.CompletionType ?? Util.ResolveCompletionType(prompt.CompletionType);

        IAsyncEnumerable<string> streamResult;

        switch (type)
        {
            case CompletionType.ChatOnly:
                List<Message> msgs = CompletionChat.BuildMessages(prompt, foundModel, inputs);
                streamResult = CallStreamingInference(msgs, prompt, foundModel, outputType, cancellationToken);
                break;

            case CompletionType.PromptOnly:
                string promptStr = CompletionPrompt.BuildString(prompt, foundModel, inputs);
                streamResult = CallStreamingInference(promptStr, prompt, foundModel, outputType, cancellationToken);
                break;

            case CompletionType.PromptChatOne:
            case CompletionType.PromptChatMulti:
            {
                if (foundModel.EffectiveSupportsPromptCompletion)
                {
                    string ps = CompletionPrompt.BuildString(prompt, foundModel, inputs);
                    streamResult = CallStreamingInference(ps, prompt, foundModel, outputType, cancellationToken);
                }
                else
                {
                    List<Message> ms = CompletionChat.BuildMessages(prompt, foundModel, inputs, singleMessageExamples: type == CompletionType.PromptChatOne);
                    streamResult = CallStreamingInference(ms, prompt, foundModel, outputType, cancellationToken);
                }
                break;
            }

            default:
                throw new Exception($"Unexpected completion type: '{prompt.CompletionType}'");
        }

        bool reportToForge = directRoute && ForgeManager.Reporter is not null;
        StringBuilder? outputAccumulator = reportToForge ? new StringBuilder() : null;
        DateTime streamStart = DateTime.UtcNow;
        bool streamedSuccessfully = false;

        try
        {
            await foreach (string chunk in streamResult)
            {
                outputAccumulator?.Append(chunk);
                yield return chunk;
            }
            streamedSuccessfully = true;
        }
        finally
        {
            if (reportToForge && ForgeManager.Reporter is not null)
            {
                string inputText = (prompt.System ?? "") + (prompt.Instruction ?? "")
                                   + string.Join("", inputs?.Select(i => i.Text) ?? []);
                ForgeManager.Reporter.ReportAndForget(new ForgeDirectUsageReport
                {
                    ClientId = ForgeManager.Config?.ClientId ?? "unknown",
                    PromptName = prompt.Name,
                    ModelName = foundModel.Name,
                    ProviderName = foundModel.Provider?.Name ?? string.Empty,
                    Success = streamedSuccessfully,
                    InputTokens = Util.EstTokenCountFromCharCount(inputText.Length),
                    OutputTokens = Util.EstTokenCountFromCharCount(outputAccumulator?.Length ?? 0),
                    LatencyMs = (long)(DateTime.UtcNow - streamStart).TotalMilliseconds,
                    WasStreaming = true
                });
            }
        }
    }

    #endregion


    // ===================
    //  Object Converters
    // ===================

    #region Object Converters

    /// <inheritdoc/>
    public async Task<T?> ToObject<T>(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        int retryAttempt = 0,
        int? originalRetryLimit = null,
        CancellationToken token = default)
    {
        (T? value, _) = await ToObjectCore<T>(
            promptName, inputs, modelProfile, modelName, retryAttempt, originalRetryLimit, token);
        return value;
    }

    /// <inheritdoc/>
    public async Task<T?> ToObject<T>(
        string promptName,
        Input? input,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToObject<T>(promptName, inputs, modelProfile, modelName, token: token);
    }

    /// <inheritdoc/>
    public async Task<(T? Value, CompletionResult? Usage)> ToObjectWithUsage<T>(
        string promptName,
        List<Input>? inputs,
        ModelProfile? model = null,
        string? modelName = null,
        CancellationToken ct = default)
    {
        return await ToObjectCore<T>(promptName, inputs, model, modelName, 0, null, ct);
    }

    /// <summary>
    /// Shared implementation behind <see cref="ToObject{T}(string,List{Input}?,ModelProfile?,string?,int,int?,CancellationToken)"/>
    /// and <see cref="ToObjectWithUsage{T}"/>. Runs the completion, extracts/repairs/validates the JSON, and
    /// (on validation failure) retries. Returns both the deserialized object and the <see cref="CompletionResult"/>
    /// from the final completion that produced it (the json-fixer result when remediation ran).
    /// </summary>
    private async Task<(T? Value, CompletionResult? Usage)> ToObjectCore<T>(
        string promptName,
        List<Input>? inputs,
        ModelProfile? modelProfile,
        string? modelName,
        int retryAttempt,
        int? originalRetryLimit,
        CancellationToken token)
    {
        Type outputType = typeof(T);
        T? newObject = default;
        string? extractedJson = null;

        Prompt prompt = FindPrompt(promptName);

        if (prompt.RequestJson is false)
            throw new Exception($"InferService.ToObject: RequestJson is false for prompt '{prompt.Name}'");

        // Once per prompt and type: an example that contradicts the schema is the usual reason a
        // strict provider rejects an otherwise-good prompt, and the log line names the example.
        JsonOutputValidation.WarnIfExamplesDoNotConform(prompt, outputType);

        CompletionResult? result = await Completion(prompt, inputs, modelProfile, modelName, outputType, token);

        try
        {
            extractedJson = Util.ExtractJson(result?.Selected, prompt.ChainOfThought);

            // A lax provider can hand back the answer wrapped under a type-name key the examples
            // taught; take the inner object when that is what actually conforms.
            if (!string.IsNullOrEmpty(extractedJson)
                && JsonOutputValidation.TryUnwrapSingleRoot(extractedJson, outputType, prompt.Name ?? promptName, out string unwrappedJson))
            {
                extractedJson = unwrappedJson;
            }

            if (string.IsNullOrEmpty(extractedJson))
            {
                string serializedResult = JsonConvert.SerializeObject(result, Formatting.Indented);
                throw new NoNullAllowedException(
                    $"InferToObject(): json was null or empty: \n'''\n{serializedResult}\n'''\n");
            }

            JsonSerializerSettings settings = new()
                { Converters = new List<JsonConverter> { new StringEnumConverter() } };
            newObject = JsonConvert.DeserializeObject<T>(extractedJson, settings);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            if (string.IsNullOrEmpty(extractedJson))
            {
                // No parseable JSON region at all. With no output text either, remediation has nothing
                // to work with — bail. But when the model DID produce text, hand the raw output to the
                // json-fixer instead of dropping it: near-JSON that defeats extraction (e.g. a string
                // value containing unescaped double quotes) is usually one edit from valid.
                if (string.IsNullOrWhiteSpace(result?.Selected))
                {
                    Util.Log($"WARNING: Missing JSON from InferService.ToObject output: \n{e.Message}\n");
                    return (default, result);
                }

                Util.Log($"WARNING: No parseable JSON region in InferService.ToObject output; sending raw output to json-fixer.\n{e.Message}\n");
                extractedJson = result.Selected;
            }

            Util.Log($"WARNING: Caught faulty JSON output:\n'''{extractedJson}\n'''");
            if (Util.IsDumpEnabled)
            {
                string dump = $"Faulty JSON!\nPrompt: {prompt.Name}\nFull Prompt: {result?.FullPrompt}\nOutput: {result?.Selected}";
                await Util.DumpLog(dump, "faultyjson");
            }

            // Remediation is best-effort: resolve the json-fixer prompt null-safely so its absence
            // skips repair instead of throwing. A default json-fixer ships embedded with ReviDotNet.Core.
            Prompt? jsonFixer = prompts.Get("json-fixer");
            if (jsonFixer is null)
            {
                Util.Log("No 'json-fixer' prompt available; skipping JSON remediation.");
            }
            else
            {
                result = await Completion(
                    jsonFixer,
                    [
                        new Input("Schema", Util.JsonStringFromType(outputType)),
                        new Input("Bad JSON", extractedJson)
                    ],
                    null,
                    null,
                    outputType,
                    token);

                extractedJson = Util.ExtractJson(result?.Selected, prompt.ChainOfThought);
                if (!string.IsNullOrEmpty(extractedJson)
                    && JsonOutputValidation.TryUnwrapSingleRoot(extractedJson, outputType, prompt.Name ?? promptName, out string unwrappedRepair))
                {
                    extractedJson = unwrappedRepair;
                }

                try
                {
                    if (!string.IsNullOrEmpty(extractedJson))
                    {
                        JsonSerializerSettings settings = new()
                            { Converters = new List<JsonConverter> { new StringEnumConverter() } };
                        newObject = JsonConvert.DeserializeObject<T>(extractedJson, settings);
                    }
                }
                catch
                {
                    Util.Log($"JSON remediation FAILED with output:\n {extractedJson}\n\n");
                }
                finally
                {
                    Util.Log($"JSON remediation {(newObject is not null ? "SUCCEEDED!" : "FAILED")}");
                }
            }
        }

        // Schema validation is the backstop for providers without on-wire enforcement (json-object
        // mode, guidance-disabled models); it shares ValidateObject's require-valid-output gate and
        // feeds the same retry path.
        T? castObject = (T?)Convert.ChangeType(newObject, typeof(T));
        bool schemaConformant = prompt.RequireValidOutput is false
            || JsonOutputValidation.ConformsToType(extractedJson, outputType, prompt.Name ?? promptName);
        if (ValidateObject<T>(castObject, prompt) && schemaConformant)
            return (castObject, result);

        Util.Log($"InferService.ToObject() object was invalid for prompt '{prompt.Name}'");

        if (originalRetryLimit is null)
            originalRetryLimit = prompt.RetryAttempts;

        if (retryAttempt < (originalRetryLimit ?? 0))
        {
            Util.Log($"Retrying InferService.ToObject() for prompt '{prompt.Name}'");

            string promptToRetry = promptName;
            if (prompt.RetryPrompt is not null)
                promptToRetry = prompt.RetryPrompt;

            return await ToObjectCore<T>(promptToRetry, inputs, modelProfile, modelName, retryAttempt + 1, originalRetryLimit, token);
        }

        return (castObject, result);
    }

    /// <inheritdoc/>
    public async Task<JObject?> ToJObject(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        JObject? newObject = null;
        try
        {
            string? output = await ToString(promptName, inputs, modelProfile, modelName, token);
            if (output is not null)
                newObject = JObject.Parse(output);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Console.WriteLine(e);
        }
        return newObject;
    }

    /// <inheritdoc/>
    public async Task<JObject?> ToJObject(
        string promptName,
        Input? input = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToJObject(promptName, inputs, modelProfile, modelName, token);
    }

    /// <inheritdoc/>
    public async Task<bool?> ToBool(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        string? result = await ToString(promptName, inputs, modelProfile, modelName, token);
        return Util.ParseBool(result);
    }

    /// <inheritdoc/>
    public async Task<bool?> ToBool(
        string promptName,
        Input? input = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToBool(promptName, inputs, modelProfile, modelName, token);
    }

    #endregion


    // ===================
    //  Enum Converters
    // ===================

    #region Enum Converters

    /// <inheritdoc/>
    public async Task<TEnum> ToEnum<TEnum>(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        bool includeEnumValues = false,
        int retryAttempt = 0,
        int? originalRetryLimit = null,
        CancellationToken token = default) where TEnum : struct, Enum
    {
        Type enumType = typeof(TEnum);
        TEnum parsedValue = default;
        string? rawOutput = null;

        Prompt prompt = FindPrompt(promptName);

        if (includeEnumValues)
        {
            inputs ??= [];
            if (!inputs.Any(i => string.Equals(i.Label, "Enum Values", StringComparison.OrdinalIgnoreCase)))
                inputs.Add(new Input("Enum Values", Util.EnumNamesToString(enumType)));
        }

        CompletionResult? result = await Completion(prompt, inputs, modelProfile, modelName, null, token);
        rawOutput = result?.Selected;

        if (TryParseEnum(rawOutput, out parsedValue))
            return parsedValue;

        try
        {
            Prompt? fixer = prompts.Get("enum-fixer");
            if (fixer is not null)
            {
                List<Input> fixInputs =
                [
                    new Input("Enum Values", Util.EnumNamesToString(enumType)),
                    new Input("Bad Output", rawOutput ?? string.Empty),
                    new Input("Instruction", "Convert the input into exactly one of the enum names and output ONLY that enum name.")
                ];
                CompletionResult? fixResult = await Completion(fixer, fixInputs, modelProfile, modelName, null, token);
                if (TryParseEnum(fixResult?.Selected, out parsedValue))
                    return parsedValue;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Util.Log($"Enum remediation attempt failed: {e.Message}");
        }

        if (originalRetryLimit is null)
            originalRetryLimit = prompt.RetryAttempts;

        if (retryAttempt < (originalRetryLimit ?? 0))
        {
            Util.Log($"Retrying InferService.ToEnum() for prompt '{prompt.Name}'");

            string promptToRetry = promptName;
            if (prompt.RetryPrompt is not null)
                promptToRetry = prompt.RetryPrompt;

            return await ToEnum<TEnum>(promptToRetry, inputs, modelProfile, modelName, includeEnumValues, retryAttempt + 1, originalRetryLimit, token);
        }

        return parsedValue;
    }

    /// <inheritdoc/>
    public async Task<TEnum> ToEnum<TEnum>(
        string promptName,
        Input? input,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        bool includeEnumValues = false,
        CancellationToken token = default) where TEnum : struct, Enum
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToEnum<TEnum>(promptName, inputs, modelProfile, modelName, includeEnumValues, token: token);
    }

    #endregion


    // =======================
    //  Convenience Overloads
    // =======================

    #region String Overloads

    /// <inheritdoc/>
    public async Task<string?> ToString(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        CompletionResult? result = await Completion(promptName, inputs, modelProfile, modelName, token: token);
        return result?.Selected;
    }

    /// <inheritdoc/>
    public async Task<string?> ToString(
        string promptName,
        Input? input,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToString(promptName, inputs, modelProfile, modelName, token);
    }

    /// <inheritdoc/>
    public async Task<List<string>> ToStringList(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        int retryAttempt = 0,
        int? originalRetryLimit = null,
        CancellationToken token = default)
    {
        Prompt prompt = FindPrompt(promptName);
        try
        {
            CompletionResult? completion = await Completion(prompt, inputs, modelProfile, modelName, token: token);

            if (completion is null)
                throw new Exception("InferService.ToStringList(): Null completion!");

            if (string.IsNullOrEmpty(completion.Selected))
                throw new Exception("InferService.ToStringList(): Null or empty selected string!");

            return completion.Selected.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .ToList();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            if (originalRetryLimit is null)
                originalRetryLimit = prompt.RetryAttempts;

            if (retryAttempt < (originalRetryLimit ?? 0))
            {
                Util.Log($"Retrying InferService.ToStringList() for prompt '{prompt.Name}'");

                string promptToRetry = promptName;
                if (prompt.RetryPrompt is not null)
                    promptToRetry = prompt.RetryPrompt;

                return await ToStringList(promptToRetry, inputs, modelProfile, modelName, retryAttempt + 1, originalRetryLimit, token);
            }

            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<List<string>> ToStringList(
        string promptName,
        Input? input,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToStringList(promptName, inputs, modelProfile, modelName, token: token);
    }

    /// <inheritdoc/>
    public async Task<List<string>> ToStringListClean(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<string> lines = await ToStringList(promptName, inputs, modelProfile, modelName, token: token);
        return lines
            .Select(Util.StripListMarker)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToList();
    }

    /// <inheritdoc/>
    public async Task<List<string>> ToStringListClean(
        string promptName,
        Input? input,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToStringListClean(promptName, inputs, modelProfile, modelName, token: token);
    }

    /// <inheritdoc/>
    public async Task<List<string>> ToStringListLimited(
        string promptName,
        List<Input>? inputs = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        int? maxLines = null,
        Func<string, bool>? evaluator = null,
        CancellationToken token = default)
    {
        List<string> lines = [];
        StringBuilder currentLine = new();
        StringBuilder allContent = new();
        int completedLineCount = 0;

        using CancellationTokenSource internalCts = CancellationTokenSource.CreateLinkedTokenSource(token);

        try
        {
            Prompt prompt = FindPrompt(promptName);
            IAsyncEnumerable<string> streamResult = CompletionStream(
                prompt, inputs, modelProfile, modelName, null, internalCts.Token);

            await foreach (string chunk in streamResult)
            {
                allContent.Append(chunk);

                foreach (char c in chunk)
                {
                    if (c == '\n')
                    {
                        string completedLine = currentLine.ToString().Trim();
                        if (!string.IsNullOrEmpty(completedLine))
                        {
                            lines.Add(completedLine);
                            completedLineCount++;
                        }
                        currentLine.Clear();

                        if (maxLines.HasValue && completedLineCount >= maxLines.Value)
                        {
                            internalCts.Cancel();
                            return lines;
                        }

                        if (evaluator?.Invoke(allContent.ToString()) == true)
                        {
                            internalCts.Cancel();
                            return lines;
                        }
                    }
                    else if (c != '\r')
                    {
                        currentLine.Append(c);
                    }
                }
            }

            string finalLine = currentLine.ToString().Trim();
            if (!string.IsNullOrEmpty(finalLine))
                lines.Add(finalLine);
        }
        catch (OperationCanceledException) when (internalCts.Token.IsCancellationRequested && !token.IsCancellationRequested)
        {
            string finalLine = currentLine.ToString().Trim();
            if (!string.IsNullOrEmpty(finalLine))
                lines.Add(finalLine);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            Util.Log($"ToStringListLimited exception: {e.Message}");
            throw;
        }

        return lines;
    }

    /// <inheritdoc/>
    public async Task<List<string>> ToStringListLimited(
        string promptName,
        Input? input = null,
        ModelProfile? modelProfile = null,
        string? modelName = null,
        int? maxLines = null,
        Func<string, bool>? evaluator = null,
        CancellationToken token = default)
    {
        List<Input>? inputs = input is not null ? [input] : null;
        return await ToStringListLimited(promptName, inputs, modelProfile, modelName, maxLines, evaluator, token);
    }

    #endregion


    // ======================
    //  Helpers
    // ======================

    #region Helpers

    /// <inheritdoc/>
    public Prompt FindPrompt(string name)
    {
        Prompt? found = prompts.Get(name);
        if (found is null)
            throw new Exception($"Could not find specified prompt: {name}");
        return found;
    }

    /// <summary>Resolves a provider by name; throws if not found.</summary>
    public ProviderProfile FindProvider(Prompt prompt, string provider)
    {
        ProviderProfile? found = providers.Get(provider);
        if (found is null)
            throw new Exception($"Could not find specified provider: {provider}");
        return found;
    }

    /// <inheritdoc/>
    public string? ListInputs(ModelProfile model, List<Input>? inputs)
    {
        if (inputs is null || !inputs.Any())
            return null;

        string? templateLine = model.InputItemMulti;
        if (inputs.Count == 1)
            templateLine = model.InputItem;

        string inputString = "";
        for (int num = 0; num < inputs.Count; ++num)
        {
            string line = templateLine ?? throw new InvalidOperationException($"Model '{model.Name}' is missing its {(inputs.Count == 1 ? "single-item" : "multi-item")} input template.");
            line = line.Replace("{iterator}", (num + 1).ToString());
            line = line.Replace("{label}", inputs[num].Label);
            line = line.Replace("{text}", inputs[num].Text);
            inputString += line;
        }

        return inputString;
    }

    #endregion


    // ======================
    //  Private Implementation
    // ======================

    #region Private Implementation

    /// <summary>
    /// The outcome of one non-streaming inference attempt: the result, or null with the provider
    /// failure that ended it when the call failed at the provider.
    /// </summary>
    /// <param name="Result">The completion, or null when the call produced none.</param>
    /// <param name="ProviderFailure">The classified provider failure, when that is why there is no result.</param>
    private readonly record struct InferenceAttempt(CompletionResult? Result, InferenceProviderException? ProviderFailure);

    /// <summary>
    /// Builds the request for <paramref name="model"/> in the completion form it takes and runs one
    /// inference call on it.
    /// </summary>
    /// <param name="prompt">The prompt.</param>
    /// <param name="model">The model to run on.</param>
    /// <param name="inputs">The prompt inputs.</param>
    /// <param name="outputType">The structured output type, if any.</param>
    /// <param name="token">Cancellation.</param>
    /// <returns>The attempt's outcome.</returns>
    private async Task<InferenceAttempt> RunCompletionAttempt(
        Prompt prompt,
        ModelProfile model,
        List<Input>? inputs,
        Type? outputType,
        CancellationToken token)
    {
        // Model-level [[override-settings]] completion-type overrides the prompt's value when set.
        CompletionType type = model.CompletionType ?? Util.ResolveCompletionType(prompt.CompletionType);

        switch (type)
        {
            case CompletionType.ChatOnly:
                return await CallInference(CompletionChat.BuildMessages(prompt, model, inputs), prompt, model, outputType, token);

            case CompletionType.PromptOnly:
                return await CallInference(CompletionPrompt.BuildString(prompt, model, inputs), prompt, model, outputType, token);

            case CompletionType.PromptChatOne:
            case CompletionType.PromptChatMulti:
                if (model.EffectiveSupportsPromptCompletion)
                    return await CallInference(CompletionPrompt.BuildString(prompt, model, inputs), prompt, model, outputType, token);

                // PromptChatOne packs examples into one user message; PromptChatMulti uses separate messages.
                return await CallInference(
                    CompletionChat.BuildMessages(prompt, model, inputs, singleMessageExamples: type == CompletionType.PromptChatOne),
                    prompt, model, outputType, token);

            default:
                throw new Exception($"Unexpected completion type: '{prompt.CompletionType}'");
        }
    }

    private async Task<InferenceAttempt> CallInference(
        object promptObject,
        Prompt prompt,
        ModelProfile model,
        Type? outputType = null,
        CancellationToken token = default)
    {
        Util.Log($"InferService.CallInference(prompt: '{prompt.Name}', model: '{model.Name}');");

        CompletionResult? response = null;
        InferenceProviderException? providerFailure = null;
        try
        {
            int totalLength;

            if (model.Provider?.InferenceClient is null)
                throw new Exception("InferenceClient is null!");

            GetGuidance(prompt, model, outputType, out GuidanceType? guidanceType, out string? guidanceString);
            int? inactivityTimeoutSeconds = GetEffectiveInactivityTimeoutSeconds(prompt, model);

            string? geminiSafetyThreshold = model.GeminiSafetyThreshold ?? prompt.GeminiSafetyThreshold;

            switch (promptObject)
            {
                case string promptString:
                {
                    totalLength = promptString.Length;
                    int estInputTokens = Util.EstTokenCountFromCharCount(totalLength);
                    if (model.ContextWindow > 0 && estInputTokens >= model.ContextWindow)
                        throw new Exception("Too many tokens!");

                    response = await model.Provider.InferenceClient.GenerateAsync(
                        prompt: promptString,
                        model: model.ModelString,
                        temperature: (float?)SelectParam(model.Temperature, prompt.Temperature),
                        topK: (int?)SelectParam(model.TopK, prompt.TopK),
                        topP: (float?)SelectParam(model.TopP, prompt.TopP),
                        minP: (float?)SelectParam(model.MinP, prompt.MinP),
                        bestOf: (int?)SelectParam(model.BestOf, prompt.BestOf),
                        maxTokenType: model.MaxTokenType,
                        maxTokens: TokenBudgetGuard.Clamp((int?)SelectParam(model.OutputBudget, prompt.OutputBudget), estInputTokens, model, prompt.Name ?? ""),
                        frequencyPenalty: (float?)SelectParam(model.FrequencyPenalty, prompt.FrequencyPenalty),
                        presencePenalty: (float?)SelectParam(model.PresencePenalty, prompt.PresencePenalty),
                        repetitionPenalty: (float?)SelectParam(model.RepetitionPenalty, prompt.RepetitionPenalty),
                        stopSequences: ToArray(model.StopSequences),
                        guidanceType: guidanceType,
                        guidanceString: guidanceString,
                        useSearchGrounding: (bool?)SelectParam(model.UseSearchGrounding, prompt.UseSearchGrounding),
                        geminiSafetyThreshold: geminiSafetyThreshold,
                        thinking: ComputeThinking(prompt, model),
                        cancellationToken: token,
                        inactivityTimeoutSeconds: inactivityTimeoutSeconds);
                    break;
                }

                case List<Message> messages:
                {
                    totalLength = messages.Sum(msg => msg.Role.Length + msg.Content.Length);
                    int estInputTokens = Util.EstTokenCountFromCharCount(totalLength);
                    if (model.ContextWindow > 0 && estInputTokens >= model.ContextWindow)
                        throw new Exception("Too many tokens!");

                    response = await model.Provider.InferenceClient.GenerateAsync(
                        messages: messages,
                        model: model.ModelString,
                        temperature: (float?)SelectParam(model.Temperature, prompt.Temperature),
                        topK: (int?)SelectParam(model.TopK, prompt.TopK),
                        topP: (float?)SelectParam(model.TopP, prompt.TopP),
                        minP: (float?)SelectParam(model.MinP, prompt.MinP),
                        bestOf: (int?)SelectParam(model.BestOf, prompt.BestOf),
                        maxTokenType: model.MaxTokenType,
                        maxTokens: TokenBudgetGuard.Clamp((int?)SelectParam(model.OutputBudget, prompt.OutputBudget), estInputTokens, model, prompt.Name ?? ""),
                        frequencyPenalty: (float?)SelectParam(model.FrequencyPenalty, prompt.FrequencyPenalty),
                        presencePenalty: (float?)SelectParam(model.PresencePenalty, prompt.PresencePenalty),
                        repetitionPenalty: (float?)SelectParam(model.RepetitionPenalty, prompt.RepetitionPenalty),
                        stopSequences: ToArray(model.StopSequences),
                        guidanceType: guidanceType,
                        guidanceString: guidanceString,
                        useSearchGrounding: (bool?)SelectParam(model.UseSearchGrounding, prompt.UseSearchGrounding),
                        geminiSafetyThreshold: geminiSafetyThreshold,
                        thinking: ComputeThinking(prompt, model),
                        cancellationToken: token,
                        inactivityTimeoutSeconds: inactivityTimeoutSeconds);
                    break;
                }
            }

            // Loop-detection circuit breaker (post-hoc classification): a completed response whose tail is a
            // degenerate repetition loop is flagged with FinishReason = "repetition" so callers and trace
            // consumers see a truthful signal instead of treating looped output as a normal answer.
            if (response is not null &&
                RepetitionDetector.TryDetect(response.Selected, model.LoopDetection, out string loopEvidence))
            {
                Util.Log($"RepetitionDetector: prompt '{prompt.Name}' on model '{model.Name}' produced a degenerate loop — {loopEvidence}");
                response.FinishReason = "repetition";
            }

            // Emit the metadata-only LLM response trace event (matching AgentRunner's exact shape) so
            // ambient usage observers (e.g. WonderBase's ModelUsageObservation) meter direct InferService calls too.
            if (response is not null && (response.InputTokens is > 0 || response.OutputTokens is > 0))
            {
                IReviLogger? usageLogger = logger;
                if (usageLogger is null)
                    ReviServiceLocator.TryGetLogger(out usageLogger);

                usageLogger?.LogDebug(
                    message: $"LLM response (prompt: '{prompt.Name}', model: '{model.Name}')",
                    identifier: AgentReviLogger.Step.LlmResponse,
                    tags: "infer-service llm-response",
                    object2: new
                    {
                        inputTokens = response.InputTokens,
                        outputTokens = response.OutputTokens,
                        model = response.Model ?? model.ModelString,
                        finishReason = response.FinishReason
                    },
                    object2Name: "meta");
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // Log the full exception (type + stack), not just the message: a bare "Object reference
            // not set…" from a provider call is undiagnosable without knowing where it was thrown.
            Util.Log($"InferService.CallInference Exception: \"{e.Message}\"\n{e}");
            providerFailure = FindProviderFailure(e);
        }

        if (Util.IsDumpEnabled)
        {
            string dump = $"CallInference:\n\nMessages:\n{prompt}\n\nOutput:\n";
            await Util.DumpLog(dump, "inference");
        }

        return new InferenceAttempt(response, providerFailure);
    }

    private async IAsyncEnumerable<string> CallStreamingInference(
        object promptObject,
        Prompt prompt,
        ModelProfile model,
        Type? outputType = null,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        Util.Log($"InferService.CallStreamingInference(prompt: '{prompt.Name}', model: '{model.Name}');");

        int totalLength;
        StreamingResult<string> streamResult;

        if (model.Provider?.InferenceClient is null)
            throw new Exception("InferenceClient is null!");

        GetGuidance(prompt, model, outputType, out GuidanceType? guidanceType, out string? guidanceString);
        int? inactivityTimeoutSeconds = GetEffectiveInactivityTimeoutSeconds(prompt, model);

        string? geminiSafetyThreshold = model.GeminiSafetyThreshold ?? prompt.GeminiSafetyThreshold;

        try
        {
            switch (promptObject)
            {
                case string promptString:
                {
                    totalLength = promptString.Length;
                    int estInputTokens = Util.EstTokenCountFromCharCount(totalLength);
                    if (model.ContextWindow > 0 && estInputTokens >= model.ContextWindow)
                        throw new Exception("Too many tokens!");

                    streamResult = model.Provider.InferenceClient.GenerateStreamAsync(
                        prompt: promptString,
                        model: model.ModelString,
                        temperature: (float?)SelectParam(model.Temperature, prompt.Temperature),
                        topK: (int?)SelectParam(model.TopK, prompt.TopK),
                        topP: (float?)SelectParam(model.TopP, prompt.TopP),
                        minP: (float?)SelectParam(model.MinP, prompt.MinP),
                        bestOf: (int?)SelectParam(model.BestOf, prompt.BestOf),
                        maxTokenType: model.MaxTokenType,
                        maxTokens: TokenBudgetGuard.Clamp((int?)SelectParam(model.OutputBudget, prompt.OutputBudget), estInputTokens, model, prompt.Name ?? ""),
                        frequencyPenalty: (float?)SelectParam(model.FrequencyPenalty, prompt.FrequencyPenalty),
                        presencePenalty: (float?)SelectParam(model.PresencePenalty, prompt.PresencePenalty),
                        repetitionPenalty: (float?)SelectParam(model.RepetitionPenalty, prompt.RepetitionPenalty),
                        stopSequences: ToArray(model.StopSequences),
                        guidanceType: guidanceType,
                        guidanceString: guidanceString,
                        useSearchGrounding: (bool?)SelectParam(model.UseSearchGrounding, prompt.UseSearchGrounding),
                        geminiSafetyThreshold: geminiSafetyThreshold,
                        thinking: ComputeThinking(prompt, model),
                        cancellationToken: token,
                        inactivityTimeoutSeconds: inactivityTimeoutSeconds);
                    break;
                }

                case List<Message> messages:
                {
                    totalLength = messages.Sum(msg => msg.Role.Length + msg.Content.Length);
                    int estInputTokens = Util.EstTokenCountFromCharCount(totalLength);
                    if (model.ContextWindow > 0 && estInputTokens >= model.ContextWindow)
                        throw new Exception("Too many tokens!");

                    streamResult = model.Provider.InferenceClient.GenerateStreamAsync(
                        messages: messages,
                        model: model.ModelString,
                        temperature: (float?)SelectParam(model.Temperature, prompt.Temperature),
                        topK: (int?)SelectParam(model.TopK, prompt.TopK),
                        topP: (float?)SelectParam(model.TopP, prompt.TopP),
                        minP: (float?)SelectParam(model.MinP, prompt.MinP),
                        bestOf: (int?)SelectParam(model.BestOf, prompt.BestOf),
                        maxTokenType: model.MaxTokenType,
                        maxTokens: TokenBudgetGuard.Clamp((int?)SelectParam(model.OutputBudget, prompt.OutputBudget), estInputTokens, model, prompt.Name ?? ""),
                        frequencyPenalty: (float?)SelectParam(model.FrequencyPenalty, prompt.FrequencyPenalty),
                        presencePenalty: (float?)SelectParam(model.PresencePenalty, prompt.PresencePenalty),
                        repetitionPenalty: (float?)SelectParam(model.RepetitionPenalty, prompt.RepetitionPenalty),
                        stopSequences: ToArray(model.StopSequences),
                        guidanceType: guidanceType,
                        guidanceString: guidanceString,
                        useSearchGrounding: (bool?)SelectParam(model.UseSearchGrounding, prompt.UseSearchGrounding),
                        geminiSafetyThreshold: geminiSafetyThreshold,
                        thinking: ComputeThinking(prompt, model),
                        cancellationToken: token,
                        inactivityTimeoutSeconds: inactivityTimeoutSeconds);
                    break;
                }

                default:
                    throw new Exception($"Unexpected prompt object type: {promptObject.GetType()}");
            }
        }
        catch (Exception e)
        {
            Util.Log($"InferService.CallStreamingInference Exception: \"{e.Message}\"");
            throw;
        }

        bool hasYieldedAnyChunks = false;

        // Loop-detection circuit breaker (streaming): watch a bounded trailing window (2 * MaxWindow)
        // and STOP CONSUMING when a degenerate repetition loop forms, keeping per-chunk CPU and memory O(1).
        const int maxLoopTailChars = 2 * RepetitionDetector.MaxWindow;
        const int trimTriggerChars = 4 * RepetitionDetector.MaxWindow;
        StringBuilder? loopBuffer = model.LoopDetection is null ? null : new StringBuilder();
        int charsSinceLoopCheck = 0;

        await foreach (string chunk in streamResult.Stream.WithCancellation(token))
        {
            hasYieldedAnyChunks = true;
            yield return chunk;

            if (loopBuffer is null)
                continue;

            loopBuffer.Append(chunk);
            charsSinceLoopCheck += chunk.Length;
            if (charsSinceLoopCheck < 256)
                continue;

            charsSinceLoopCheck = 0;
            if (loopBuffer.Length > trimTriggerChars)
                loopBuffer.Remove(0, loopBuffer.Length - maxLoopTailChars);

            int tailStart = Math.Max(0, loopBuffer.Length - maxLoopTailChars);
            string tail = loopBuffer.ToString(tailStart, loopBuffer.Length - tailStart);
            if (RepetitionDetector.TryDetect(tail, model.LoopDetection, out string loopEvidence))
            {
                Util.Log($"RepetitionDetector: stream for prompt '{prompt.Name}' on model '{model.Name}' entered a degenerate loop; " +
                         $"stopping generation — {loopEvidence}");
                yield break; // enumerator disposal cancels the underlying provider request
            }
        }

        StreamingMetadata metadata = await streamResult.Completion;
        if (!metadata.IsSuccess)
        {
            string errorMsg = $"Streaming failed: {metadata.ErrorMessage}";
            Util.Log(errorMsg);

            if (!hasYieldedAnyChunks)
                throw new Exception($"Streaming inference failed: {metadata.ErrorMessage}");
        }
    }

    private ModelProfile FindModel(Prompt prompt, ModelProfile? modelProfile, string? modelName)
    {
        if (modelProfile is not null)
        {
            if (modelProfile.Enabled)
                return modelProfile;
            throw new Exception($"Specified modelProfile but the model '{modelProfile.Name}' was not enabled.");
        }

        if (!string.IsNullOrEmpty(modelName))
        {
            ModelProfile? found = models.Get(modelName);
            if (found is not null && found.Enabled)
                return found;
            throw new Exception($"Specified modelString but an enabled model named '{modelName}' could not be found.");
        }

        ModelProfile? selected = SelectAutomaticModel(prompt, excludedProviders: null);
        if (selected is not null)
            return selected;

        throw new AggregateException($"Could not find model for prompt '{prompt.Name}'");
    }

    /// <summary>
    /// Selects a model for a prompt that names none: preferred models, then its tier, then tier C,
    /// skipping providers the host reports out of service. See <see cref="AutomaticModelSelector"/>.
    /// </summary>
    /// <param name="prompt">The prompt.</param>
    /// <param name="excludedProviders">Providers to leave out entirely, e.g. the one that just failed this call.</param>
    /// <returns>The model, or null when no candidate qualifies.</returns>
    private ModelProfile? SelectAutomaticModel(Prompt prompt, IReadOnlyCollection<string>? excludedProviders)
    {
        bool isCompletion = prompt.IsCompletion();
        return AutomaticModelSelector.Select(
            prompt.Name,
            prompt.PreferredModels,
            models.Get,
            blocked => models.Find(prompt.MinTier, isCompletion, blocked),
            blocked => models.Find(ModelTier.C, false, blocked),
            prompt.BlockedModels,
            providerAvailability is null ? null : providerAvailability.IsUsable,
            excludedProviders,
            message => Util.Log(message));
    }

    /// <summary>
    /// Whether a failed call should be retried on another provider: the failure reflects the
    /// provider's health (no credits, a rejected key, a permission problem, a rate limit or transient
    /// fault that outlasted its retries) rather than our request. A malformed request or a missing
    /// model would fail the same way anywhere, so those are not retried elsewhere.
    /// </summary>
    /// <param name="failure">The provider failure the call ended with, if any.</param>
    /// <returns><see langword="true"/> when another provider is worth trying.</returns>
    internal static bool ShouldFailOver(InferenceProviderException? failure)
        => failure is not null && failure.Failure.ReflectsProviderHealth;

    /// <summary>
    /// Finds the classified provider failure inside an exception from a provider call, which may
    /// arrive wrapped (an <see cref="AggregateException"/> or an inner exception).
    /// </summary>
    /// <param name="exception">The exception the call threw.</param>
    /// <returns>The provider failure, or null when the call did not fail at the provider.</returns>
    internal static InferenceProviderException? FindProviderFailure(Exception? exception)
    {
        for (int depth = 0; exception is not null && depth < 8; depth++)
        {
            if (exception is InferenceProviderException providerFailure)
                return providerFailure;

            exception = exception is AggregateException { InnerExceptions.Count: > 0 } aggregate
                ? aggregate.InnerExceptions[0]
                : exception.InnerException;
        }

        return null;
    }

    private async Task<bool> FilterCheck(Prompt prompt, List<Input>? inputs, CancellationToken token = default)
    {
        if (string.IsNullOrEmpty(prompt.Filter) || prompt.Filter.ToLower() == "false")
            return false;

        Prompt filterPrompt = FindPrompt(prompt.Filter);

        if (!string.IsNullOrEmpty(filterPrompt.Filter))
            throw new Exception("Filters can't have filters — recursive loops will occur!");

        CompletionResult? result = await Completion(filterPrompt, inputs, null, null, token: token);
        // The filter prompt must emit the canary word for safe input; anything else is treated as injection.
        return !Util.FilterOutputIsSafe(result?.Selected, prompt.FilterCanary, prompt.FilterMatching);
    }

    private static void GetGuidance(
        Prompt prompt,
        ModelProfile model,
        Type? outputType,
        out GuidanceType? guidanceType,
        out string? guidanceString)
    {
        guidanceType = null;
        guidanceString = null;

        if (outputType is null)
            return;

        ProviderProfile? provider = model.Provider;
        if (provider is null) return;
        if (!provider.SupportsGuidance ?? false)
        {
            Util.Log($"GetGuidance: Provider {provider.Name} does not support guidance");
            GuidanceCapability.WarnIfIneffective(prompt, model, guidanceType, guidanceString);
            return;
        }

        // A model rcfg's [[override-settings]] guidance-schema-type wins over the prompt's strategy —
        // e.g. disable strict guidance on a model whose host can't enforce it (Groq's llama models).
        GuidanceSchemaType? effectiveSchema = model.GuidanceSchemaType ?? prompt.GuidanceSchema;

        try
        {
            switch (effectiveSchema)
            {
                case GuidanceSchemaType.Disabled:
                    guidanceType = GuidanceType.Disabled;
                    break;

                case GuidanceSchemaType.Default:
                {
                    // Defer to the provider's default schema strategy (which may itself be auto or manual).
                    GuidanceSchemaType? providerDefault = provider.DefaultGuidanceType;
                    if (providerDefault is not null and not GuidanceSchemaType.Default)
                        GuidanceResolver.Resolve(
                            providerDefault.Value,
                            provider.DefaultGuidanceString,
                            outputType,
                            prompt.ChainOfThought ?? false,
                            out guidanceType,
                            out guidanceString);
                    break;
                }

                case GuidanceSchemaType.JsonManual:
                    guidanceType = GuidanceType.Json;
                    guidanceString = prompt.Schema;
                    break;

                case GuidanceSchemaType.JsonAuto:
                    guidanceType = GuidanceType.Json;
                    guidanceString = Util.JsonStringFromType(outputType);
                    break;

                case GuidanceSchemaType.RegexManual:
                    guidanceType = GuidanceType.Regex;
                    guidanceString = prompt.Schema;
                    break;

                case GuidanceSchemaType.RegexAuto:
                    guidanceType = GuidanceType.Regex;
                    guidanceString = RegexGenerator.FromObject(outputType, prompt.ChainOfThought ?? false, "<|eot_id|>");
                    break;
            }
        }
        catch (Exception e)
        {
            Util.Log($"Guidance Exception: {e.Message}");
        }

        GuidanceCapability.WarnIfIneffective(prompt, model, guidanceType, guidanceString, effectiveSchema);
    }

    private static int? GetEffectiveInactivityTimeoutSeconds(Prompt prompt, ModelProfile model)
    {
        int? modelSeconds = ParseTimeoutStringToSeconds(model.Timeout);
        int? promptSeconds = prompt.Timeout;
        int? effective = modelSeconds ?? promptSeconds;
        return ClampPositiveSeconds(effective);
    }

    private static int? ClampPositiveSeconds(int? secs)
    {
        if (secs is null) return null;
        return Math.Max(1, secs.Value);
    }

    private static int? ParseTimeoutStringToSeconds(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string s = value.Trim().ToLowerInvariant();
        if (int.TryParse(s, out int secs)) return secs;
        try
        {
            if (s.EndsWith("ms") && int.TryParse(s[..^2], out int ms)) return Math.Max(1, ms / 1000);
            if (s.EndsWith("s") && int.TryParse(s[..^1], out int sVal)) return sVal;
            if ((s.EndsWith("m") || s.EndsWith("min") || s.EndsWith("mins")) &&
                int.TryParse(s.TrimEnd('m', 'i', 'n', 's'), out int mVal)) return mVal * 60;
            if ((s.EndsWith("h") || s.EndsWith("hr") || s.EndsWith("hrs") || s.EndsWith("hour") || s.EndsWith("hours")) &&
                int.TryParse(new string(s.TakeWhile(char.IsDigit).ToArray()), out int hVal)) return hVal * 3600;
        }
        catch { }
        return null;
    }

    private static string? ComputeThinking(Prompt prompt, ModelProfile model)
    {
        // Thinking amount is task-specific: a prompt override wins, otherwise use the model's staged
        // default. The model conversion table maps Revi's common vocabulary to the provider's value
        // (Gemini 3 thinking levels, Gemini 2.5 budgets, Claude effort, and so on). Agent steps resolve
        // through the same helper so a model behaves the same under a prompt and under an agent.
        return ThinkingSettings.Resolve(prompt.Thinking, model);
    }

    /// <summary>
    /// Resolves an inference parameter: a model-profile override string wins when set
    /// ("disabled" turns the parameter off entirely); otherwise the prompt's value applies.
    /// A prompt that leaves the parameter unset while the model supplies an override is a normal
    /// case — the override is parsed to the parameter's type. (The previous object-typed
    /// implementation switched on the prompt value's runtime type, so a null prompt value threw an
    /// NRE via <c>promptObj.GetType()</c> — e.g. the Refinery judge prompt, which sets no
    /// max-tokens, against any model profile that does — and bool parameters always threw.)
    /// </summary>
    private static T? SelectParam<T>(string? modelString, T? promptValue) where T : struct
    {
        if (modelString is null) return promptValue;
        if (string.Equals(modelString, "disabled", StringComparison.OrdinalIgnoreCase)) return null;
        return (T)Convert.ChangeType(modelString, typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string[]? ToArray(string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return null;
        return input.Split(' ');
    }

    private static bool ValidateObject<T>(object? inputObject, Prompt prompt)
    {
        if (prompt.RequireValidOutput is false) return true;
        if (inputObject is null) return false;
        return RecursivelyValidateObject(inputObject);
    }

    private static bool RecursivelyValidateObject(object obj)
    {
        try
        {
            foreach (System.Reflection.PropertyInfo property in obj.GetType().GetProperties())
            {
                object? value = null;
                try
                {
                    if (property.CanRead && property.GetIndexParameters().Length == 0)
                        value = property.GetValue(obj);
                }
                catch (Exception ex)
                {
                    Util.Log($"Warning: Could not read property '{property.Name}': {ex.Message}");
                    continue;
                }

                if (value is DBNull) value = null;

                try
                {
                    if (property.GetCustomAttributes(false).Any(attr => attr.GetType().Name == "RequiredAttribute"))
                    {
                        if (value == null || (value is string str && string.IsNullOrEmpty(str)))
                        {
                            Util.Log($"Validation failed: Required property '{property.Name}' is null or empty");
                            return false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Util.Log($"Warning: Could not check Required attribute for property '{property.Name}': {ex.Message}");
                }

                if (value is ICollection collection)
                {
                    try
                    {
                        foreach (object attr in property.GetCustomAttributes(false))
                        {
                            Type attrType = attr.GetType();
                            if (attrType.Name.Contains("MinItems") || attrType.Name.Contains("MinLength"))
                            {
                                int? minValue = GetAttributeIntValue(attr, ["Value", "MinItems", "MinLength", "Minimum"]);
                                if (minValue.HasValue && collection.Count < minValue.Value)
                                {
                                    Util.Log($"Validation failed: '{property.Name}' has {collection.Count} items, minimum: {minValue.Value}");
                                    return false;
                                }
                            }
                            if (attrType.Name.Contains("MaxItems") || attrType.Name.Contains("MaxLength"))
                            {
                                int? maxValue = GetAttributeIntValue(attr, ["Value", "MaxItems", "MaxLength", "Maximum"]);
                                if (maxValue.HasValue && collection.Count > maxValue.Value)
                                {
                                    Util.Log($"Validation failed: '{property.Name}' has {collection.Count} items, maximum: {maxValue.Value}");
                                    return false;
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        Util.Log($"Warning: Could not validate collection constraints for property '{property.Name}': {ex.Message}");
                    }
                }

                if (value != null && !Util.IsSimpleType(property.PropertyType))
                {
                    try
                    {
                        if (value is IEnumerable enumerable && value is not string)
                        {
                            foreach (object item in enumerable)
                            {
                                if (item != null && !RecursivelyValidateObject(item))
                                    return false;
                            }
                        }
                        else if (!RecursivelyValidateObject(value))
                        {
                            return false;
                        }
                    }
                    catch (Exception ex)
                    {
                        Util.Log($"Warning: Could not recursively validate property '{property.Name}': {ex.Message}");
                    }
                }
            }

            foreach (System.Reflection.FieldInfo field in obj.GetType().GetFields())
            {
                object? value = null;
                try { value = field.GetValue(obj); }
                catch (Exception ex)
                {
                    Util.Log($"Warning: Could not read field '{field.Name}': {ex.Message}");
                    continue;
                }

                if (value is DBNull) value = null;

                try
                {
                    if (field.GetCustomAttributes(false).Any(attr => attr.GetType().Name == "RequiredAttribute"))
                    {
                        if (value == null || (value is string str && string.IsNullOrEmpty(str)))
                        {
                            Util.Log($"Validation failed: Required field '{field.Name}' is null or empty");
                            return false;
                        }
                    }
                }
                catch (Exception ex)
                {
                    Util.Log($"Warning: Could not check Required attribute for field '{field.Name}': {ex.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            Util.Log($"Warning: General validation error for object of type '{obj.GetType().Name}': {ex.Message}");
        }

        return true;
    }

    private static int? GetAttributeIntValue(object attribute, string[] possiblePropertyNames)
    {
        foreach (string propertyName in possiblePropertyNames)
        {
            try
            {
                System.Reflection.PropertyInfo? prop = attribute.GetType().GetProperty(propertyName);
                if (prop != null)
                {
                    object? value = prop.GetValue(attribute);
                    if (value != null && value != DBNull.Value)
                        return Convert.ToInt32(value);
                }
            }
            catch { }
        }
        return null;
    }

    private static bool TryParseEnum<TEnum>(string? text, out TEnum value) where TEnum : struct, Enum
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;

        string? firstLine = text
            .Replace("\r", "")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim();
        if (string.IsNullOrEmpty(firstLine)) return false;

        string cleaned = firstLine.Trim('"', '\'', '`', ' ', '\t').TrimEnd('.', ';', ':');

        if (Enum.TryParse(cleaned, ignoreCase: true, out value)) return true;

        string all = text.Trim();
        string[] names = Enum.GetNames(typeof(TEnum));
        foreach (string name in names)
        {
            string pattern = $@"(?i)(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])";
            if (Regex.IsMatch(all, pattern) && Enum.TryParse(name, out value))
                return true;
        }

        return false;
    }

    #endregion
}
