// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Revi;

/// <summary>
/// Tolerant parser for the per-step <see cref="AgentStepResponse"/> JSON. Providers with enforced
/// structured output (e.g. Gemini's responseSchema) return clean JSON, but providers without it
/// (e.g. Claude) sometimes wrap the object in ```json fences or surround it with a sentence. This
/// tries the raw text first, then reuses <see cref="Util.ExtractJson"/> (markdown-fence stripping,
/// bracket-region isolation, and lightweight repairs) before giving up.
/// </summary>
internal static class StepJsonParser
{
    public static AgentStepResponse? Parse(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        // 1. Fast path: the response is already clean JSON.
        AgentStepResponse? direct = TryDeserialize(raw);
        if (direct != null) return direct;

        // 2. Recover JSON wrapped in code fences / surrounding prose via the shared extractor.
        string extracted = Util.ExtractJson(raw);
        if (!string.IsNullOrEmpty(extracted))
        {
            AgentStepResponse? parsed = TryDeserialize(extracted);
            if (parsed != null) return parsed;
        }

        // 3. Fallback when surrounding prose contains square brackets that ExtractJson treated as an outer array:
        //    isolate the outermost {...} object span directly.
        int firstCurly = raw.IndexOf('{');
        int lastCurly = raw.LastIndexOf('}');
        if (firstCurly >= 0 && lastCurly > firstCurly)
        {
            string objSpan = raw.Substring(firstCurly, lastCurly - firstCurly + 1);
            return TryDeserialize(objSpan);
        }

        return null;
    }

    private static AgentStepResponse? TryDeserialize(string json)
    {
        try
        {
            JToken token = JToken.Parse(json);
            if (token is not JObject obj)
                return null;

            // Require at least one contract key so empty "{}" or unrelated JSON objects (e.g. {"error":...})
            // are rejected as malformed instead of silently turning into a blank step response.
            bool hasContractKey =
                obj.Property("signal", StringComparison.OrdinalIgnoreCase) is not null ||
                obj.Property("tool_calls", StringComparison.OrdinalIgnoreCase) is not null ||
                obj.Property("content", StringComparison.OrdinalIgnoreCase) is not null;
            if (!hasContractKey)
                return null;

            return Normalize(obj.ToObject<AgentStepResponse>());
        }
        catch { return null; }
    }

    /// <summary>
    /// Replaces the nulls a model may write where the contract asks for an array or a string, so the
    /// runner can enumerate tool calls and hand each input to a tool without null checks.
    /// </summary>
    private static AgentStepResponse? Normalize(AgentStepResponse? step)
    {
        if (step is null) return null;

        step.Content ??= "";
        step.ToolCalls = (step.ToolCalls ?? []).Where(call => call is not null).ToList();
        foreach (AgentToolCall call in step.ToolCalls)
            call.Input ??= "";
        return step;
    }
}
