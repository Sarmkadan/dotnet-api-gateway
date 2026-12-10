#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =====================================================================

namespace DotNetApiGateway.Integration;

using DotNetApiGateway.Models;
using DotNetApiGateway.Utilities;

/// <summary>
/// Registry for managing webhook subscriptions and event routing.
/// Maintains thread-safe collection of active webhooks and routes events to subscribers.
/// </summary>
public sealed class WebhookRegistry
{
    private readonly List<WebhookSubscription> _subscriptions = new();
    private readonly ReaderWriterLockSlim _lock = new();
    private readonly ILogger<WebhookRegistry> _logger;
    private readonly WebhookCallbackUrlValidator _urlValidator;
    private readonly IHttpClientFactory _httpClientFactory;

    /// <summary>
    /// Name of the <see cref="HttpClient"/> registered for webhook delivery.
    /// </summary>
    internal const string HttpClientName = "WebhookDelivery";

    /// <summary>
    /// Window within which consecutive failures must occur to auto-disable a subscription.
    /// </summary>
    private static readonly TimeSpan FailureWindow = TimeSpan.FromHours(1);

    /// <summary>
    /// Initializes a new instance of the <see cref="WebhookRegistry"/> class.
    /// </summary>
    /// <param name="logger">Logger used to record registration and delivery activity.</param>
    /// <param name="urlValidator">Validator used to re-check callback URLs against SSRF rules immediately before delivery.</param>
    /// <param name="httpClientFactory">Factory supplying the pooled <see cref="HttpClient"/> named <c>WebhookDelivery</c> for outgoing deliveries.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="logger"/>, <paramref name="urlValidator"/> or <paramref name="httpClientFactory"/> is null.</exception>
    public WebhookRegistry(ILogger<WebhookRegistry> logger, WebhookCallbackUrlValidator urlValidator, IHttpClientFactory httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(urlValidator);
        ArgumentNullException.ThrowIfNull(httpClientFactory);

        _logger = logger;
        _urlValidator = urlValidator;
        _httpClientFactory = httpClientFactory;
    }

