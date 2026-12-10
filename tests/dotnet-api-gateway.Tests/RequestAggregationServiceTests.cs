#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Net;
using DotNetApiGateway.Constants;
using DotNetApiGateway.Models;
using DotNetApiGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Contains tests for <see cref="RequestAggregationService"/> covering per-part timeouts.
/// </summary>
public class RequestAggregationServiceTests
{
    [Theory]
    [InlineData(AggregationStrategy.Parallel)]
    [InlineData(AggregationStrategy.Sequential)]
    public async Task AggregateAsync_OptionalTargetExceedsPartTimeout_RecordsTimeoutPartAndSucceeds(AggregationStrategy strategy)
    {
        using var httpClient = new HttpClient(new StallingHttpMessageHandler("/slow"));
        var service = new RequestAggregationService(httpClient, NullLogger<RequestAggregationService>.Instance);

        var policy = new AggregationPolicy
        {
            Enabled = true,
            Strategy = strategy,
            Targets =
            [
                new ConditionalAggregationTarget
                {
                    Id = "slow",
                    UpstreamUrl = "http://upstream.test/slow",
                    TimeoutSeconds = 1,
                    PerPartTimeoutSeconds = 1,
                    Optional = true
                },
                new ConditionalAggregationTarget
                {
                    Id = "fast",
                    UpstreamUrl = "http://upstream.test/fast",
                    TimeoutSeconds = 5,
                    PerPartTimeoutSeconds = 5,
                    Optional = false
                }
            ]
        };

        var result = await service.AggregateAsync(policy, null);

        result.GetResponse("fast")!.StatusCode.Should().Be(200);

        var slow = result.GetResponse("slow");
        slow.Should().NotBeNull();
        slow!.StatusCode.Should().Be((int)HttpStatusCode.GatewayTimeout);
        slow.Error.Should().Be("timeout");
        result.FailureCount.Should().Be(1);
        result.SuccessCount.Should().Be(1);
    }

    /// <summary>
    /// Returns 200 for every path except <c>stalledPath</c>, which waits far longer than the part timeout
    /// and only completes when its request token is cancelled.
    /// </summary>
    private sealed class StallingHttpMessageHandler(string stalledPath) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.AbsolutePath == stalledPath)
            {
                await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        }
    }
}
