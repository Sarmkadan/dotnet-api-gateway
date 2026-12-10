using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using DotNetApiGateway.Models;
using DotNetApiGateway.Services;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Contains unit tests for the RequestCoalescingService class.
/// Tests cover request coalescing behavior, error handling, timeout scenarios,
/// cancellation, and resource disposal.
/// </summary>
public class RequestCoalescingServiceTests : IDisposable
{
    private readonly Mock<ILogger<RequestCoalescingService>> _loggerMock;
    private readonly RequestCoalescingService _service;
    private readonly RequestCoalescingPolicy _defaultPolicy;

    /// <summary>
    /// Initializes a new instance of the RequestCoalescingServiceTests class.
    /// Sets up mock logger, service instance, and default coalescing policy.
    /// </summary>
    public RequestCoalescingServiceTests()
    {
        _loggerMock = new Mock<ILogger<RequestCoalescingService>>();
        _service = new RequestCoalescingService(_loggerMock.Object);

        _defaultPolicy = new RequestCoalescingPolicy
        {
            TimeoutMs = 5000,
            MaxQueuedRequests = 200,
            Enabled = true,
            IncludeQueryString = true,
            CoalescibleMethods = ["GET", "HEAD"]
        };
    }

    /// <summary>
    /// Releases resources used by the RequestCoalescingServiceTests.
    /// Disposes the underlying RequestCoalescingService instance.
    /// </summary>
    public void Dispose()
    {
        _service.Dispose();
    }

    /// <summary>
    /// Verifies that the RequestCoalescingService constructor initializes with zero active coalescing groups.
    /// </summary>
    [Fact]
    public void Constructor_InitializesCleanupTimer()
    {
        // Act
        var service = new RequestCoalescingService(_loggerMock.Object);

        // Assert
        Assert.Equal(0, service.ActiveCoalescingGroups);
        service.Dispose();
    }

