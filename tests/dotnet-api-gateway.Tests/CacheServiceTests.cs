#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DotNetApiGateway.Services;
using FluentAssertions;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Unit tests for CacheService and its CacheEntry / CacheStatistics helpers.
/// </summary>
public class CacheServiceTests : IDisposable
{
    private readonly CacheService _cache = new();

    public void Dispose()
    {
        _cache.Dispose();
    }

    private sealed class SampleDto
    {
        public int Id { get; set; }
        public string Name { get; set; } = string.Empty;
    }

    [Fact]
    public void SetCachedResponse_ThenTryGetCachedResponse_ReturnsEntryWithStatusBodyAndHeaders()
    {
        var headers = new Dictionary<string, string>
        {
            ["Content-Type"] = "application/json",
            ["X-Cache-Source"] = "gateway"
        };

        _cache.SetCachedResponse("GET:/items/1", 201, "{\"id\":1}", headers, 60);

        var found = _cache.TryGetCachedResponse("GET:/items/1", out var entry);

        found.Should().BeTrue();
        entry.Should().NotBeNull();
        entry!.Key.Should().Be("GET:/items/1");
        entry.StatusCode.Should().Be(201);
        entry.ResponseBody.Should().Be("{\"id\":1}");
        entry.Headers.Should().BeEquivalentTo(headers);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-30)]
    public void TryGetCachedResponse_NonPositiveDuration_ReportsMissingAndRemovesEntry(int durationSeconds)
    {
        _cache.SetCachedResponse("stale", 200, "body", new Dictionary<string, string>(), durationSeconds);

        // Zero-second entries expire at their set time; wait so that UtcNow is strictly past ExpiresAt.
        Thread.Sleep(10);

        var found = _cache.TryGetCachedResponse("stale", out var entry);

        found.Should().BeFalse();
        entry.Should().BeNull();
        _cache.GetStatistics().EntriesCount.Should().Be(0);
    }

    [Fact]
    public void InvalidateByPrefix_ReturnsExactRemovedCount_AndLeavesNonMatchingKeys()
    {
        var headers = new Dictionary<string, string>();
        _cache.SetCachedResponse("api:users:1", 200, "a", headers, 60);
        _cache.SetCachedResponse("api:users:2", 200, "b", headers, 60);
        _cache.SetCachedResponse("api:orders:1", 200, "c", headers, 60);

        var removed = _cache.InvalidateByPrefix("api:users");

        removed.Should().Be(2);
        _cache.TryGetCachedResponse("api:users:1", out _).Should().BeFalse();
        _cache.TryGetCachedResponse("api:users:2", out _).Should().BeFalse();
        _cache.TryGetCachedResponse("api:orders:1", out _).Should().BeTrue();
    }

    [Fact]
    public void InvalidateByPrefix_IsCaseSensitive()
    {
        var headers = new Dictionary<string, string>();
        _cache.SetCachedResponse("api:users:1", 200, "a", headers, 60);
        _cache.SetCachedResponse("API:users:2", 200, "b", headers, 60);

        var removed = _cache.InvalidateByPrefix("API");

        removed.Should().Be(1);
        _cache.TryGetCachedResponse("api:users:1", out _).Should().BeTrue();
        _cache.TryGetCachedResponse("API:users:2", out _).Should().BeFalse();
    }

    [Fact]
    public async Task GetAsync_InvalidJsonForType_ReturnsNullInsteadOfThrowing()
    {
        _cache.SetCachedResponse("broken", 200, "this is not json", new Dictionary<string, string>(), 60);

        var result = await _cache.GetAsync<SampleDto>("broken");

        result.Should().BeNull();
    }

    [Fact]
    public async Task SetAsync_SubSecondDuration_IsClampedToOneSecond()
    {
        await _cache.SetAsync("short", new SampleDto { Id = 7, Name = "x" }, TimeSpan.FromMilliseconds(200));

        // Without the Math.Max(1, ...) clamp, (int)0.2 == 0 and the entry would already be expired.
        var found = _cache.TryGetCachedResponse("short", out var entry);

        found.Should().BeTrue();
        entry.Should().NotBeNull();
        var lifetime = entry!.ExpiresAt - entry.CachedAt;
        lifetime.Should().BeGreaterThan(TimeSpan.FromMilliseconds(900));
        lifetime.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public void Clear_ReturnsPreviousCount()
    {
        var headers = new Dictionary<string, string>();
        _cache.SetCachedResponse("a", 200, "1", headers, 60);
        _cache.SetCachedResponse("b", 200, "2", headers, 60);
        _cache.SetCachedResponse("c", 200, "3", headers, 60);

        var removed = _cache.Clear();

        removed.Should().Be(3);
        _cache.GetStatistics().EntriesCount.Should().Be(0);
        _cache.Clear().Should().Be(0);
    }

    [Fact]
    public async Task RemoveExpiredEntriesAsync_RemovesOnlyExpiredEntries()
    {
        var headers = new Dictionary<string, string>();
        _cache.SetCachedResponse("expired-1", 200, "x", headers, -5);
        _cache.SetCachedResponse("expired-2", 200, "y", headers, -1);
        _cache.SetCachedResponse("live", 200, "z", headers, 60);

        var removed = await _cache.RemoveExpiredEntriesAsync();

        removed.Should().Be(2);
        _cache.GetStatistics().EntriesCount.Should().Be(1);
        _cache.TryGetCachedResponse("live", out _).Should().BeTrue();
    }

    [Fact]
    public void CacheEntry_GetSizeBytes_CountsUtf8BytesForNonAsciiContent()
    {
        var entry = new CacheEntry
        {
            Key = "k",
            ResponseBody = "ü",
            Headers = new Dictionary<string, string> { ["ö"] = "é" }
        };

        // "k" = 1 byte, "ü" = 2 bytes, "ö" = 2 bytes, "é" = 2 bytes
        entry.GetSizeBytes().Should().Be(7);
    }

    [Fact]
    public void CacheStatistics_GetHitRate_DividesTotalHitsByEntriesNotByLookups()
    {
        var headers = new Dictionary<string, string>();
        _cache.SetCachedResponse("hot", 200, "x", headers, 60);
        _cache.SetCachedResponse("cold", 200, "y", headers, 60);

        // Three lookups against "hot" and one miss: TotalHits = 3, EntriesCount = 2.
        _cache.TryGetCachedResponse("hot", out _);
        _cache.TryGetCachedResponse("hot", out _);
        _cache.TryGetCachedResponse("hot", out _);
        _cache.TryGetCachedResponse("missing", out _);

        var stats = _cache.GetStatistics();

        stats.TotalHits.Should().Be(3);
        stats.EntriesCount.Should().Be(2);
        // Documented semantics: hits / entries (1.5), not hits / lookups (0.75).
        // Changing this is a deliberate decision and must update this test.
        stats.GetHitRate().Should().Be(1.5);
    }

    [Fact]
    public void CacheStatistics_GetHitRate_ReturnsZeroWhenCacheIsEmpty()
    {
        _cache.GetStatistics().GetHitRate().Should().Be(0);
    }
}
