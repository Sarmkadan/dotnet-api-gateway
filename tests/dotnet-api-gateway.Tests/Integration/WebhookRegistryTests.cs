#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetApiGateway.Configuration;
using System.Net;
using DotNetApiGateway.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace DotNetApiGateway.Tests.Integration;

/// <summary>
/// Tests for WebhookRegistry class to verify registration, unregistration, and event routing functionality.
/// </summary>
public sealed class WebhookRegistryTests
{
    private readonly Mock<ILogger<WebhookRegistry>> _mockLogger;
    private readonly WebhookRegistry _registry;

    public WebhookRegistryTests()
    {
        _mockLogger = new Mock<ILogger<WebhookRegistry>>();
        var urlValidator = new WebhookCallbackUrlValidator(
            Options.Create(new WebhookSecurityOptions()),
            new Mock<ILogger<WebhookCallbackUrlValidator>>().Object);
        _registry = new WebhookRegistry(_mockLogger.Object, urlValidator, new Mock<IHttpClientFactory>().Object);
    }

    /// <summary>
    /// Creates a registry whose webhook deliveries are answered by the given stub handler instead of the network.
    /// </summary>
    private WebhookRegistry CreateRegistryWithHandler(StubHttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(WebhookRegistry.HttpClientName))
            .Returns(() => new HttpClient(handler, disposeHandler: false));