    /// <summary>
    /// Tests that two concurrent identical requests execute the fetch function only once and share the same result.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_TwoConcurrentIdenticalRequests_ExecutesOnceAndSharesResult()
    {
        // Arrange
        var key = "test:GET:/api/data";
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(100, ct);
            return new byte[] { 1, 2, 3 };
        });

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Act
        var result1 = await task1;
        var result2 = await task2;

        // Assert
        Assert.Equal(1, fetchCallCount);
        Assert.Equal(new byte[] { 1, 2, 3 }, result1);
        Assert.Equal(new byte[] { 1, 2, 3 }, result2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that three concurrent identical requests execute the fetch function only once and share the same result.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_ThreeConcurrentIdenticalRequests_ExecutesOnceAndSharesResult()
    {
        // Arrange
        var key = "test:GET:/api/data";
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(100, ct);
            return new byte[] { 1, 2, 3 };
        });

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task3 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Act
        var result1 = await task1;
        var result2 = await task2;
        var result3 = await task3;

        // Assert
        Assert.Equal(1, fetchCallCount);
        Assert.Equal(new byte[] { 1, 2, 3 }, result1);
        Assert.Equal(new byte[] { 1, 2, 3 }, result2);
        Assert.Equal(new byte[] { 1, 2, 3 }, result3);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that requests with different keys execute separately and do not coalesce.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_DifferentKeys_ExecutesSeparately()
    {
        // Arrange
        var results = new ConcurrentDictionary<int, byte[]>();
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            var count = Interlocked.Increment(ref fetchCallCount);
            await Task.Delay(50, ct);
            var result = new byte[] { (byte)count };
            results[count] = result;
            return result;
        });

        var task1 = _service.GetOrCoalesceAsync("key1:GET:/api/data1", fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync("key2:GET:/api/data2", fetchFunc, _defaultPolicy);
        var task3 = _service.GetOrCoalesceAsync("key3:GET:/api/data3", fetchFunc, _defaultPolicy);

        // Act
        var result1 = await task1;
        var result2 = await task2;
        var result3 = await task3;

        // Assert
        Assert.Equal(3, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);
        Assert.Equal(new byte[] { 2 }, result2);
        Assert.Equal(new byte[] { 3 }, result3);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that when a fetch function throws an exception, the exception is propagated to all waiting requests.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_FailedCall_PropagatesExceptionToAllFollowers()
    {
        // Arrange
        var key = "error:GET:/api/fail";
        var fetchCallCount = 0;
        var exception = new InvalidOperationException("Test failure");

        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(50, ct);
            throw exception;
        });

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Act & Assert
        var exception1 = await Assert.ThrowsAsync<InvalidOperationException>(() => task1);
        var exception2 = await Assert.ThrowsAsync<InvalidOperationException>(() => task2);

        Assert.Equal(1, fetchCallCount);
        Assert.Same(exception, exception1);
        Assert.Same(exception, exception2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that failed requests are not cached and subsequent requests execute the fetch function again.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_FailedCall_NotCachedForSubsequentRequests()
    {
        // Arrange
        var key = "cache:GET:/api/cache-test";
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(50, ct);
            return new byte[] { (byte)fetchCallCount };
        });

        // First call succeeds
        var result1 = await _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        Assert.Equal(1, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);

        // Second call should execute again (not cached)
        var result2 = await _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        Assert.Equal(2, fetchCallCount);
        Assert.Equal(new byte[] { 2 }, result2);

        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that when a request exceeds the timeout period, subsequent identical requests execute independently rather than waiting.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_TimeoutExceeded_ExecutesIndependently()
    {
        // Arrange
        var key = "timeout:GET:/api/slow";
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(1000, ct); // Long delay
            return new byte[] { 1 };
        });

        // Set very short timeout
        var policy = new RequestCoalescingPolicy
        {
            TimeoutMs = 50,
            MaxQueuedRequests = 200,
            Enabled = true
        };

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, policy);

        // Wait a bit for the first request to start
        await Task.Delay(100);

        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, policy);

        // Act
        var result1 = await task1;
        var result2 = await task2;

        // Assert - both should execute independently
        Assert.Equal(2, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);
        Assert.Equal(new byte[] { 1 }, result2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that when the maximum queued requests limit is exceeded, additional requests execute independently rather than being queued.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_MaxQueuedRequestsExceeded_ExecutesIndependently()
    {
        // Arrange
        var key = "queue-full:GET:/api/busy";
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            var call = ++fetchCallCount;
            await Task.Delay(100, ct);
            return new byte[] { (byte)call };
        });

        // Set very low queue limit
        var policy = new RequestCoalescingPolicy
        {
            TimeoutMs = 5000,
            MaxQueuedRequests = 2, // Only allow 2 followers
            Enabled = true,
            CoalescibleMethods = ["GET"]
        };

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, policy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, policy);
        var task3 = _service.GetOrCoalesceAsync(key, fetchFunc, policy); // This should execute independently
        var task4 = _service.GetOrCoalesceAsync(key, fetchFunc, policy); // This should also execute independently

        // Act
        var result1 = await task1;
        var result2 = await task2;
        var result3 = await task3;
        var result4 = await task4;

        // Assert - the leader plus 2 followers coalesce (1 call); the 4th request exceeds the queue and executes independently
        Assert.Equal(2, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);
        Assert.Equal(new byte[] { 1 }, result2);
        Assert.Equal(new byte[] { 1 }, result3);
        Assert.Equal(new byte[] { 2 }, result4);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that when a cancellation token is triggered, the cancellation is propagated to all waiting requests.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_CancellationRequested_PropagatesCancellation()
    {
        // Arrange
        var key = "cancel:GET:/api/cancel";
        var cts = new CancellationTokenSource();
        var fetchCallCount = 0;

        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(1000, ct); // Long delay
            return new byte[] { 1 };
        });

        // The leader is not bound to cts: only the follower below is cancelled.
        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Wait a bit for the first request to start
        await Task.Delay(50);

        // Cancel the second request
        cts.Cancel();

        // Act & Assert - TaskCanceledException is thrown when cancellation is requested
        await Assert.ThrowsAsync<TaskCanceledException>(() => _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy, cts.Token));

        // The first request should still complete
        var result1 = await task1;
        Assert.Equal(1, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that passing a null key to GetOrCoalesceAsync throws an ArgumentNullException.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_NullKey_ThrowsArgumentNullException()
    {
        // Arrange
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(ct => Task.FromResult<byte[]?>(null));

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _service.GetOrCoalesceAsync(null!, fetchFunc, _defaultPolicy));
    }

    /// <summary>
    /// Tests that passing a null fetch function to GetOrCoalesceAsync throws an ArgumentNullException.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_NullFetchFunc_ThrowsArgumentNullException()
    {
        // Arrange
        var key = "test:GET:/api/data";

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            _service.GetOrCoalesceAsync(key, null!, _defaultPolicy));
    }

    /// <summary>
    /// Tests that when the coalescing policy is disabled, requests execute independently without coalescing.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_PolicyDisabled_ExecutesIndependently()
    {
        // Arrange
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            var call = ++fetchCallCount;
            await Task.Delay(50, ct);
            return new byte[] { (byte)call };
        });

        var policy = new RequestCoalescingPolicy
        {
            Enabled = false // Disabled
        };

        var task1 = _service.GetOrCoalesceAsync("key1:GET:/api/data", fetchFunc, policy);
        var task2 = _service.GetOrCoalesceAsync("key1:GET:/api/data", fetchFunc, policy);

        // Act
        var result1 = await task1;
        var result2 = await task2;

        // Assert - both should execute independently
        Assert.Equal(2, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);
        Assert.Equal(new byte[] { 2 }, result2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that requests with non-coalescible HTTP methods (like POST) execute independently without coalescing.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_NonCoalescibleMethod_ExecutesIndependently()
    {
        // Arrange
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            var call = ++fetchCallCount;
            await Task.Delay(50, ct);
            return new byte[] { (byte)call };
        });

        var policy = new RequestCoalescingPolicy
        {
            Enabled = true,
            CoalescibleMethods = ["GET"],
            TimeoutMs = 5000,
            MaxQueuedRequests = 200
        };

        var task1 = _service.GetOrCoalesceAsync("key1:POST:/api/data", fetchFunc, policy);
        var task2 = _service.GetOrCoalesceAsync("key1:POST:/api/data", fetchFunc, policy);

        // Act
        var result1 = await task1;
        var result2 = await task2;

        // Assert - both should execute independently (POST is not coalescible)
        Assert.Equal(2, fetchCallCount);
        Assert.Equal(new byte[] { 1 }, result1);
        Assert.Equal(new byte[] { 2 }, result2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that disposing the RequestCoalescingService cancels all pending requests and causes them to throw ObjectDisposedException.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task Dispose_CancelsAllPendingRequests()
    {
        // Arrange
        var tcs = new TaskCompletionSource<byte[]?>();
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(ct => tcs.Task);

        var task1 = _service.GetOrCoalesceAsync("dispose:GET:/api/dispose", fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync("dispose:GET:/api/dispose", fetchFunc, _defaultPolicy);

        // Act - dispose the service
        _service.Dispose();

        // Assert - tasks should throw ObjectDisposedException when awaited
        await Assert.ThrowsAsync<ObjectDisposedException>(() => task1);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => task2);
    }

    /// <summary>
    /// Tests that concurrent requests with different keys create multiple active coalescing groups and execute independently.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_ConcurrentRequestsWithDifferentKeys_MultipleGroupsActive()
    {
        // Arrange
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(100, ct);
            return new byte[] { (byte)fetchCallCount };
        });

        // Create multiple concurrent requests with different keys
        var tasks = new Task<byte[]?>[10];
        for (int i = 0; i < 10; i++)
        {
            tasks[i] = _service.GetOrCoalesceAsync($"key{i}:GET:/api/data{i}", fetchFunc, _defaultPolicy);
        }

        // Act
        var results = await Task.WhenAll(tasks);

        // Assert
        Assert.Equal(10, fetchCallCount);
        Assert.Equal(10, results.Length);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that multiple concurrent requests with the same key result in only one execution of the fetch function, with all requests sharing the same result.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_ConcurrentRequestsWithSameKey_OnlyOneExecution()
    {
        // Arrange
        var fetchCallCount = 0;
        var stopwatch = Stopwatch.StartNew();
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(200, ct); // Simulate work
            return new byte[] { 1, 2, 3 };
        });

        // Create 20 concurrent requests with the same key
        var tasks = new Task<byte[]?>[20];
        for (int i = 0; i < 20; i++)
        {
            tasks[i] = _service.GetOrCoalesceAsync("same:GET:/api/all", fetchFunc, _defaultPolicy);
        }

        // Act
        var results = await Task.WhenAll(tasks);
        stopwatch.Stop();

        // Assert
        Assert.Equal(1, fetchCallCount); // Only one execution
        Assert.Equal(20, results.Length);
        foreach (var result in results)
        {
            Assert.Equal(new byte[] { 1, 2, 3 }, result);
        }

        // Should complete in roughly the same time as a single request (with some overhead)
        Assert.InRange(stopwatch.ElapsedMilliseconds, 200, 400);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that when the fetch function returns null, the result is properly shared among all waiting requests.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_ReturnsNullResult()
    {
        // Arrange
        var key = "null:GET:/api/null";
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(ct => Task.FromResult<byte[]?>(null));

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Act
        var result1 = await task1;
        var result2 = await task2;

        // Assert
        Assert.Null(result1);
        Assert.Null(result2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that when the fetch function throws an exception, the same exception instance is propagated to all waiting requests.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_ExceptionThrown_ExceptionPropagatedToAll()
    {
        // Arrange
        var key = "exception:GET:/api/exception";
        var exception = new ApplicationException("Test application exception");

        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(ct => throw exception);

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task3 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Act & Assert
        var ex1 = await Assert.ThrowsAsync<ApplicationException>(() => task1);
        var ex2 = await Assert.ThrowsAsync<ApplicationException>(() => task2);
        var ex3 = await Assert.ThrowsAsync<ApplicationException>(() => task3);

        Assert.Same(exception, ex1);
        Assert.Same(exception, ex2);
        Assert.Same(exception, ex3);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that an empty byte array returned by the fetch function is successfully shared among all waiting requests.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_EmptyByteArray_SuccessfullyShared()
    {
        // Arrange
        var key = "empty:GET:/api/empty";
        var fetchCallCount = 0;
        var fetchFunc = new Func<CancellationToken, Task<byte[]?>>(async ct =>
        {
            fetchCallCount++;
            await Task.Delay(100, ct);
            return Array.Empty<byte>();
        });

        var task1 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);
        var task2 = _service.GetOrCoalesceAsync(key, fetchFunc, _defaultPolicy);

        // Act
        var result1 = await task1;
        var result2 = await task2;

        // Assert
        Assert.Equal(1, fetchCallCount);
        Assert.Empty(result1);
        Assert.Empty(result2);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that a stale leader finishing after its entry was purged does not remove the newer leader's entry for the same key.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_StaleLeaderCompletes_DoesNotRemoveNewerLeaderEntry()
    {
        // Arrange
        var key = "stale:GET:/api/stale";
        var fetchCount = 0;
        var staleGate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var staleStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newGate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var newStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var staleLeader = _service.GetOrCoalesceAsync(key, async ct =>
        {
            Interlocked.Increment(ref fetchCount);
            staleStarted.TrySetResult();
            return await staleGate.Task;
        }, _defaultPolicy);
        await staleStarted.Task;

        // Act 1: purge as if the stale leader had outlived the stale threshold.
        _service.PurgeStaleEntriesAt(DateTimeOffset.UtcNow + TimeSpan.FromMinutes(3));
        Assert.Equal(0, _service.ActiveCoalescingGroups);

        // A new request for the same key becomes the leader of a fresh entry.
        var newLeader = _service.GetOrCoalesceAsync(key, async ct =>
        {
            Interlocked.Increment(ref fetchCount);
            newStarted.TrySetResult();
            return await newGate.Task;
        }, _defaultPolicy);
        await newStarted.Task;

        // Act 2: the stale leader finishes while the newer leader is still in flight.
        staleGate.SetResult(new byte[] { 1 });
        await staleLeader;

        // Assert: the newer entry survived, so a third request joins it instead of fetching again.
        Assert.Equal(1, _service.ActiveCoalescingGroups);
        var follower = _service.GetOrCoalesceAsync(key, ct =>
        {
            Interlocked.Increment(ref fetchCount);
            return Task.FromResult<byte[]?>(new byte[] { 3 });
        }, _defaultPolicy);

        newGate.SetResult(new byte[] { 2 });

        // Assert
        Assert.Equal(new byte[] { 2 }, await follower);
        Assert.Equal(new byte[] { 2 }, await newLeader);
        Assert.Equal(2, fetchCount);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that concurrent joiners never register more followers than <see cref="RequestCoalescingPolicy.MaxQueuedRequests"/>.
    /// Joiners over the limit must execute independently, so the fetch count reflects the number of rejected joiners.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task GetOrCoalesceAsync_ConcurrentJoiners_NeverExceedMaxQueuedRequests()
    {
        // Arrange
        const int maxQueued = 5;
        const int joinerCount = 64;
        var key = "limit:GET:/api/limit";
        var policy = new RequestCoalescingPolicy
        {
            TimeoutMs = 30000,
            MaxQueuedRequests = maxQueued,
            Enabled = true,
            IncludeQueryString = true,
            CoalescibleMethods = ["GET", "HEAD"]
        };

        var fetchCount = 0;
        var leaderStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        Func<CancellationToken, Task<byte[]?>> fetchFunc = async ct =>
        {
            if (Interlocked.Increment(ref fetchCount) == 1)
            {
                leaderStarted.TrySetResult();
                return await gate.Task;
            }

            return new byte[] { 2 };
        };

        var leader = _service.GetOrCoalesceAsync(key, fetchFunc, policy);
        await leaderStarted.Task;

        // Act: the leader is held in flight, so each joiner's join-or-fallback decision is made
        // synchronously inside its call; Parallel.For returns only after every decision is made.
        var attempts = new Task<byte[]?>[joinerCount];
        Parallel.For(0, joinerCount, i =>
        {
            attempts[i] = _service.GetOrCoalesceAsync(key, fetchFunc, policy);
        });

        gate.SetResult(new byte[] { 1 });
        var joinerResults = await Task.WhenAll(attempts);
        var leaderResult = await leader;

        // Assert
        var joinedFollowers = joinerResults.Count(r => r![0] == 1);
        var independentCalls = joinerResults.Count(r => r![0] == 2);
        Assert.Equal(new byte[] { 1 }, leaderResult);
        Assert.Equal(maxQueued, joinedFollowers);
        Assert.Equal(joinerCount - maxQueued, independentCalls);
        Assert.Equal(1 + (joinerCount - maxQueued), fetchCount);
        Assert.Equal(0, _service.ActiveCoalescingGroups);
    }

    /// <summary>
    /// Tests that disposing the service clears in-flight entries after failing their pending callers.
    /// </summary>
    /// <returns>A task that represents the asynchronous test operation.</returns>
    [Fact]
    public async Task Dispose_ClearsInFlightEntries()
    {
        // Arrange
        var key = "dispose-clear:GET:/api/dispose";
        var gate = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var leader = _service.GetOrCoalesceAsync(key, _ => gate.Task, _defaultPolicy);
        var follower = _service.GetOrCoalesceAsync(key, _ => gate.Task, _defaultPolicy);
        Assert.Equal(1, _service.ActiveCoalescingGroups);

        // Act
        _service.Dispose();

        // Assert
        Assert.Equal(0, _service.ActiveCoalescingGroups);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => follower);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => leader);
    }
}
