// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Revi;

/// <summary>
/// Centralized proxy registry + parser used by <see cref="BrowserService"/>.
/// - Reads an optional proxy list file once (idempotent <see cref="InitializeAsync"/>).
/// - Keeps a thread-safe map of proxies by key.
/// - Always exposes a "default" (no proxy) entry so callers can assume at least one key exists.
/// - Tracks route health: a proxy reported unusable (407, refused tunnel) is left out of
///   <see cref="GetProxyKeys"/> for a cooldown that doubles with each consecutive failure.
///
/// SmartProxy support:
/// You can add SmartProxy lines directly to the proxies file; the parser supports common formats.
/// Examples (quotes optional when no spaces; never commit real credentials here):
///   - http://proxy.example.net:3120 &lt;username&gt; &lt;password&gt;
///   - proxy.example.net:3120 "&lt;username&gt;" "&lt;password&gt;"
///   - http://&lt;username&gt;:&lt;password&gt;@proxy.example.net:3120
/// Scheme defaults to http when omitted.
/// </summary>
public class ProxyManager : IProxyManager
{
    /// <summary>Cooldown after the first consecutive failure; doubles per further failure.</summary>
    public static readonly TimeSpan BaseCooldown = TimeSpan.FromMinutes(10);

    /// <summary>Longest cooldown a failing proxy is given before it is retried.</summary>
    public static readonly TimeSpan MaxCooldown = TimeSpan.FromMinutes(60);

    private readonly ConcurrentDictionary<string, ProxyEntry> _proxies = new();
    private readonly ConcurrentDictionary<string, ProxyHealthState> _health = new(StringComparer.Ordinal);
    private readonly object _initLock = new();
    private readonly TimeProvider _timeProvider;
    private readonly IReviLogger<ProxyManager>? _logger;
    private bool _initialized;