        var urlValidator = new WebhookCallbackUrlValidator(
            Options.Create(new WebhookSecurityOptions()),
            new Mock<ILogger<WebhookCallbackUrlValidator>>().Object);
        return new WebhookRegistry(_mockLogger.Object, urlValidator, factory.Object);
    }

    /// <summary>
    /// Creates a subscription that never retries, so each publish produces exactly one delivery attempt.
    /// </summary>
    private static global::DotNetApiGateway.Integration.WebhookSubscription CreateNoRetrySubscription() =>
        new()
        {
            CallbackUrl = "https://93.184.216.34/webhook",
            EventTypes = ["user.created"],
            CurrentSecret = "secret123",
            RetryPolicy = new global::DotNetApiGateway.Integration.WebhookRetryPolicy { MaxRetries = 0 }
        };

    /// <summary>
    /// Stub HTTP handler that answers every request with <see cref="StatusCode"/> and counts the calls.
    /// </summary>
    private sealed class StubHttpMessageHandler : HttpMessageHandler
    {
        public HttpStatusCode StatusCode { get; set; }

        public int CallCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            CallCount++;
            return Task.FromResult(new HttpResponseMessage(StatusCode));
        }
    }

    /// <summary>
    /// Tests that five consecutive failures within one hour auto-disable the subscription.
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_FiveFailuresWithinWindow_DisablesSubscription()
    {
        // Arrange
        var handler = new StubHttpMessageHandler { StatusCode = HttpStatusCode.InternalServerError };
        var registry = CreateRegistryWithHandler(handler);
        var subscription = CreateNoRetrySubscription();
        registry.Register(subscription);

        // Act
        for (int i = 0; i < 5; i++)
        {
            await registry.PublishEventAsync(new global::DotNetApiGateway.Integration.WebhookEvent { EventType = "user.created" });
        }

        // Assert
        handler.CallCount.Should().Be(5);
        subscription.ConsecutiveFailures.Should().Be(5);
        subscription.Active.Should().BeFalse();
    }

    /// <summary>
    /// Tests that four consecutive failures do not auto-disable the subscription.
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_FourFailures_KeepsSubscriptionActive()
    {
        // Arrange
        var handler = new StubHttpMessageHandler { StatusCode = HttpStatusCode.InternalServerError };
        var registry = CreateRegistryWithHandler(handler);
        var subscription = CreateNoRetrySubscription();
        registry.Register(subscription);

        // Act
        for (int i = 0; i < 4; i++)
        {
            await registry.PublishEventAsync(new global::DotNetApiGateway.Integration.WebhookEvent { EventType = "user.created" });
        }

        // Assert
        subscription.ConsecutiveFailures.Should().Be(4);
        subscription.Active.Should().BeTrue();
    }

    /// <summary>
    /// Tests that a fifth failure landing more than one hour after the streak's first failure does not disable the subscription
    /// and starts a new streak.
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_FifthFailureOutsideWindow_DoesNotDisableSubscription()
    {
        // Arrange
        var handler = new StubHttpMessageHandler { StatusCode = HttpStatusCode.InternalServerError };
        var registry = CreateRegistryWithHandler(handler);
        var subscription = CreateNoRetrySubscription();
        subscription.ConsecutiveFailures = 4;
        subscription.FirstFailureTime = DateTime.UtcNow.AddMinutes(-90);
        subscription.LastFailureTime = DateTime.UtcNow.AddMinutes(-30);
        registry.Register(subscription);

        // Act
        await registry.PublishEventAsync(new global::DotNetApiGateway.Integration.WebhookEvent { EventType = "user.created" });

        // Assert
        handler.CallCount.Should().Be(1);
        subscription.Active.Should().BeTrue();
        subscription.ConsecutiveFailures.Should().Be(1);
        subscription.FirstFailureTime.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// Tests that a fifth failure landing within one hour of the streak's first failure disables the subscription
    /// even when the earlier failures were recorded long before the publish.
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_FifthFailureWithinWindowOfStreakStart_DisablesSubscription()
    {
        // Arrange
        var handler = new StubHttpMessageHandler { StatusCode = HttpStatusCode.InternalServerError };
        var registry = CreateRegistryWithHandler(handler);
        var subscription = CreateNoRetrySubscription();
        subscription.ConsecutiveFailures = 4;
        subscription.FirstFailureTime = DateTime.UtcNow.AddMinutes(-30);
        subscription.LastFailureTime = DateTime.UtcNow.AddMinutes(-1);
        registry.Register(subscription);

        // Act
        await registry.PublishEventAsync(new global::DotNetApiGateway.Integration.WebhookEvent { EventType = "user.created" });

        // Assert
        subscription.ConsecutiveFailures.Should().Be(5);
        subscription.Active.Should().BeFalse();
    }

    /// <summary>
    /// Tests that a successful delivery clears the failure streak, so earlier failures no longer count toward auto-disable.
    /// </summary>
    [Fact]
    public async Task PublishEventAsync_SuccessAfterFailures_ClearsFailureStreak()
    {
        // Arrange
        var handler = new StubHttpMessageHandler { StatusCode = HttpStatusCode.OK };
        var registry = CreateRegistryWithHandler(handler);
        var subscription = CreateNoRetrySubscription();
        subscription.ConsecutiveFailures = 4;
        subscription.FirstFailureTime = DateTime.UtcNow.AddMinutes(-5);
        subscription.LastFailureTime = DateTime.UtcNow.AddMinutes(-1);
        registry.Register(subscription);

        // Act
        await registry.PublishEventAsync(new global::DotNetApiGateway.Integration.WebhookEvent { EventType = "user.created" });

        // Assert
        handler.CallCount.Should().Be(1);
        subscription.Active.Should().BeTrue();
        subscription.ConsecutiveFailures.Should().Be(0);
        subscription.FirstFailureTime.Should().BeNull();
        subscription.LastFailureTime.Should().BeNull();
    }

    /// <summary>
    /// Tests that a webhook can be registered successfully.
    /// </summary>
    [Fact]
    public void Register_ValidSubscription_AddsToRegistry()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(Register_ValidSubscription_AddsToRegistry));

        // Arrange
        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created", "user.updated"],
            CurrentSecret = "secret123"
        };

        // Act
        _registry.Register(subscription);

        // Assert
        var allSubscriptions = _registry.GetAllSubscriptions();
        allSubscriptions.Should().HaveCount(1);
        allSubscriptions[0].Id.Should().Be(subscription.Id);
        allSubscriptions[0].CallbackUrl.Should().Be("https://example.com/webhook");
        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Webhook registered")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(Register_ValidSubscription_AddsToRegistry));
    }

    /// <summary>
    /// Tests that registering a null subscription throws ArgumentNullException.
    /// </summary>
    [Fact]
    public void Register_NullSubscription_ThrowsArgumentNullException()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(Register_NullSubscription_ThrowsArgumentNullException));

        // Arrange
        global::DotNetApiGateway.Integration.WebhookSubscription? subscription = null;

        // Act
        Action act = () => _registry.Register(subscription!);

        // Assert
        act.Should().Throw<ArgumentNullException>();

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(Register_NullSubscription_ThrowsArgumentNullException));
    }

    /// <summary>
    /// Tests that multiple subscriptions can be registered.
    /// </summary>
    [Fact]
    public void Register_MultipleSubscriptions_AllAdded()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(Register_MultipleSubscriptions_AllAdded));

        // Arrange
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example1.com/webhook",
            EventTypes = ["user.created"]
        };
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example2.com/webhook",
            EventTypes = ["user.updated"]
        };
        var subscription3 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example3.com/webhook",
            EventTypes = ["*"]
        };

        // Act
        _registry.Register(subscription1);
        _registry.Register(subscription2);
        _registry.Register(subscription3);

        // Assert
        var allSubscriptions = _registry.GetAllSubscriptions();
        allSubscriptions.Should().HaveCount(3);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(Register_MultipleSubscriptions_AllAdded));
    }

    /// <summary>
    /// Tests that duplicate registration is allowed (adds multiple subscriptions with same callback).
    /// </summary>
    [Fact]
    public void Register_DuplicateSubscription_Allowed()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(Register_DuplicateSubscription_Allowed));

        // Arrange
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created"]
        };
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.updated"]
        };

        // Act
        _registry.Register(subscription1);
        _registry.Register(subscription2);

        // Assert
        var allSubscriptions = _registry.GetAllSubscriptions();
        allSubscriptions.Should().HaveCount(2);
        allSubscriptions[0].Id.Should().NotBe(allSubscriptions[1].Id);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(Register_DuplicateSubscription_Allowed));
    }

    /// <summary>
    /// Tests that a webhook can be unregistered successfully.
    /// </summary>
    [Fact]
    public void Unregister_ExistingSubscription_RemovesFromRegistry()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(Unregister_ExistingSubscription_RemovesFromRegistry));

        // Arrange
        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created"]
        };
        _registry.Register(subscription);

        // Act
        _registry.Unregister(subscription.Id);

        // Assert
        var allSubscriptions = _registry.GetAllSubscriptions();
        allSubscriptions.Should().BeEmpty();
        _mockLogger.Verify(
            x => x.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, t) => v.ToString()!.Contains("Webhook unregistered")),
                null,
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(Unregister_ExistingSubscription_RemovesFromRegistry));
    }

    /// <summary>
    /// Tests that unregistering with an empty or whitespace subscriptionId does nothing.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Unregister_InvalidSubscriptionId_DoesNothing(string? subscriptionId)
    {
        _mockLogger.Object.LogWarning("Entering {TestMethod} with SubscriptionId={SubscriptionId}", nameof(Unregister_InvalidSubscriptionId_DoesNothing), subscriptionId);

        // Arrange
        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created"]
        };
        _registry.Register(subscription);

        // Act
        _registry.Unregister(subscriptionId!);

        // Assert
        var allSubscriptions = _registry.GetAllSubscriptions();
        allSubscriptions.Should().HaveCount(1);

        _mockLogger.Object.LogWarning("Exiting {TestMethod} with SubscriptionId={SubscriptionId}", nameof(Unregister_InvalidSubscriptionId_DoesNothing), subscriptionId);
    }

    /// <summary>
    /// Tests that unregistering with a null subscriptionId throws ArgumentNullException.
    /// </summary>
    [Fact]
    public void Unregister_NullSubscriptionId_ThrowsArgumentNullException()
    {
        // Act
        Action act = () => _registry.Unregister(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    /// <summary>
    /// Tests that unregistering a non-existent subscription does nothing.
    /// </summary>
    [Fact]
    public void Unregister_NonExistentSubscription_DoesNothing()
    {
        _mockLogger.Object.LogWarning("Entering {TestMethod} with SubscriptionId={SubscriptionId}", nameof(Unregister_NonExistentSubscription_DoesNothing), "non-existent-id");

        // Arrange
        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created"]
        };
        _registry.Register(subscription);

        // Act
        _registry.Unregister("non-existent-id");

        // Assert
        var allSubscriptions = _registry.GetAllSubscriptions();
        allSubscriptions.Should().HaveCount(1);

        _mockLogger.Object.LogWarning("Exiting {TestMethod} with SubscriptionId={SubscriptionId}", nameof(Unregister_NonExistentSubscription_DoesNothing), "non-existent-id");
    }

    /// <summary>
    /// Tests that GetSubscriptionsForEvent returns subscriptions matching specific event type.
    /// </summary>
    [Fact]
    public void GetSubscriptionsForEvent_SpecificEventType_ReturnsMatchingSubscriptions()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(GetSubscriptionsForEvent_SpecificEventType_ReturnsMatchingSubscriptions));

        // Arrange
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example1.com/webhook",
            EventTypes = ["user.created", "user.updated"]
        };
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example2.com/webhook",
            EventTypes = ["user.deleted"]
        };
        var subscription3 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example3.com/webhook",
            EventTypes = ["*"]
        };
        var subscription4 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example4.com/webhook",
            EventTypes = ["order.created", "order.updated"]
        };

        _registry.Register(subscription1);
        _registry.Register(subscription2);
        _registry.Register(subscription3);
        _registry.Register(subscription4);

        // Act
        var result = _registry.GetSubscriptionsForEvent("user.created");

        // Assert
        result.Should().HaveCount(2); // subscription1, subscription3 (wildcard)
        result.Should().Contain(subscription1);
        result.Should().Contain(subscription3);
        result.Should().NotContain(subscription2); // Doesn't match event type
        result.Should().NotContain(subscription4); // Doesn't match event type

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(GetSubscriptionsForEvent_SpecificEventType_ReturnsMatchingSubscriptions));
    }

    /// <summary>
    /// Tests that GetSubscriptionsForEvent returns subscriptions matching wildcard event type.
    /// </summary>
    [Fact]
    public void GetSubscriptionsForEvent_WildcardEventType_ReturnsAllActiveSubscriptions()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(GetSubscriptionsForEvent_WildcardEventType_ReturnsAllActiveSubscriptions));

        // Arrange
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example1.com/webhook",
            EventTypes = ["user.created"]
        };
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example2.com/webhook",
            EventTypes = ["order.created"]
        };
        var subscription3 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example3.com/webhook",
            EventTypes = ["*"]
        };

        _registry.Register(subscription1);
        _registry.Register(subscription2);
        _registry.Register(subscription3);

        // Act
        var result = _registry.GetSubscriptionsForEvent("user.created");

        // Assert
        result.Should().HaveCount(2); // subscription1 and subscription3 (wildcard), subscription2 doesn't match

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(GetSubscriptionsForEvent_WildcardEventType_ReturnsAllActiveSubscriptions));
    }

    /// <summary>
    /// Tests that GetSubscriptionsForEvent returns empty list for an empty or whitespace event type.
    /// </summary>
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void GetSubscriptionsForEvent_InvalidEventType_ReturnsEmptyList(string? eventType)
    {
        _mockLogger.Object.LogWarning("Entering {TestMethod} with EventType={EventType}", nameof(GetSubscriptionsForEvent_InvalidEventType_ReturnsEmptyList), eventType);

        // Arrange
        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created"]
        };
        _registry.Register(subscription);

        // Act
        var result = _registry.GetSubscriptionsForEvent(eventType!);

        // Assert
        result.Should().BeEmpty();

        _mockLogger.Object.LogWarning("Exiting {TestMethod} with EventType={EventType}", nameof(GetSubscriptionsForEvent_InvalidEventType_ReturnsEmptyList), eventType);
    }

    /// <summary>
    /// Tests that GetSubscriptionsForEvent throws ArgumentNullException for a null event type.
    /// </summary>
    [Fact]
    public void GetSubscriptionsForEvent_NullEventType_ThrowsArgumentNullException()
    {
        // Act
        Action act = () => _registry.GetSubscriptionsForEvent(null!);

        // Assert
        act.Should().Throw<ArgumentNullException>();
    }

    /// <summary>
    /// Tests that GetSubscriptionsForEvent returns empty list when no subscriptions exist.
    /// </summary>
    [Fact]
    public void GetSubscriptionsForEvent_NoSubscriptions_ReturnsEmptyList()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(GetSubscriptionsForEvent_NoSubscriptions_ReturnsEmptyList));

        // Act
        var result = _registry.GetSubscriptionsForEvent("user.created");

        // Assert
        result.Should().BeEmpty();

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(GetSubscriptionsForEvent_NoSubscriptions_ReturnsEmptyList));
    }

    /// <summary>
    /// Tests that GetAllSubscriptions returns all registered subscriptions.
    /// </summary>
    [Fact]
    public void GetAllSubscriptions_ReturnsAllSubscriptions()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(GetAllSubscriptions_ReturnsAllSubscriptions));

        // Arrange
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example1.com/webhook",
            EventTypes = ["user.created"]
        };
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example2.com/webhook",
            EventTypes = ["order.created"]
        };

        _registry.Register(subscription1);
        _registry.Register(subscription2);

        // Act
        var result = _registry.GetAllSubscriptions();

        // Assert
        result.Should().HaveCount(2);
        result.Should().Contain(subscription1);
        result.Should().Contain(subscription2);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(GetAllSubscriptions_ReturnsAllSubscriptions));
    }

    /// <summary>
    /// Tests that GetAllSubscriptions returns empty list when no subscriptions exist.
    /// </summary>
    [Fact]
    public void GetAllSubscriptions_NoSubscriptions_ReturnsEmptyList()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(GetAllSubscriptions_NoSubscriptions_ReturnsEmptyList));

        // Act
        var result = _registry.GetAllSubscriptions();

        // Assert
        result.Should().BeEmpty();

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(GetAllSubscriptions_NoSubscriptions_ReturnsEmptyList));
    }

    /// <summary>
    /// Tests that subscriptions maintain their state after multiple operations.
    /// </summary>
    [Fact]
    public void MultipleOperations_MaintainsCorrectState()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(MultipleOperations_MaintainsCorrectState));

        // Arrange
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example1.com/webhook",
            EventTypes = ["user.created"]
        };
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example2.com/webhook",
            EventTypes = ["user.updated"]
        };

        // Act & Assert - Chain multiple operations
        _registry.Register(subscription1);
        var all1 = _registry.GetAllSubscriptions();
        all1.Should().HaveCount(1);

        _registry.Register(subscription2);
        var all2 = _registry.GetAllSubscriptions();
        all2.Should().HaveCount(2);

        _registry.Unregister(subscription1.Id);
        var all3 = _registry.GetAllSubscriptions();
        all3.Should().HaveCount(1);
        all3[0].Id.Should().Be(subscription2.Id);

        var forEvent = _registry.GetSubscriptionsForEvent("user.updated");
        forEvent.Should().HaveCount(1);
        forEvent[0].Id.Should().Be(subscription2.Id);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(MultipleOperations_MaintainsCorrectState));
    }

    /// <summary>
    /// Tests that WebhookSubscription properties are preserved correctly.
    /// </summary>
    [Fact]
    public void WebhookSubscription_PropertiesPreserved()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(WebhookSubscription_PropertiesPreserved));

        // Arrange
        var retryPolicy = new global::DotNetApiGateway.Integration.WebhookRetryPolicy
        {
            MaxRetries = 5,
            InitialDelayMs = 2000,
            MaxDelayMs = 120000
        };

        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription
        {
            CallbackUrl = "https://example.com/webhook",
            EventTypes = ["user.created", "user.updated", "order.*"],
            CurrentSecret = "my-secret-key",
            Active = false,
            RetryPolicy = retryPolicy
        };

        // Act
        _registry.Register(subscription);

        // Assert
        var retrieved = _registry.GetAllSubscriptions()[0];
        retrieved.Id.Should().NotBeEmpty();
        retrieved.CallbackUrl.Should().Be("https://example.com/webhook");
        retrieved.EventTypes.Should().BeEquivalentTo(["user.created", "user.updated", "order.*"]);
        retrieved.CurrentSecret.Should().Be("my-secret-key");
        retrieved.Active.Should().BeFalse();
        retrieved.RetryPolicy.MaxRetries.Should().Be(5);
        retrieved.RetryPolicy.InitialDelayMs.Should().Be(2000);
        retrieved.RetryPolicy.MaxDelayMs.Should().Be(120000);
        retrieved.CreatedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromSeconds(1));

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(WebhookSubscription_PropertiesPreserved));
    }

    /// <summary>
    /// Tests that each subscription gets a unique ID on creation.
    /// </summary>
    [Fact]
    public void WebhookSubscription_UniqueIdsGenerated()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(WebhookSubscription_UniqueIdsGenerated));

        // Arrange & Act
        var subscription1 = new global::DotNetApiGateway.Integration.WebhookSubscription();
        var subscription2 = new global::DotNetApiGateway.Integration.WebhookSubscription();
        var subscription3 = new global::DotNetApiGateway.Integration.WebhookSubscription();

        // Assert
        subscription1.Id.Should().NotBe(subscription2.Id);
        subscription1.Id.Should().NotBe(subscription3.Id);
        subscription2.Id.Should().NotBe(subscription3.Id);

        Guid.Parse(subscription1.Id).Should().NotBe(Guid.Empty);
        Guid.Parse(subscription2.Id).Should().NotBe(Guid.Empty);
        Guid.Parse(subscription3.Id).Should().NotBe(Guid.Empty);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(WebhookSubscription_UniqueIdsGenerated));
    }

    /// <summary>
    /// Tests that default WebhookRetryPolicy values are correct.
    /// </summary>
    [Fact]
    public void WebhookRetryPolicy_DefaultValues()
    {
        _mockLogger.Object.LogInformation("Entering {TestMethod}", nameof(WebhookRetryPolicy_DefaultValues));

        // Arrange
        var subscription = new global::DotNetApiGateway.Integration.WebhookSubscription();

        // Act
        _registry.Register(subscription);

        // Assert
        var retrieved = _registry.GetAllSubscriptions()[0];
        retrieved.RetryPolicy.MaxRetries.Should().Be(3);
        retrieved.RetryPolicy.InitialDelayMs.Should().Be(1000);
        retrieved.RetryPolicy.MaxDelayMs.Should().Be(60000);

        _mockLogger.Object.LogInformation("Exiting {TestMethod}", nameof(WebhookRetryPolicy_DefaultValues));
    }
}
