// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

namespace Revi;

/// <summary>
/// Reconciles the three token limits that meet at every inference call:
/// <list type="bullet">
/// <item><b>context-window</b> — the model's CONTEXT window (guards input size; pre-existing check).</item>
/// <item><b>output-capacity</b> — the model's real maximum OUTPUT per completion (capability).</item>
/// <item><b>output-budget</b> — the REQUESTED output ceiling (prompt setting or model forced override).</item>
/// </list>
/// A request that exceeds the output capability, or whose input + requested output overflows the context
/// window, would be rejected by the provider with an opaque 400 — this guard clamps it down instead and
/// logs what it did, so the call succeeds with the largest budget that actually fits.
/// </summary>
/// <summary>
/// Thrown when the estimated input tokens already meet or exceed a model's declared context window,
/// leaving no room for completion output rather than firing a doomed provider request.
/// </summary>
public sealed class ContextWindowExceededException : InvalidOperationException
{
    /// <summary>Initializes a new <see cref="ContextWindowExceededException"/>.</summary>
    public ContextWindowExceededException(
        string promptName,
        string modelName,
        int estimatedInputTokens,
        int contextWindow,
        string message)
        : base(message)
    {
        PromptName = promptName;
        ModelName = modelName;
        EstimatedInputTokens = estimatedInputTokens;
        ContextWindow = contextWindow;
    }

    /// <summary>The prompt or agent name whose request overflowed the context window.</summary>
    public string PromptName { get; }

    /// <summary>The model whose context window was exceeded.</summary>
    public string ModelName { get; }

    /// <summary>The estimated input token count.</summary>
    public int EstimatedInputTokens { get; }

    /// <summary>The model's declared context window.</summary>
    public int ContextWindow { get; }
}

public static class TokenBudgetGuard
{
    /// <summary>
    /// Returns the effective max-tokens for a call: <paramref name="requested"/> clamped to the model's
    /// <see cref="ModelProfile.OutputCapacity"/> capability and to the remaining context window
    /// (<see cref="ModelProfile.ContextWindow"/> − <paramref name="estimatedInputTokens"/>).
    /// When <see cref="ModelProfile.ContextWindow"/> is declared (&gt; 0) and
    /// <paramref name="estimatedInputTokens"/> already meets or exceeds it, throws
    /// <see cref="ContextWindowExceededException"/> (even when <paramref name="requested"/> is null)
    /// instead of silently clamping to 1 token and firing a doomed HTTP 400 request.
    /// </summary>
    public static int? Clamp(int? requested, int estimatedInputTokens, ModelProfile model, string promptName)
    {
        // (0) Input overflow check runs even when requested is null: firing a request whose input alone
        // fills or exceeds the context window can never produce a valid completion.
        if (model.ContextWindow > 0 && estimatedInputTokens >= model.ContextWindow)
        {
            string message = $"TokenBudgetGuard: prompt '{promptName}' estimated input (~{estimatedInputTokens} tokens) " +
                             $"exceeds or fills model '{model.Name}' context window ({model.ContextWindow} tokens).";
            Util.Log(message);
            throw new ContextWindowExceededException(promptName, model.Name ?? "(unknown)", estimatedInputTokens, model.ContextWindow, message);
        }

        if (requested is not { } value)
            return null;

        // (1) Output capability: never ask for more than the model can produce.
        if (model.OutputCapacity is { } cap && value > cap)
        {
            Util.Log($"TokenBudgetGuard: prompt '{promptName}' requested output-budget {value} > model '{model.Name}' " +
                     $"output-capacity {cap}; clamping to {cap}.");
            value = cap;
        }

        // (2) Context window: input + output must fit. Only meaningful when a context size is declared.
        if (model.ContextWindow > 0 && estimatedInputTokens + value > model.ContextWindow)
        {
            int room = model.ContextWindow - estimatedInputTokens;
            Util.Log($"TokenBudgetGuard: prompt '{promptName}' input (~{estimatedInputTokens} tokens) + requested " +
                     $"output-budget {value} exceeds model '{model.Name}' context window {model.ContextWindow}; " +
                     $"clamping output budget to {room}.");
            value = room;
        }

        return value;
    }
}