    /// <summary>Creates an empty registry; call <see cref="InitializeAsync"/> to load proxies.</summary>
    /// <param name="logger">Receives a warning when a proxy leaves rotation and a note when it recovers.</param>
    /// <param name="timeProvider">Clock used for health cooldowns; the system clock when omitted.</param>
    public ProxyManager(IReviLogger<ProxyManager>? logger = null, TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Initialize from an optional proxies file. Idempotent and thread-safe.
    /// Lines starting with '#' are comments. Blank lines are skipped.
    /// Supported formats per line (SmartProxy compatible):
    ///   1) scheme://host:port
    ///   2) scheme://user:pass@host:port
    ///   3) host:port
    ///   4) host:port user pass
    ///   5) scheme://host:port user pass
    ///   6) label scheme://host:port [user pass]
    ///   7) label host:port [user pass]
    /// Where label is any identifier without spaces; quotes are supported for user/pass.
    /// </summary>
    public Task InitializeAsync(string? proxyFilePath, CancellationToken cancellationToken = default)
    {
        if (_initialized) return Task.CompletedTask;
        lock (_initLock)
        {
            if (_initialized) return Task.CompletedTask;
            if (!string.IsNullOrWhiteSpace(proxyFilePath) && File.Exists(proxyFilePath))
            {
                foreach (string? raw in File.ReadAllLines(proxyFilePath))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string? line = raw?.Trim();
                    if (string.IsNullOrWhiteSpace(line)) continue;        // skip empty
                    if (line.StartsWith("#")) continue;                   // skip comments

                    ProxyEntry? entry = ParseProxyLine(line);
                    if (entry != null)
                    {
                        _proxies[entry.Key] = entry;                      // last one wins by key
                    }
                }
            }

            // Environment-based configuration provider (optional)
            try
            {
                // Simple single-proxy URL, e.g.:
                //   BROWSER_PROXY_URL=http://user:pass@host:port
                //   BROWSER_PROXY_URL=host:port
                // Optional: BROWSER_PROXY_LABEL=my-proxy
                string? envUrl = Environment.GetEnvironmentVariable("BROWSER_PROXY_URL");
                if (!string.IsNullOrWhiteSpace(envUrl))
                {
                    string? label = Environment.GetEnvironmentVariable("BROWSER_PROXY_LABEL");
                    string line = string.IsNullOrWhiteSpace(label) ? envUrl!.Trim() : $"{label.Trim()} {envUrl!.Trim()}";
                    ProxyEntry? entry = ParseProxyLine(line);
                    if (entry != null)
                    {
                        _proxies[entry.Key] = entry;
                    }
                }

                // SmartProxy-style vars
                //   BROWSER_SMARTPROXY_HOST=us.smartproxy.io
                //   BROWSER_SMARTPROXY_PORT=3128
                //   BROWSER_SMARTPROXY_USERNAME=xxx
                //   BROWSER_SMARTPROXY_PASSWORD=yyy
                // Optional: BROWSER_SMARTPROXY_LABEL=smartproxy
                // Optional: BROWSER_SMARTPROXY_SCHEME=http (default)
                string? spHost = Environment.GetEnvironmentVariable("BROWSER_SMARTPROXY_HOST");
                string? spPort = Environment.GetEnvironmentVariable("BROWSER_SMARTPROXY_PORT");
                if (!string.IsNullOrWhiteSpace(spHost) && !string.IsNullOrWhiteSpace(spPort))
                {
                    string? spUser = Environment.GetEnvironmentVariable("BROWSER_SMARTPROXY_USERNAME");
                    string? spPass = Environment.GetEnvironmentVariable("BROWSER_SMARTPROXY_PASSWORD");
                    string? spLabel = Environment.GetEnvironmentVariable("BROWSER_SMARTPROXY_LABEL");
                    string? spScheme = Environment.GetEnvironmentVariable("BROWSER_SMARTPROXY_SCHEME");
                    if (string.IsNullOrWhiteSpace(spScheme)) spScheme = "http";

                    string line;
                    if (!string.IsNullOrWhiteSpace(spUser) && !string.IsNullOrWhiteSpace(spPass))
                    {
                        line = string.IsNullOrWhiteSpace(spLabel)
                            ? $"{spScheme}://{spHost}:{spPort} {spUser} {spPass}"
                            : $"{spLabel} {spScheme}://{spHost}:{spPort} {spUser} {spPass}";
                    }
                    else
                    {
                        line = string.IsNullOrWhiteSpace(spLabel)
                            ? $"{spScheme}://{spHost}:{spPort}"
                            : $"{spLabel} {spScheme}://{spHost}:{spPort}";
                    }

                    ProxyEntry? entry = ParseProxyLine(line);
                    if (entry != null)
                    {
                        _proxies[entry.Key] = entry;
                    }
                }
            }
            catch
            {
                // ignore env parsing issues; keep going
            }

            // Always ensure default (no-proxy) key exists
            _proxies.TryAdd("default", new ProxyEntry { Key = "default" });
            _initialized = true;

            List<string> configured = _proxies.Values.Where(p => p.Key != "default").Select(p => $"{p.Key} ({p.Endpoint})").ToList();
            _logger?.LogInfo(configured.Count == 0
                ? "Proxy registry loaded with no proxies; every proxied feature connects directly."
                : $"Proxy registry loaded {configured.Count} proxy route(s): {string.Join(", ", configured)}.",
                tags: "proxy,proxy-health");
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// Returns the usable proxy keys. "default" (no proxy) is always present and listed first for
    /// predictability; a proxy in a failure cooldown is left out until the cooldown ends.
    /// </summary>
    public IReadOnlyList<string> GetProxyKeys()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        return _proxies.Keys
            .Where(k => k == "default" || !_health.TryGetValue(k, out ProxyHealthState? state) || !state.IsCoolingDown(now))
            .OrderBy(k => k == "default" ? 0 : 1)
            .ToList();
    }

    /// <inheritdoc />
    public bool ReportProxyFailure(string? key, string reason)
    {
        if (string.IsNullOrWhiteSpace(key) || key == "default" || !_proxies.ContainsKey(key)) return false;
        ProxyHealthState state = _health.GetOrAdd(key, _ => new ProxyHealthState());
        DateTimeOffset now = _timeProvider.GetUtcNow();
        bool tookOut = state.RecordFailure(now, reason);
        if (tookOut)
        {
            // Logged once per transition, not per failed request, so a dead proxy cannot flood the log.
            ProxyHealthSnapshot snapshot = state.Snapshot(key, _proxies[key].Endpoint, now);
            _logger?.LogWarning(
                $"Proxy '{key}' ({snapshot.Endpoint}) taken out of rotation until {snapshot.CooldownUntil:O}: {reason}. " +
                $"Failure streak {snapshot.ConsecutiveFailures}; requests use the remaining routes or go direct.",
                tags: "proxy,proxy-health");
        }
        return tookOut;
    }

    /// <inheritdoc />
    public bool ReportProxySuccess(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key == "default" || !_proxies.ContainsKey(key)) return false;
        ProxyHealthState state = _health.GetOrAdd(key, _ => new ProxyHealthState());
        bool recovered = state.RecordSuccess(_timeProvider.GetUtcNow());
        if (recovered)
        {
            _logger?.LogInfo($"Proxy '{key}' ({_proxies[key].Endpoint}) is working again and back in rotation.", tags: "proxy,proxy-health");
        }
        return recovered;
    }