    /// <summary>
    /// Register a new webhook subscription.
    /// </summary>
    /// <param name="subscription">The webhook subscription to register.</param>
    /// <exception cref="ArgumentNullException">Thrown if subscription is null.</exception>
    public void Register(WebhookSubscription subscription)
    {
        ArgumentNullException.ThrowIfNull(subscription);

        _lock.EnterWriteLock();
        try
        {
            _subscriptions.Add(subscription);
            _logger.LogInformation("Webhook registered: {SubscriptionId}", subscription.Id);
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Unregister a webhook subscription.
    /// </summary>
    /// <param name="subscriptionId">The ID of the subscription to unregister.</param>
    /// <exception cref="ArgumentNullException">Thrown if subscriptionId is null.</exception>
    public void Unregister(string subscriptionId)
    {
        ArgumentNullException.ThrowIfNull(subscriptionId);

        _lock.EnterWriteLock();
        try
        {
            var subscription = _subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
            if (subscription is not null)
            {
                _subscriptions.Remove(subscription);
                _logger.LogInformation("Webhook unregistered: {SubscriptionId}", subscriptionId);
            }
        }
        finally
        {
            _lock.ExitWriteLock();
        }
    }

    /// <summary>
    /// Get all active webhook subscriptions for a specific event type.
    /// </summary>
    /// <param name="eventType">The event type to filter subscriptions by.</param>
    /// <returns>List of matching webhook subscriptions.</returns>
    /// <exception cref="ArgumentNullException">Thrown if eventType is null.</exception>
    public List<WebhookSubscription> GetSubscriptionsForEvent(string eventType)
    {
        ArgumentNullException.ThrowIfNull(eventType);

        _lock.EnterReadLock();
        try
        {
            return _subscriptions
                .Where(s => s.Active && (s.EventTypes.Contains("*") || s.EventTypes.Contains(eventType)))
                .ToList();
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Get all registered subscriptions.
    /// </summary>
    /// <returns>List of all registered webhook subscriptions.</returns>
    public List<WebhookSubscription> GetAllSubscriptions()
    {
        _lock.EnterReadLock();
        try
        {
            return new List<WebhookSubscription>(_subscriptions);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Get a webhook subscription by its ID.
    /// </summary>
    /// <param name="subscriptionId">The ID of the subscription to retrieve.</param>
    /// <returns>The webhook subscription if found, otherwise null.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="subscriptionId"/> is null.</exception>
    public WebhookSubscription? GetSubscription(string subscriptionId)
    {
        ArgumentNullException.ThrowIfNull(subscriptionId);

        _lock.EnterReadLock();
        try
        {
            return _subscriptions.FirstOrDefault(s => s.Id == subscriptionId);
        }
        finally
        {
            _lock.ExitReadLock();
        }
    }

    /// <summary>
    /// Publish event to all subscribed webhooks.
    /// Executes asynchronously without blocking the caller.
    /// </summary>
    /// <param name="webhookEvent">The webhook event to publish.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    /// <exception cref="ArgumentNullException">Thrown if webhookEvent is null.</exception>
    public async Task PublishEventAsync(WebhookEvent webhookEvent)
    {
        ArgumentNullException.ThrowIfNull(webhookEvent);

        var subscriptions = GetSubscriptionsForEvent(webhookEvent.EventType);

        if (subscriptions.Count == 0)
        {
            _logger.LogDebug("No subscriptions found for event type: {EventType}", webhookEvent.EventType);
            return;
        }

        _logger.LogInformation("Publishing event {EventType} to {SubscriptionCount} subscribers", webhookEvent.EventType, subscriptions.Count);

        var tasks = subscriptions.Select(s => DeliverWebhookAsync(s, webhookEvent));
        await Task.WhenAll(tasks);
    }

    /// <summary>
    /// Deliver webhook event to a specific subscription with retry logic.
    /// Implements dead-letter queue and automatic subscription disabling after consecutive failures.
    /// <para>
    /// Note: Ordering of delivery attempts per subscription is not guaranteed, as multiple events
    /// may be processed concurrently. If strict ordering is required, external sequencing mechanisms
    /// should be implemented.
    /// </para>
    /// </summary>
    /// <param name="subscription">The webhook subscription to deliver to.</param>
    /// <param name="webhookEvent">The webhook event to deliver.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="subscription"/> or <paramref name="webhookEvent"/> is null.</exception>
    private async Task DeliverWebhookAsync(WebhookSubscription subscription, WebhookEvent webhookEvent)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentNullException.ThrowIfNull(webhookEvent);

        bool deliverySucceeded = false;
        WebhookDeliveryAttempt? lastAttempt = null;

        for (int attempt = 0; attempt <= subscription.RetryPolicy.MaxRetries; attempt++)
        {
            var attemptStart = DateTime.UtcNow;
            try
            {
                // Re-validate the callback URL immediately before every delivery attempt.
                // The URL was already validated at registration time, but DNS records can
                // change between registration and delivery (or between retries), so a
                // stale check here would leave the gateway open to DNS rebinding SSRF.
                var validation = await _urlValidator.ValidateAsync(subscription.CallbackUrl).ConfigureAwait(false);
                if (!validation.IsAllowed)
                {
                    _logger.LogError(
                        "Webhook delivery blocked for {SubscriptionId}: {Reason}", subscription.Id, validation.Error);

                    // Record the blocking attempt
                    lastAttempt = new WebhookDeliveryAttempt
                    {
                        AttemptNumber = attempt + 1,
                        Timestamp = attemptStart,
                        Error = validation.Error,
                        ResponseTimeMs = (long)(DateTime.UtcNow - attemptStart).TotalMilliseconds
                    };
                    break; // Don't retry on URL validation failures
                }

                var client = _httpClientFactory.CreateClient(HttpClientName);

                var json = System.Text.Json.JsonSerializer.Serialize(webhookEvent);

                // Sign the exact JSON body being sent so tampering with any field, including
                // the event data, invalidates the signature.
                var signature = GenerateWebhookSignature(subscription, webhookEvent.SignedAt, json);
                var content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");

                if (!string.IsNullOrEmpty(signature))
                {
                    content.Headers.Add("X-Signature", signature);
                }

                using var response = await client.PostAsync(subscription.CallbackUrl, content);

                var responseTimeMs = (long)(DateTime.UtcNow - attemptStart).TotalMilliseconds;

                if (response.IsSuccessStatusCode)
                {
                    _logger.LogInformation("Webhook delivered successfully: {SubscriptionId}", subscription.Id);
                    deliverySucceeded = true;
                    break;
                }
                else
                {
                    _logger.LogWarning("Webhook delivery failed with status {StatusCode}: {SubscriptionId}", response.StatusCode, subscription.Id);

                    // Record the failed attempt
                    lastAttempt = new WebhookDeliveryAttempt
                    {
                        AttemptNumber = attempt + 1,
                        Timestamp = attemptStart,
                        StatusCode = (int)response.StatusCode,
                        ResponseTimeMs = responseTimeMs
                    };
                }
            }
            catch (Exception ex)
            {
                var responseTimeMs = (long)(DateTime.UtcNow - attemptStart).TotalMilliseconds;
                _logger.LogError(ex, "Webhook delivery exception (attempt {Attempt}): {SubscriptionId}", attempt + 1, subscription.Id);

                // Record the exception attempt
                lastAttempt = new WebhookDeliveryAttempt
                {
                    AttemptNumber = attempt + 1,
                    Timestamp = attemptStart,
                    Error = ex.Message,
                    ResponseTimeMs = responseTimeMs
                };
            }

            // Delay before retry (exponential backoff) - but not after the last attempt
            if (attempt < subscription.RetryPolicy.MaxRetries)
            {
                // Computed in double so large attempt counts saturate at MaxDelayMs instead of overflowing int.
                var delay = (int)Math.Min(
                    subscription.RetryPolicy.InitialDelayMs * Math.Pow(2, attempt),
                    subscription.RetryPolicy.MaxDelayMs
                );
                await Task.Delay(delay);
            }
        }

        // If delivery failed after all retries, add to dead-letter and track failures
        if (!deliverySucceeded && lastAttempt != null)
        {
            var now = DateTime.UtcNow;
            int deadLetterCount;
            int consecutiveFailures;
            bool autoDisable;

            // Dead-letter and failure counters are shared by concurrent deliveries to the same subscription.
            lock (subscription.DeadLetterAttempts)
            {
                subscription.DeadLetterAttempts.Add(lastAttempt);

                // Limit dead-letter queue size to prevent unbounded growth
                if (subscription.DeadLetterAttempts.Count > 1000)
                {
                    subscription.DeadLetterAttempts.RemoveRange(0, subscription.DeadLetterAttempts.Count - 1000);
                }

                deadLetterCount = subscription.DeadLetterAttempts.Count;

                // A streak starts at the first failure and ends once a failure lands outside the window
                // measured from the streak's first failure; that failure starts a new streak.
                var streakStart = subscription.FirstFailureTime;
                if (streakStart is null || now - streakStart.Value >= FailureWindow)
                {
                    streakStart = now;
                    subscription.FirstFailureTime = now;
                    subscription.ConsecutiveFailures = 0;
                }

                subscription.ConsecutiveFailures++;
                subscription.LastFailureTime = now;

                consecutiveFailures = subscription.ConsecutiveFailures;

                // Disable only after 5 consecutive failures, with the 5th landing within 1 hour of the streak's first failure.
                autoDisable = consecutiveFailures >= 5 && now - streakStart.Value < FailureWindow;
                if (autoDisable)
                {
                    subscription.Active = false;
                }
            }

            _logger.LogError("Webhook delivery failed after {MaxRetries} retries: {SubscriptionId}. Dead-letter count: {DeadLetterCount}",
                subscription.RetryPolicy.MaxRetries, subscription.Id, deadLetterCount);

            if (autoDisable)
            {
                _logger.LogWarning("Webhook subscription auto-disabled due to {ConsecutiveFailures} consecutive failures: {SubscriptionId}",
                    consecutiveFailures, subscription.Id);
            }
        }
        else if (deliverySucceeded)
        {
            // Reset failure tracking on success
            lock (subscription.DeadLetterAttempts)
            {
                subscription.ConsecutiveFailures = 0;
                subscription.LastFailureTime = null;
                subscription.FirstFailureTime = null;
            }
        }
    }

    /// <summary>
    /// Generate the HMAC-SHA256 signature header value for a webhook delivery, per the scheme
    /// documented in docs/WebhookSignatureVerification.md: HMAC-SHA256("{timestamp}.{jsonPayload}", secret).
    /// During secret rotation (within 24 hours of <see cref="WebhookSubscription.SecretRotationAt"/>),
    /// signs with both the current and previous secret to allow receivers a grace period to update.
    /// </summary>
    /// <param name="subscription">The webhook subscription whose secret signs the payload.</param>
    /// <param name="signedAt">Unix timestamp in seconds included in the signature to prevent replay.</param>
    /// <param name="jsonPayload">The exact serialized JSON body being delivered.</param>
    /// <returns>The <c>X-Signature</c> header value, or an empty string if no secret is configured.</returns>
    /// <exception cref="ArgumentException">Thrown if <paramref name="jsonPayload"/> is null or empty.</exception>
    private string GenerateWebhookSignature(WebhookSubscription subscription, long signedAt, string jsonPayload)
    {
        ArgumentNullException.ThrowIfNull(subscription);
        ArgumentException.ThrowIfNullOrEmpty(jsonPayload);

        var currentSecret = subscription.CurrentSecret;

        if (string.IsNullOrWhiteSpace(currentSecret))
        {
            _logger.LogWarning("No secret available for subscription {SubscriptionId}", subscription.Id);
            return string.Empty;
        }

        var message = $"{signedAt}.{jsonPayload}";
        var currentSignature = CryptoUtility.GenerateHmacSha256(message, currentSecret);

        // During rotation rollover (within 24 hours of SecretRotationAt), also sign with previous secret
        var previousSecret = subscription.PreviousSecret;
        var rotationAt = subscription.SecretRotationAt;
        var isRotationActive = rotationAt.HasValue &&
                               !string.IsNullOrWhiteSpace(previousSecret) &&
                               DateTime.UtcNow - rotationAt.Value < TimeSpan.FromHours(24);

        if (isRotationActive)
        {
            var previousSignature = CryptoUtility.GenerateHmacSha256(message, previousSecret!);
            return $"t={signedAt},v1={currentSignature},v0={previousSignature}";
        }

        return $"t={signedAt},v1={currentSignature}";
    }
}

/// <summary>
/// Represents a webhook subscription with event type filters and retry policy.
/// </summary>
public sealed class WebhookSubscription
{
    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string CallbackUrl { get; set; } = string.Empty;
    public string[] EventTypes { get; set; } = [];
    public string CurrentSecret { get; set; } = string.Empty;
    public string? PreviousSecret { get; set; }
    public DateTime? SecretRotationAt { get; set; }
    public bool Active { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public WebhookRetryPolicy RetryPolicy { get; set; } = new();

    // New properties for dead-letter and failure tracking
    /// <summary>
    /// Gets the dead-letter queue of failed delivery attempts for this subscription.
    /// </summary>
    public List<WebhookDeliveryAttempt> DeadLetterAttempts { get; } = new();

    /// <summary>
    /// Gets or sets the number of consecutive delivery failures for this subscription.
    /// </summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary>
    /// Gets or sets the timestamp of the last delivery failure for this subscription.
    /// </summary>
    public DateTime? LastFailureTime { get; set; }

    /// <summary>
    /// Gets or sets the UTC time of the first failure in the current failure streak, or null when no streak is active.
    /// A streak is reset when a failure occurs one hour or more after this time.
    /// </summary>
    public DateTime? FirstFailureTime { get; set; }
}

/// <summary>
/// Retry policy configuration for webhook delivery.
/// </summary>
public sealed class WebhookRetryPolicy
{
    public int MaxRetries { get; set; } = 3;
    public int InitialDelayMs { get; set; } = 1000;
    public int MaxDelayMs { get; set; } = 60000;
}

/// <summary>
/// Webhook event payload sent to subscribers.
/// </summary>
public sealed class WebhookEvent
{
    public string EventType { get; set; } = string.Empty;
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public object? Data { get; set; }
    public long SignedAt { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

