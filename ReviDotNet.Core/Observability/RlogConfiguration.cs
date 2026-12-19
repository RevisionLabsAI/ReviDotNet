// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

namespace Revi.Configuration;

/// <summary>
/// Configuration model for ReviLogger settings
/// </summary>
public class RlogConfiguration
{
    // When true, console log messages will be prefixed with the calling member name and line number
    public bool IncludeCallerInPrefix { get; set; } = false;

    // When true and using ReviLogger<T>, console log messages will include the generic type name in the prefix
    // Formatting rules:
    //  - If IncludeTypeInPrefix only: "TypeName:Line - message"
    //  - If both IncludeTypeInPrefix and IncludeCallerInPrefix: "TypeName.Caller:Line - message"
    public bool IncludeTypeInPrefix { get; set; } = false;

    // When true, legacy Util.Log calls will attempt to resolve the originating class/type
    // via stacktrace inspection and use it in the prefix when IncludeTypeInPrefix is enabled.
    // Recommended: enabled in Development, disabled in Production.
    public bool ResolveLegacyTypeFromStack { get; set; } = false;

    /// <summary>
    /// When true, diagnostic dump helpers (such as full indented inference payload/response dumps) are enabled.
    /// Defaults to false so production workloads never pay unconditional JSON serialization or disk dump overhead.
    /// </summary>
    public bool EnableDumpLog { get; set; } = false;

    public RlogLevelConfiguration Debug { get; set; } = new() { ConsolePrint = false };
    public RlogLevelConfiguration Info { get; set; } = new() { ConsolePrint = true };
    public RlogLevelConfiguration Warning { get; set; } = new() { ConsolePrint = true };
    public RlogLevelConfiguration Error { get; set; } = new() { ConsolePrint = true };
    public RlogLevelConfiguration Fatal { get; set; } = new() { ConsolePrint = true };
}

/// <summary>
/// Configuration model for individual log level settings
/// </summary>
public class RlogLevelConfiguration
{
    public string PrefixColor { get; set; } = "Gray";
    public string TextColor { get; set; } = "Gray";
    public bool ConsolePrint { get; set; } = true;
}