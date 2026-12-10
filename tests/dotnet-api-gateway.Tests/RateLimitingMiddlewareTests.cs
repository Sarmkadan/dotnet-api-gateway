#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using DotNetApiGateway.Constants;
using DotNetApiGateway.Middleware;
using DotNetApiGateway.Models;
using DotNetApiGateway.Repositories;
using DotNetApiGateway.Services;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Tests for <see cref="RateLimitingMiddleware"/> using a real <see cref="RateLimitingService"/>
/// backed by <see cref="InMemoryRateLimitStore"/>.
/// </summary>
public sealed class RateLimitingMiddlewareTests
{
    private const string RemoteIp = "10.0.0.1";

    private static RateLimitPolicy TokenBucketPolicy(int burstSize, string keyGenerator = "ClientIp") => new()
    {
        Enabled = true,
        Strategy = RateLimitStrategy.TokenBucket,
        RequestsPerMinute = burstSize,
        BurstSize = burstSize,
        KeyGenerator = keyGenerator
    };

    private static GatewayRoute CreateRoute(string id, RateLimitPolicy policy) => new()
    {
        Id = id,
        RateLimitPolicy = policy
    };

    private static RateLimitingService CreateRateLimitingService()
    {
        var store = new InMemoryRateLimitStore(NullLogger<InMemoryRateLimitStore>.Instance);
        var factory = new Mock<IRateLimitStoreFactory>();
        factory.Setup(f => f.GetStore(It.IsAny<RateLimitPolicy>())).Returns(store);
        return new RateLimitingService(factory.Object, NullLogger<RateLimitingService>.Instance);
    }

    private static DefaultHttpContext CreateContext(GatewayRoute route, string? headerName = null, string? headerValue = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(RemoteIp);
        context.Items[GatewayConstants.GatewayRouteItemKey] = route;
        if (headerName is not null && headerValue is not null)
        {
            context.Request.Headers[headerName] = headerValue;
        }
        return context;
    }

    private static async Task<int> InvokeAsync(RateLimitingMiddleware middleware, HttpContext context, RateLimitingService service)
    {
        await middleware.InvokeAsync(context, new RoutingService(new GatewayRouteRepository()), service);
        return context.Response.StatusCode;
    }

    /// <summary>
    /// Tests that two routes using different policies keep separate counters, so exhausting one route's quota does not limit the other.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task InvokeAsync_TwoRoutesWithDifferentPolicies_KeepSeparateCounters()
    {
        // Arrange
        var service = CreateRateLimitingService();
        var nextCalls = 0;
        var middleware = new RateLimitingMiddleware(_ => { nextCalls++; return Task.CompletedTask; }, NullLogger<RateLimitingMiddleware>.Instance);
        var routeA = CreateRoute("route-a", TokenBucketPolicy(burstSize: 1));
        var routeB = CreateRoute("route-b", TokenBucketPolicy(burstSize: 1));

        // Act
        var firstA = await InvokeAsync(middleware, CreateContext(routeA), service);
        var secondA = await InvokeAsync(middleware, CreateContext(routeA), service);
        var firstB = await InvokeAsync(middleware, CreateContext(routeB), service);

        // Assert
        firstA.Should().NotBe(StatusCodes.Status429TooManyRequests);
        secondA.Should().Be(StatusCodes.Status429TooManyRequests);
        firstB.Should().NotBe(StatusCodes.Status429TooManyRequests);
        nextCalls.Should().Be(2);
    }

    /// <summary>
    /// Tests that a request without the configured custom header is still rate limited instead of bypassing the limiter.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task InvokeAsync_MissingCustomHeader_IsStillRateLimited()
    {
        // Arrange
        var service = CreateRateLimitingService();
        var nextCalls = 0;
        var middleware = new RateLimitingMiddleware(_ => { nextCalls++; return Task.CompletedTask; }, NullLogger<RateLimitingMiddleware>.Instance);
        var route = CreateRoute("route-header", TokenBucketPolicy(burstSize: 1, keyGenerator: "customheader:X-Tenant-Id"));

        // Act
        var first = await InvokeAsync(middleware, CreateContext(route), service);
        var second = await InvokeAsync(middleware, CreateContext(route), service);

        // Assert
        first.Should().NotBe(StatusCodes.Status429TooManyRequests);
        second.Should().Be(StatusCodes.Status429TooManyRequests);
        nextCalls.Should().Be(1);
    }

    /// <summary>
    /// Tests that allowed responses do not carry a Retry-After header.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task InvokeAsync_AllowedRequest_DoesNotSetRetryAfter()
    {
        // Arrange
        var service = CreateRateLimitingService();
        var middleware = new RateLimitingMiddleware(_ => Task.CompletedTask, NullLogger<RateLimitingMiddleware>.Instance);
        var route = CreateRoute("route-allowed", TokenBucketPolicy(burstSize: 5));
        var context = CreateContext(route);

        // Act
        await InvokeAsync(middleware, context, service);

        // Assert
        context.Response.Headers.ContainsKey("RateLimit-Limit").Should().BeTrue();
        context.Response.Headers.ContainsKey("Retry-After").Should().BeFalse();
    }

    /// <summary>
    /// Tests that rejected (429) responses carry a Retry-After header.
    /// </summary>
    /// <returns>A task that represents the asynchronous operation.</returns>
    [Fact]
    public async Task InvokeAsync_RateLimitExceeded_SetsRetryAfter()
    {
        // Arrange
        var service = CreateRateLimitingService();
        var middleware = new RateLimitingMiddleware(_ => Task.CompletedTask, NullLogger<RateLimitingMiddleware>.Instance);
        var route = CreateRoute("route-exceeded", TokenBucketPolicy(burstSize: 1));
        await InvokeAsync(middleware, CreateContext(route), service);
        var context = CreateContext(route);

        // Act
        var status = await InvokeAsync(middleware, context, service);

        // Assert
        status.Should().Be(StatusCodes.Status429TooManyRequests);
        context.Response.Headers.ContainsKey("Retry-After").Should().BeTrue();
    }
}
