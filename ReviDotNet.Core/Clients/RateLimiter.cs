// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System.Diagnostics;

namespace Revi;

internal class RateLimiter : IDisposable
{
    private readonly int _delayBetweenRequestsMs;
    private readonly long _minimumDelayTicks;
    private long _lastScheduledTimestamp;
    private bool _hasExecuted;
    private readonly object _lock = new();

    public RateLimiter(int delayBetweenRequestsMs)
    {
        _delayBetweenRequestsMs = delayBetweenRequestsMs;
        _minimumDelayTicks = delayBetweenRequestsMs > 0
            ? (long)(delayBetweenRequestsMs * (Stopwatch.Frequency / 1000.0))
            : 0;
    }

    public async Task EnsureRateLimit(CancellationToken token = default)
    {
        if (_delayBetweenRequestsMs <= 0)
            return;

        token.ThrowIfCancellationRequested();

        TimeSpan delayNeeded;

        lock (_lock)
        {
            long now = Stopwatch.GetTimestamp();
            if (!_hasExecuted)
            {
                _hasExecuted = true;
                _lastScheduledTimestamp = now;
                delayNeeded = TimeSpan.Zero;
            }
            else
            {
                long earliestNext = _lastScheduledTimestamp + _minimumDelayTicks;
                if (now < earliestNext)
                {
                    delayNeeded = Stopwatch.GetElapsedTime(now, earliestNext);
                    _lastScheduledTimestamp = earliestNext;
                }
                else
                {
                    delayNeeded = TimeSpan.Zero;
                    _lastScheduledTimestamp = now;
                }
            }
        }

        if (delayNeeded > TimeSpan.Zero)
        {
            await Task.Delay(delayNeeded, token);
        }
    }

    public void Dispose()
    {
    }
}