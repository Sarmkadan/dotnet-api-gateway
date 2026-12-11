#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Collections.Concurrent;
using System.Net;
using DotNetApiGateway.Constants;
using DotNetApiGateway.Models;
using DotNetApiGateway.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Contains tests for <see cref="RequestAggregationService"/> covering conditional target selection,
/// strategy execution, error handling, upstream request forwarding and per-part timeouts.
/// </summary>
public class RequestAggregationServiceTests
{
    private const string TenantBody = "{\"tenant\":\"acme\"}";

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData(TenantBody)]
    public async Task AggregateAsync_TargetWithoutCondition_IsAlwaysCalled(string? requestBody)
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        var policy = CreatePolicy(AggregationStrategy.Parallel, Target("always", "http://upstream.test/always"));

        var result = await service.AggregateAsync(policy, requestBody);

        handler.Requests.Select(r => r.Url).Should().Equal("http://upstream.test/always");
        result.GetResponse("always")!.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task AggregateAsync_ConditionalTargetWhoseJsonPathMatchesBody_IsCalled()
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        var policy = CreatePolicy(
            AggregationStrategy.Parallel,
            Target("tenant", "http://upstream.test/tenant", "$.tenant"));

        var result = await service.AggregateAsync(policy, TenantBody);

        handler.Requests.Select(r => r.Url).Should().Equal("http://upstream.test/tenant");
        result.GetResponse("tenant")!.StatusCode.Should().Be(200);
    }

    [Fact]
    public async Task AggregateAsync_ConditionalTargetWhoseJsonPathDoesNotMatchBody_IsSkipped()
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        var policy = CreatePolicy(
            AggregationStrategy.Parallel,
            Target("admin", "http://upstream.test/admin", "$.admin"));

        var result = await service.AggregateAsync(policy, TenantBody);

        handler.Requests.Should().BeEmpty();
        result.Responses.Should().BeEmpty();
        result.SuccessCount.Should().Be(0);
        result.FailureCount.Should().Be(0);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    public async Task AggregateAsync_ConditionalTargetWithNonJsonBody_IsSkipped(string? requestBody)
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        var policy = CreatePolicy(
            AggregationStrategy.Parallel,
            Target("tenant", "http://upstream.test/tenant", "$.tenant"));

        var result = await service.AggregateAsync(policy, requestBody);

        handler.Requests.Should().BeEmpty();
        result.Responses.Should().BeEmpty();
    }

    [Fact]
    public async Task AggregateAsync_InvalidJsonPathCondition_IsLoggedAndSkippedWithoutFailing()
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var logger = new Mock<ILogger<RequestAggregationService>>();
        var service = new RequestAggregationService(new HttpClient(handler), logger.Object);
        var policy = CreatePolicy(
            AggregationStrategy.Parallel,
            Target("broken", "http://upstream.test/broken", "$[?(@.tenant"),
            Target("always", "http://upstream.test/always"));

        var result = await service.AggregateAsync(policy, TenantBody);

        handler.Requests.Select(r => r.Url).Should().Equal("http://upstream.test/always");
        result.GetResponse("broken").Should().BeNull();
        result.FailureCount.Should().Be(0);
        logger.Verify(
            l => l.Log(
                LogLevel.Error,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce);
    }

    [Fact]
    public async Task AggregateAsync_SequentialStrategy_CallsTargetsInOrder()
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        var policy = CreatePolicy(
            AggregationStrategy.Sequential,
            Target("first", "http://upstream.test/first"),
            Target("second", "http://upstream.test/second"),
            Target("third", "http://upstream.test/third"));

        var result = await service.AggregateAsync(policy, null);

        handler.Requests.Select(r => r.Url).Should().Equal(
            "http://upstream.test/first",
            "http://upstream.test/second",
            "http://upstream.test/third");
        result.SuccessCount.Should().Be(3);
    }

    [Fact]
    public async Task AggregateAsync_ParallelStrategy_CallsAllTargets()
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        var policy = CreatePolicy(
            AggregationStrategy.Parallel,
            Target("first", "http://upstream.test/first"),
            Target("second", "http://upstream.test/second"),
            Target("third", "http://upstream.test/third"));

        var result = await service.AggregateAsync(policy, null);

        handler.Requests.Select(r => r.Url).Should().BeEquivalentTo(
            "http://upstream.test/first",
            "http://upstream.test/second",
            "http://upstream.test/third");
        result.SuccessCount.Should().Be(3);
    }

    [Theory]
    [InlineData(AggregationStrategy.Sequential)]
    [InlineData(AggregationStrategy.Parallel)]
    public async Task AggregateAsync_RequiredTargetThrows_ExceptionPropagates(AggregationStrategy strategy)
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>
        {
            ["http://upstream.test/bad"] = () => throw new HttpRequestException("upstream exploded")
        });
        var service = CreateService(handler);
        var policy = CreatePolicy(strategy, Target("bad", "http://upstream.test/bad"));

        Func<Task> act = () => service.AggregateAsync(policy, null);

        await act.Should().ThrowAsync<HttpRequestException>().WithMessage("upstream exploded");
    }

    [Theory]
    [InlineData(AggregationStrategy.Sequential)]
    [InlineData(AggregationStrategy.Parallel)]
    public async Task AggregateAsync_OptionalTargetThrows_RecordsServerErrorPartWithMessage(AggregationStrategy strategy)
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>
        {
            ["http://upstream.test/bad"] = () => throw new HttpRequestException("upstream exploded")
        });
        var service = CreateService(handler);
        var policy = CreatePolicy(
            strategy,
            Target("bad", "http://upstream.test/bad", optional: true),
            Target("fast", "http://upstream.test/fast"));

        var result = await service.AggregateAsync(policy, null);

        var bad = result.GetResponse("bad");
        bad.Should().NotBeNull();
        bad!.StatusCode.Should().Be(500);
        bad.Error.Should().Be("upstream exploded");
        result.GetResponse("fast")!.StatusCode.Should().Be(200);
        result.FailureCount.Should().Be(1);
        result.SuccessCount.Should().Be(1);
    }

    [Fact]
    public async Task AggregateAsync_TargetHeadersAndBody_AreForwardedToUpstream()
    {
        var handler = new RecordingHttpMessageHandler(new Dictionary<string, Func<HttpResponseMessage>>());
        var service = CreateService(handler);
        const string requestBody = "{\"query\":\"orders\"}";
        var target = Target("orders", "http://upstream.test/orders");
        target.Method = DotNetApiGateway.Constants.HttpMethod.POST;
        target.Headers = new Dictionary<string, string> { ["X-Tenant-Id"] = "acme" };
        target.Body = requestBody;
        var policy = CreatePolicy(AggregationStrategy.Sequential, target);

        await service.AggregateAsync(policy, null);

        var recorded = handler.Requests.Should().ContainSingle().Subject;
        recorded.Method.Should().Be("POST");
        recorded.Headers.Should().ContainKey("X-Tenant-Id").WhoseValue.Should().Be("acme");
        recorded.Body.Should().Be(requestBody);
    }

    private static RequestAggregationService CreateService(RecordingHttpMessageHandler handler) =>
        new(new HttpClient(handler), NullLogger<RequestAggregationService>.Instance);

    private static AggregationPolicy CreatePolicy(AggregationStrategy strategy, params ConditionalAggregationTarget[] targets) =>
        new()
        {
            Enabled = true,
            Strategy = strategy,
            Targets = targets
        };

    private static ConditionalAggregationTarget Target(string id, string url, string? condition = null, bool optional = false) =>
        new()
        {
            Id = id,
            UpstreamUrl = url,
            JsonPathCondition = condition,
            Optional = optional
        };

    /// <summary>
    /// Records every outgoing request and answers from <c>responses</c> by absolute URL.
    /// URLs without an entry get a 200 response with a small JSON body.
    /// </summary>
    private sealed class RecordingHttpMessageHandler(IReadOnlyDictionary<string, Func<HttpResponseMessage>> responses) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<RecordedRequest> _requests = new();

        public IReadOnlyList<RecordedRequest> Requests => _requests.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!.ToString();
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            var headers = request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value));
            _requests.Enqueue(new RecordedRequest(url, request.Method.Method, headers, body));

            if (responses.TryGetValue(url, out var respond))
                return respond();

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"ok\":true}")
            };
        }
    }

    private sealed record RecordedRequest(string Url, string Method, Dictionary<string, string> Headers, string? Body);

    /// <summary>
    /// Returns 200 for every path except <c>stalledPath</c>, which waits far longer than the part timeout
    /// and only completes when its request token is cancelled.
    /// </summary>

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
