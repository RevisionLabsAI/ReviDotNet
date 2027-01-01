// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

namespace Revi;

/// <summary>
/// Centralized proxy registry + parser. Always exposes a "default" (no-proxy) entry so callers can
/// assume at least one key exists.
/// </summary>
public interface IProxyManager
{
    /// <summary>Initializes the registry from an optional proxy list file plus environment variables (idempotent).</summary>
    Task InitializeAsync(string? proxyFilePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the proxy keys that are currently usable, always including "default" (direct). A proxy that
    /// was reported unusable through <see cref="ReportProxyFailure"/> is left out until its cooldown ends,
    /// so callers that rotate over this list stop spending attempts on a dead route.
    /// </summary>
    IReadOnlyList<string> GetProxyKeys();

    /// <summary>Gets a proxy by key, or the "default" (no-proxy) entry for null/"default".</summary>
    ProxyEntry? GetProxy(string? key);

    /// <summary>
    /// Reports that a request through a proxy failed because the proxy itself is unusable (it rejected the
    /// credentials with 407, or refused the tunnel), as opposed to the destination site failing. The proxy is
    /// left out of <see cref="GetProxyKeys"/> for a cooldown that grows with consecutive failures.
    /// </summary>
    /// <param name="key">The proxy key that failed; "default" and unknown keys are ignored.</param>
    /// <param name="reason">A short, secret-free description of the failure, kept for diagnostics.</param>
    /// <returns><c>true</c> when this report took the proxy out of rotation (it was usable before), so the
    /// caller can log the transition once instead of on every failed request.</returns>
    bool ReportProxyFailure(string? key, string reason) => false;

    /// <summary>Reports a request that went through the proxy successfully, which ends any failure streak.</summary>
    /// <param name="key">The proxy key that worked; "default" and unknown keys are ignored.</param>
    /// <returns><c>true</c> when the proxy had a failure streak that this success ended.</returns>
    bool ReportProxySuccess(string? key) => false;

    /// <summary>Returns a secret-free health snapshot for every configured proxy, excluding "default".</summary>
    IReadOnlyList<ProxyHealthSnapshot> GetProxyHealth() => [];
}

/// <summary>A point-in-time, secret-free view of one proxy route's health, for logs and admin status pages.</summary>
public sealed record ProxyHealthSnapshot
{
    /// <summary>The proxy key (its label, or host:port when unlabelled).</summary>
    public string Key { get; init; } = string.Empty;

    /// <summary>The proxy host and port, with no credentials.</summary>
    public string Endpoint { get; init; } = string.Empty;

    /// <summary>Whether the proxy is currently in rotation.</summary>
    public bool IsUsable { get; init; } = true;

    /// <summary>When the proxy returns to rotation, if it is cooling down.</summary>
    public DateTimeOffset? CooldownUntil { get; init; }

    /// <summary>Failures reported in a row since the last success.</summary>
    public int ConsecutiveFailures { get; init; }

    /// <summary>Failures reported since the process started.</summary>
    public long TotalFailures { get; init; }

    /// <summary>Successes reported since the process started.</summary>
    public long TotalSuccesses { get; init; }

    /// <summary>When the last failure was reported.</summary>
    public DateTimeOffset? LastFailureAt { get; init; }

    /// <summary>The reason given with the last failure.</summary>
    public string? LastFailureReason { get; init; }

    /// <summary>When the last success was reported.</summary>
    public DateTimeOffset? LastSuccessAt { get; init; }
}

/// <summary>
/// Classifies HTTP client exceptions that mean the proxy itself is unusable, rather than the destination
/// site failing, so callers can report them through <see cref="IProxyManager.ReportProxyFailure"/>.
/// </summary>
public static class ProxyFailureClassifier
{
    /// <summary>
    /// Returns <c>true</c> when the exception (or an inner exception) is a proxy tunnel or proxy
    /// authentication failure: HTTP 407, a refused CONNECT tunnel, or SmartProxy-style status 612.
    /// </summary>
    /// <param name="exception">The exception thrown by an HTTP send through a proxy.</param>
    /// <returns>Whether the proxy should be treated as unusable.</returns>
    public static bool IsProxyUnusable(Exception? exception)
    {
        for (Exception? current = exception; current != null; current = current.InnerException)
        {
            if (current is not HttpRequestException hre) continue;
            if (hre.HttpRequestError == HttpRequestError.ProxyTunnelError) return true;

            string message = (hre.Message ?? string.Empty).ToLowerInvariant();
            if (message.Contains("proxy tunnel")
                || message.Contains("'407'")
                || message.Contains("proxy authentication")
                || message.Contains("status code '612'"))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Builds a short, secret-free reason string for a proxy failure.</summary>
    /// <param name="exception">The proxy failure.</param>
    /// <returns>A one-line reason such as "proxy tunnel failed: status 407".</returns>
    public static string DescribeFailure(Exception exception)
    {
        string message = exception.Message ?? exception.GetType().Name;
        if (message.Contains("'407'")) return "proxy rejected the credentials (HTTP 407)";
        if (message.Contains("'612'")) return "proxy refused the connection (status 612)";
        if (exception is HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError }) return "proxy tunnel failed";
        return "proxy unusable: " + exception.GetType().Name;
    }
}

/// <summary>A single proxy endpoint with optional credentials.</summary>
public class ProxyEntry
{
    /// <summary>Unique key (e.g. host:port or a label).</summary>
    public string Key { get; init; } = "default";

    /// <summary>Proxy scheme (http or socks5).</summary>
    public string Scheme { get; init; } = "http";

    /// <summary>Proxy host; empty for the no-proxy "default" entry.</summary>
    public string Host { get; init; } = string.Empty;

    /// <summary>Proxy port.</summary>
    public int Port { get; init; }

    /// <summary>Optional proxy username.</summary>
    public string? Username { get; init; }

    /// <summary>Optional proxy password.</summary>
    public string? Password { get; init; }

    /// <summary>A stable endpoint identifier used as the rate-limit key; "default" when there is no host.</summary>
    public string Endpoint => string.IsNullOrWhiteSpace(Host) ? "default" : $"{Host}:{Port}";

    /// <summary>Renders a <c>--proxy-server=</c> Chromium launch argument, or empty for the no-proxy entry.</summary>
    public string ToProxyServerArg()
        => string.IsNullOrWhiteSpace(Host) ? string.Empty : $"--proxy-server={Scheme}://{Host}:{Port}";

    /// <summary>Renders a full proxy URI with credentials inline (for HTTP clients that accept it), or empty.</summary>
    public string ToUriWithCredentials()
        => string.IsNullOrWhiteSpace(Host)
            ? string.Empty
            : string.IsNullOrEmpty(Username) ? $"{Scheme}://{Host}:{Port}" : $"{Scheme}://{Username}:{Password}@{Host}:{Port}";
}
