#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using DotNetApiGateway.Configuration;
using DotNetApiGateway.Services;
using FluentAssertions;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Tests for the size bounds (MaxEntries / MaxTotalBytes) and LRU eviction in CacheService.
/// </summary>
public class CacheServiceEvictionTests : IDisposable
{
    private const int MaxEntries = 10;

    private readonly CacheService _cache = new(new CacheServiceOptions { MaxEntries = MaxEntries, MaxTotalBytes = null });

    public void Dispose()
    {
        _cache.Dispose();
    }

    private void Insert(string key, string body = "{}")
    {
        _cache.SetCachedResponse(key, 200, body, new Dictionary<string, string>(), 300);
    }

    [Fact]
    public void InsertingBeyondMaxEntries_KeepsCountAtOrUnderLimit()
    {
        for (var i = 0; i < MaxEntries + 25; i++)
        {
            Insert($"GET:/items?q={i}");

            _cache.GetStatistics().EntriesCount.Should().BeLessThanOrEqualTo(MaxEntries);
        }

        _cache.GetStatistics().EntriesCount.Should().BeGreaterThan(0);
    }

    [Fact]
    public void Eviction_KeepsRecentlyAccessedKeys_AndEvictsUntouchedOnes()
    {
        for (var i = 0; i < MaxEntries; i++)
            Insert($"k{i}");

        // Ensure accessed timestamps are strictly later than the insert timestamps.
        Thread.Sleep(20);
        for (var i = 0; i < 5; i++)
            _cache.TryGetCachedResponse($"k{i}", out _).Should().BeTrue();
        Thread.Sleep(20);

        // This insert exceeds MaxEntries and triggers a batch eviction down to 90%.
        Insert("new");

        _cache.GetStatistics().EntriesCount.Should().BeLessThanOrEqualTo(MaxEntries);
        for (var i = 0; i < 5; i++)
            _cache.TryGetCachedResponse($"k{i}", out _).Should().BeTrue($"recently accessed k{i} should survive");
        _cache.TryGetCachedResponse("new", out _).Should().BeTrue("the entry just inserted must not be evicted");

        var evictedUntouched = Enumerable.Range(5, 5)
            .Count(i => !_cache.TryGetCachedResponse($"k{i}", out _));
        evictedUntouched.Should().Be(2, "9 of 10 entries are kept at the low watermark, so 2 untouched entries are evicted");
    }

    [Fact]
    public void InsertingBeyondMaxTotalBytes_KeepsTotalSizeAtOrUnderLimit()
    {
        var bounded = new CacheService(new CacheServiceOptions { MaxEntries = 1000, MaxTotalBytes = 5000 });
        try
        {
            var body = new string('x', 1000);
            for (var i = 0; i < 30; i++)
            {
                bounded.SetCachedResponse($"GET:/big/{i}", 200, body, new Dictionary<string, string>(), 300);

                bounded.GetStatistics().TotalSizeBytes.Should().BeLessThanOrEqualTo(5000);
            }
        }
        finally
        {
            bounded.Dispose();
        }
    }

    [Fact]
    public void Constructor_RejectsNonPositiveMaxEntries()
    {
        var act = () => new CacheService(new CacheServiceOptions { MaxEntries = 0 });

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
