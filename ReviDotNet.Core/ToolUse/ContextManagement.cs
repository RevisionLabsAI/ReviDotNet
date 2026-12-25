// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using Newtonsoft.Json.Linq;

namespace Revi.ToolUse;

/// <summary>
/// Server-side Anthropic <c>context_management</c> configuration for a request (for example clearing
/// stale tool results or compacting older conversation history).
/// </summary>
public sealed class ContextManagementConfig
{
    /// <summary>The ordered list of context-management edits to apply.</summary>
    public IReadOnlyList<ContextManagementEdit> Edits { get; }

    /// <summary>Creates a configuration with the given edits.</summary>
    public ContextManagementConfig(IEnumerable<ContextManagementEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        Edits = edits.ToList();
    }

    /// <summary>Creates a configuration with the given edits.</summary>
    public ContextManagementConfig(params ContextManagementEdit[] edits)
        : this((IEnumerable<ContextManagementEdit>)edits) { }

    /// <summary>Serializes the configuration to Anthropic's <c>context_management</c> JSON shape.</summary>
    public JObject ToJson() => new()
    {
        ["edits"] = new JArray(Edits.Select(e => e.ToJson()))
    };
}

/// <summary>
/// One edit inside Anthropic's <c>context_management.edits</c> array. Use the typed factories
/// (<see cref="ClearToolUses"/>, <see cref="ClearThinking"/>, <see cref="Compact"/>) or
/// <see cref="Custom"/> for newer provider edit types.
/// </summary>
public sealed class ContextManagementEdit
{
    /// <summary>The Anthropic edit type string (for example <c>clear_tool_uses_20250919</c> or <c>compact_20260112</c>).</summary>
    public string Type { get; }

    /// <summary>The beta flag required by this edit, if any (automatically included by <see cref="ClaudePayloads.Betas"/>).</summary>
    public string? RequiredBeta { get; }

    private readonly JObject _fields;

    private ContextManagementEdit(string type, JObject fields, string? requiredBeta)
    {
        if (string.IsNullOrWhiteSpace(type)) throw new ArgumentException("An edit needs a type.", nameof(type));
        Type = type;
        _fields = fields;
        RequiredBeta = requiredBeta;
    }

    /// <summary>
    /// Clears stale tool results once input tokens (or tool uses) reach a threshold
    /// (<c>clear_tool_uses_20250919</c>). Automatically adds <see cref="ClaudePayloads.ContextManagementBeta"/>.
    /// </summary>
    /// <param name="triggerInputTokens">Optional input-token threshold that triggers clearing (for example 100 000).</param>
    /// <param name="keepToolUses">Optional number of most-recent tool-use pairs to preserve verbatim (for example 3).</param>
    /// <param name="clearAtLeastTokens">Optional minimum input tokens to clear per activation so cache invalidation pays off.</param>
    /// <param name="excludeTools">Optional tool names whose results are never cleared.</param>
    /// <param name="clearToolInputs">Optional flag to also clear tool-call input arguments alongside results.</param>
    /// <param name="triggerToolUses">Optional tool-use-count threshold instead of <paramref name="triggerInputTokens"/>.</param>
    public static ContextManagementEdit ClearToolUses(
        int? triggerInputTokens = null,
        int? keepToolUses = null,
        int? clearAtLeastTokens = null,
        IEnumerable<string>? excludeTools = null,
        bool? clearToolInputs = null,
        int? triggerToolUses = null)
    {
        if (triggerInputTokens is not null && triggerToolUses is not null)
            throw new ArgumentException("Specify at most one of triggerInputTokens or triggerToolUses.");

        var fields = new JObject();
        if (triggerInputTokens is int triggerTokens)
            fields["trigger"] = new JObject { ["type"] = "input_tokens", ["value"] = triggerTokens };
        else if (triggerToolUses is int triggerUses)
            fields["trigger"] = new JObject { ["type"] = "tool_uses", ["value"] = triggerUses };

        if (keepToolUses is int keep)
            fields["keep"] = new JObject { ["type"] = "tool_uses", ["value"] = keep };

        if (clearAtLeastTokens is int clearAtLeast)
            fields["clear_at_least"] = new JObject { ["type"] = "input_tokens", ["value"] = clearAtLeast };

        if (excludeTools is not null)
        {
            var list = excludeTools.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
            if (list.Count > 0) fields["exclude_tools"] = new JArray(list);
        }

        if (clearToolInputs is bool clearInputs)
            fields["clear_tool_inputs"] = clearInputs;

        return new("clear_tool_uses_20250919", fields, ClaudePayloads.ContextManagementBeta);
    }

    /// <summary>
    /// Clears thinking blocks from earlier assistant turns (<c>clear_thinking_20251015</c>).
    /// Automatically adds <see cref="ClaudePayloads.ContextManagementBeta"/>.
    /// </summary>
    /// <param name="keepThinkingTurns">Number of recent assistant turns whose thinking blocks to keep, or null to keep all (<c>"all"</c>).</param>
    public static ContextManagementEdit ClearThinking(int? keepThinkingTurns = null)
    {
        var fields = new JObject
        {
            ["keep"] = keepThinkingTurns is int turns
                ? new JObject { ["type"] = "thinking_turns", ["value"] = turns }
                : (JToken)"all"
        };
        return new("clear_thinking_20251015", fields, ClaudePayloads.ContextManagementBeta);
    }

    /// <summary>
    /// Summarizes older conversation history once input tokens cross a threshold (<c>compact_20260112</c>).
    /// Automatically adds <see cref="ClaudePayloads.CompactionBeta"/>.
    /// </summary>
    /// <param name="triggerInputTokens">Optional input-token threshold (provider default 150 000, minimum 50 000).</param>
    /// <param name="instructions">Optional custom instructions guiding what the compaction summary preserves.</param>
    /// <param name="pauseAfterCompaction">When true, pauses after generating the compaction summary so the caller can inspect or inject context before continuing.</param>
    public static ContextManagementEdit Compact(
        int? triggerInputTokens = null,
        string? instructions = null,
        bool? pauseAfterCompaction = null)
    {
        var fields = new JObject();
        if (triggerInputTokens is int triggerTokens)
            fields["trigger"] = new JObject { ["type"] = "input_tokens", ["value"] = triggerTokens };
        if (!string.IsNullOrWhiteSpace(instructions))
            fields["instructions"] = instructions;
        if (pauseAfterCompaction is bool pause)
            fields["pause_after_compaction"] = pause;

        return new("compact_20260112", fields, ClaudePayloads.CompactionBeta);
    }

    /// <summary>
    /// A provider edit specified by its raw type string and optional extra fields, for newer or custom
    /// Anthropic <c>context_management</c> edit types.
    /// </summary>
    /// <param name="type">The edit type string.</param>
    /// <param name="fields">Optional extra JSON fields to merge alongside <c>type</c>.</param>
    /// <param name="requiredBeta">Optional beta flag that <see cref="ClaudePayloads.Betas"/> will add automatically.</param>
    public static ContextManagementEdit Custom(string type, JObject? fields = null, string? requiredBeta = null)
        => new(type, fields is not null ? (JObject)fields.DeepClone() : new JObject(), requiredBeta);

    /// <summary>Serializes this edit to its Anthropic JSON object.</summary>
    public JObject ToJson()
    {
        var obj = new JObject { ["type"] = Type };
        foreach (JProperty prop in _fields.Properties())
            obj[prop.Name] = prop.Value.DeepClone();
        return obj;
    }
}
