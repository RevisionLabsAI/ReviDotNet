// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

namespace Revi;

/// <summary>
/// Provides the JSON schema string injected as the guidance schema for every agent step call.
/// This enforces that the LLM always returns a valid AgentStepResponse JSON object.
/// </summary>
public static class AgentStepSchema
{
    /// <summary>
    /// JSON Schema (draft-07) for AgentStepResponse.
    /// Passed as guidanceString when calling inference with GuidanceType.Json.
    /// Deliberately omits a JSON <c>thinking</c> field: models with native adaptive thinking (such as
    /// Claude 5.x) reason in provider-native thinking blocks and trip anti-distillation
    /// <c>reasoning_extraction</c> classifiers when asked to serialize reasoning into a JSON property.
    /// </summary>
    public static readonly string Schema = """
        {
          "$schema": "http://json-schema.org/draft-07/schema#",
          "type": "object",
          "required": ["signal", "tool_calls", "content"],
          "properties": {
            "signal": {
              "type": ["string", "null"],
              "description": "Transition signal name (e.g. DONE, CONTINUE, ABORT). Null if no transition."
            },
            "tool_calls": {
              "type": "array",
              "items": {
                "type": "object",
                "required": ["name", "input"],
                "properties": {
                  "name":  { "type": "string", "description": "Tool name to invoke." },
                  "input": { "type": "string", "description": "Freeform input for the tool." }
                },
                "additionalProperties": false
              }
            },
            "content": {
              "type": "string",
              "description": "Main output text or status message for this step."
            }
          },
          "additionalProperties": false
        }
        """;
}
