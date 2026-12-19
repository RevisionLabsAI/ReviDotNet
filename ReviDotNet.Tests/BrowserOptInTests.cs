// ===================================================================
//  Copyright © 2026 Revision Labs and contributors
//  SPDX-License-Identifier: MIT
//  See LICENSE.txt in the project root for full license information.
// ===================================================================

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PuppeteerSharp;
using Revi;
using Xunit;

namespace ReviDotNet.Tests;

/// <summary>
/// Verifies that the local browser is opt-in: while it is off, nothing is downloaded or started, the
/// proxies still load, and automatic escalation keeps the HTTP result.
/// </summary>
public class BrowserOptInTests
{
    private sealed class LaunchedException : Exception;

    private sealed class FakeProxies : IProxyManager
    {
        public int Initialized;
        private readonly ProxyEntry _default = new() { Key = "default" };

        public Task InitializeAsync(string? proxyFilePath, CancellationToken cancellationToken = default)
        {
            Initialized++;
            return Task.CompletedTask;
        }

        public IReadOnlyList<string> GetProxyKeys() => ["default"];

        public ProxyEntry? GetProxy(string? key) => _default;
    }

    private sealed class FakeFetcher(WebFetchTier tier, FetchResult result) : IWebFetcher
    {
        public int Calls;

        public WebFetchTier Tier => tier;

        public Task<FetchResult> FetchAsync(FetchRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private int _downloads;
    private int _launches;

    private BrowserService Create(BrowserConfiguration config, IProxyManager proxies) => new(
        config,
        proxies,
        new BrowserRateLimiter(),
        _ =>
        {
            _launches++;
            throw new LaunchedException();
        },
        () =>
        {
            _downloads++;
            return Task.CompletedTask;
        });

    private static IConfiguration Config(string? enabled)
    {
        Dictionary<string, string?> values = new();
        if (enabled is not null) values["Browser:Enabled"] = enabled;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("yes", false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    public void From_IsOffUnlessExplicitlyTrue(string? value, bool expected)
        => BrowserConfiguration.From(Config(value)).Enabled.Should().Be(expected);

    [Fact]
    public async Task Disabled_InitLoadsProxiesWithoutDownloading()
    {
        FakeProxies proxies = new();
        await using BrowserService service = Create(new BrowserConfiguration(), proxies);

        await service.InitAsync();

        proxies.Initialized.Should().Be(1);
        _downloads.Should().Be(0);
    }

    [Fact]
    public async Task Disabled_AcquireThrowsBeforeDownloadOrLaunch()
    {
        await using BrowserService service = Create(new BrowserConfiguration(), new FakeProxies());

        Func<Task> act = () => service.AcquirePageAsync(new BrowserRequestOptions { ConsumerKey = "t" });

        (await act.Should().ThrowAsync<BrowserDisabledException>()).WithMessage("*Browser:Enabled*");
        _downloads.Should().Be(0);
        _launches.Should().Be(0);
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData("/usr/bin/chromium", 0)]
    public async Task Enabled_DownloadsOnlyWithoutAnInstalledChrome(string? chromePath, int expectedDownloads)
    {
        BrowserConfiguration config = new() { Enabled = true, ChromeExecutablePath = chromePath };
        await using BrowserService service = Create(config, new FakeProxies());

        Func<Task> act = () => service.AcquirePageAsync(new BrowserRequestOptions { ConsumerKey = "t" });

        await act.Should().ThrowAsync<LaunchedException>();
        _downloads.Should().Be(expectedDownloads);
        _launches.Should().Be(1);
    }

    [Theory]
    [InlineData(false, RenderMode.Auto, 0, 503)]
    [InlineData(true, RenderMode.Auto, 1, 200)]
    [InlineData(false, RenderMode.Browser, 1, 200)]
    public async Task Tiered_EscalatesOnlyWhenAvailableOrForced(bool available, RenderMode mode, int browserCalls, int status)
    {
        FakeFetcher http = new(WebFetchTier.Http, new FetchResult { Html = "", FinalUrl = "https://x.test/", StatusCode = 503 });
        FakeFetcher browser = new(WebFetchTier.BrowserStealth, new FetchResult { Html = "<p>page</p>", FinalUrl = "https://x.test/", StatusCode = 200 });
        TieredWebFetcher tiered = new(http, browser, new ScrapingOptions(), browserAvailable: available);

        FetchResult result = await tiered.FetchAsync(new FetchRequest { Url = "https://x.test/", RenderMode = mode });

        browser.Calls.Should().Be(browserCalls);
        result.StatusCode.Should().Be(status);
    }

    [Theory]
    [InlineData(false, null, false)]
    [InlineData(true, null, true)]
    [InlineData(false, "ws://browser.test/devtools", true)]
    public void AddReviScraping_SetsEscalationFromConfig(bool enabled, string? cdpEndpoint, bool expected)
    {
        ServiceCollection services = new();
        services.AddReviScraping(new BrowserConfiguration { Enabled = enabled }, new ScrapingOptions { CdpEndpoint = cdpEndpoint });
        using ServiceProvider sp = services.BuildServiceProvider();

        IWebFetcher fetcher = sp.GetRequiredService<IWebFetcher>();

        typeof(TieredWebFetcher)
            .GetField("_browserAvailable", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(fetcher).Should().Be(expected);
    }
}
