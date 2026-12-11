#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System;
using System.Threading.Tasks;
using DotNetApiGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Tests for the stale-while-error fallback in <see cref="RequestCachingDecorator"/>, backed by a real <see cref="CacheService"/>.
/// </summary>
public class RequestCachingDecoratorTests : IDisposable
{
    private const string Key = "GET:/catalog/items";

    private readonly CacheService _cache = new();
    private readonly RequestCachingDecorator _decorator;

    public RequestCachingDecoratorTests()
    {
        _decorator = new RequestCachingDecorator(_cache, NullLogger<RequestCachingDecorator>.Instance);
    }

    public void Dispose()
    {
        _cache.Dispose();
    }

    private sealed class SampleDto
    {
        public int Id { get; set; }
    }

    private static Task<SampleDto> Fail() =>
        Task.FromException<SampleDto>(new InvalidOperationException("source unavailable"));

    [Fact]
    public async Task FailingFetch_AfterFreshEntryExpires_ReturnsStaleValue()
    {
        var first = await _decorator.GetOrFetchWithFallbackAsync(
            Key, () => Task.FromResult(new SampleDto { Id = 1 }), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

        // Expire only the fresh entry; the stale copy must still be within its TTL.
        _cache.TryGetCachedResponse(Key, out var fresh).Should().BeTrue();
        fresh!.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);

        var fallback = await _decorator.GetOrFetchWithFallbackAsync(
            Key, Fail, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

        first!.Id.Should().Be(1);
        fallback.Should().NotBeNull();
        fallback!.Id.Should().Be(1);
    }

    [Fact]
    public async Task FailingFetch_WithNoStaleEntry_Rethrows()
    {
        var act = () => _decorator.GetOrFetchWithFallbackAsync(
            Key, Fail, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("source unavailable");
    }

    [Fact]
    public async Task SuccessfulFetch_WithNullStaleTtl_WritesStaleCopyWithTenTimesCacheDuration()
    {
        var cacheDuration = TimeSpan.FromMinutes(2);

        await _decorator.GetOrFetchWithFallbackAsync(
            Key, () => Task.FromResult(new SampleDto { Id = 7 }), cacheDuration);

        _cache.TryGetCachedResponse($"{Key}:stale", out var stale).Should().BeTrue();
        stale!.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.Add(cacheDuration * 10), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task InvalidateAsync_ByPrefix_RemovesStaleCopyAsWell()
    {
        await _decorator.GetOrFetchWithFallbackAsync(
            Key, () => Task.FromResult(new SampleDto { Id = 3 }), TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

        _cache.TryGetCachedResponse($"{Key}:stale", out _).Should().BeTrue("stale copy must exist before invalidation");

        await _decorator.InvalidateAsync("GET:/catalog");

        _cache.TryGetCachedResponse(Key, out _).Should().BeFalse();
        _cache.TryGetCachedResponse($"{Key}:stale", out _).Should().BeFalse();

        var act = () => _decorator.GetOrFetchWithFallbackAsync(
            Key, Fail, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(10));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }
}