    /// <inheritdoc />
    public IReadOnlyList<ProxyHealthSnapshot> GetProxyHealth()
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        List<ProxyHealthSnapshot> snapshots = [];
        foreach (KeyValuePair<string, ProxyEntry> pair in _proxies.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (pair.Key == "default") continue;
            ProxyHealthState state = _health.GetOrAdd(pair.Key, _ => new ProxyHealthState());
            snapshots.Add(state.Snapshot(pair.Key, pair.Value.Endpoint, now));
        }
        return snapshots;
    }

    /// <summary>Mutable, lock-guarded health counters for one proxy route.</summary>
    private sealed class ProxyHealthState
    {
        private readonly object _gate = new();
        private int _consecutiveFailures;
        private long _totalFailures;
        private long _totalSuccesses;
        private DateTimeOffset? _cooldownUntil;
        private DateTimeOffset? _lastFailureAt;
        private string? _lastFailureReason;
        private DateTimeOffset? _lastSuccessAt;

        /// <summary>Whether the route is still inside its failure cooldown at <paramref name="now"/>.</summary>
        /// <param name="now">The current time.</param>
        /// <returns><c>true</c> while the route should stay out of rotation.</returns>
        public bool IsCoolingDown(DateTimeOffset now)
        {
            lock (_gate) return _cooldownUntil.HasValue && _cooldownUntil.Value > now;
        }

        /// <summary>Records a failure and starts (or extends) the cooldown.</summary>
        /// <param name="now">The current time.</param>
        /// <param name="reason">Secret-free failure description.</param>
        /// <returns><c>true</c> when the route was usable before this failure.</returns>
        public bool RecordFailure(DateTimeOffset now, string reason)
        {
            lock (_gate)
            {
                bool wasUsable = !(_cooldownUntil.HasValue && _cooldownUntil.Value > now);
                _totalFailures++;
                _lastFailureAt = now;
                _lastFailureReason = reason;
                // Requests already in flight when the route went down fail too. Only a failure on a usable
                // route counts toward the streak, so those stragglers do not keep doubling the cooldown.
                if (wasUsable)
                {
                    _consecutiveFailures++;
                    double factor = Math.Pow(2, Math.Min(_consecutiveFailures - 1, 10));
                    TimeSpan cooldown = TimeSpan.FromTicks((long)Math.Min(BaseCooldown.Ticks * factor, MaxCooldown.Ticks));
                    _cooldownUntil = now + cooldown;
                }
                return wasUsable;
            }
        }

        /// <summary>Records a success, ending any failure streak and cooldown.</summary>
        /// <param name="now">The current time.</param>
        /// <returns><c>true</c> when a failure streak was ended.</returns>
        public bool RecordSuccess(DateTimeOffset now)
        {
            lock (_gate)
            {
                bool recovered = _consecutiveFailures > 0;
                _consecutiveFailures = 0;
                _cooldownUntil = null;
                _totalSuccesses++;
                _lastSuccessAt = now;
                return recovered;
            }
        }

        /// <summary>Copies the counters into an immutable snapshot.</summary>
        /// <param name="key">The proxy key.</param>
        /// <param name="endpoint">The credential-free host:port.</param>
        /// <param name="now">The current time.</param>
        /// <returns>The snapshot.</returns>
        public ProxyHealthSnapshot Snapshot(string key, string endpoint, DateTimeOffset now)
        {
            lock (_gate)
            {
                bool coolingDown = _cooldownUntil.HasValue && _cooldownUntil.Value > now;
                return new ProxyHealthSnapshot
                {
                    Key = key,
                    Endpoint = endpoint,
                    IsUsable = !coolingDown,
                    CooldownUntil = coolingDown ? _cooldownUntil : null,
                    ConsecutiveFailures = _consecutiveFailures,
                    TotalFailures = _totalFailures,
                    TotalSuccesses = _totalSuccesses,
                    LastFailureAt = _lastFailureAt,
                    LastFailureReason = _lastFailureReason,
                    LastSuccessAt = _lastSuccessAt,
                };
            }
        }
    }

    /// <summary>
    /// Gets a proxy by key. Returns the "default" (no proxy) entry when key is null/empty or equals "default".
    /// </summary>
    public ProxyEntry? GetProxy(string? key)
    {
        if (string.IsNullOrWhiteSpace(key) || key == "default") return _proxies["default"];
        return _proxies.TryGetValue(key, out ProxyEntry? p) ? p : null;
    }

    /// <summary>
    /// Parses a single line into a ProxyEntry. Accepts multiple common formats to ease configuration.
    /// This includes SmartProxy credentials either inline (user:pass@host:port) or as extra tokens.
    /// </summary>
    private static ProxyEntry? ParseProxyLine(string line)
    {
        // Supported formats:
        // 1) scheme://host:port
        // 2) scheme://user:pass@host:port
        // 3) host:port
        // 4) host:port user pass
        // 5) scheme://host:port user pass
        // 6) label scheme://host:port [user pass]
        // 7) label host:port [user pass]
        try
        {
            string[] parts = SplitRespectingQuotes(line);
            if (parts.Length == 0) return null;

            // local helper to check if a token looks like an endpoint (uri or host:port)
            static bool IsEndpointToken(string token)
            {
                if (string.IsNullOrWhiteSpace(token)) return false;
                if (token.Contains("://")) return true;
                int idx = token.LastIndexOf(':');
                if (idx <= 0 || idx == token.Length - 1) return false;
                string portPart = token[(idx + 1)..];
                return int.TryParse(portPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);
            }

            int idxStart = 0;
            string? label = null;
            // If first token is not an endpoint but second is, treat first as label
            if (parts.Length >= 2 && !IsEndpointToken(parts[0]) && IsEndpointToken(parts[1]))
            {
                label = Unquote(parts[0]);
                idxStart = 1;
            }

            string first = parts[idxStart];
            string? user = null; string? pass = null; string scheme = "http";
            string host; int port;

            if (first.Contains("://"))
            {
                // ex: http://user:pass@host:port OR http://host:port
                Uri uri = new Uri(first);
                scheme = uri.Scheme;
                host = uri.Host;
                port = uri.Port;
                if (!string.IsNullOrEmpty(uri.UserInfo))
                {
                    string[] ui = uri.UserInfo.Split(':');
                    if (ui.Length > 0) user = Uri.UnescapeDataString(ui[0]);
                    if (ui.Length > 1) pass = Uri.UnescapeDataString(ui[1]);
                }
                // If credentials not included in URI, allow them as following tokens
                if ((parts.Length - idxStart) >= 3 && string.IsNullOrEmpty(user))
                {
                    user = Unquote(parts[idxStart + 1]);
                    pass = Unquote(parts[idxStart + 2]);
                }
            }
            else
            {
                // ex: host:port [user pass]
                string[] hp = first.Split(':');
                if (hp.Length != 2) return null;
                host = hp[0];
                port = int.Parse(hp[1], CultureInfo.InvariantCulture);
                if ((parts.Length - idxStart) >= 3)
                {
                    user = Unquote(parts[idxStart + 1]);
                    pass = Unquote(parts[idxStart + 2]);
                }
            }

            string key = !string.IsNullOrWhiteSpace(label)
                ? label!
                : (string.IsNullOrWhiteSpace(host) ? "default" : $"{host}:{port}");
            return new ProxyEntry
            {
                Key = key,
                Scheme = scheme,
                Host = host,
                Port = port,
                Username = user,
                Password = pass
            };
        }
        catch
        {
            return null;
        }
    }

    private static string[] SplitRespectingQuotes(string input)
    {
        MatchCollection matches = Regex.Matches(input, @"""[^""]*""|\S+");
        return matches.Select(m => m.Value).ToArray();
    }

    /// <summary>
    /// Removes surrounding quotes and trims whitespace.
    /// </summary>
    private static string Unquote(string s)
        => s.Trim().Trim('"');
}
