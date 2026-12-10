#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.Threading.RateLimiting;
using DotNetApiGateway.Constants;
using DotNetApiGateway.Models;
using DotNetApiGateway.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DotNetApiGateway.Middleware;

/// <summary>
/// Middleware for enforcing rate limiting policies on incoming requests using System.Threading.RateLimiting.
/// </summary>
public sealed class RateLimitingMiddleware
{
    private readonly RequestDelegate _next;
    private readonly ILogger<RateLimitingMiddleware> _logger;

    public RateLimitingMiddleware(RequestDelegate next, ILogger<RateLimitingMiddleware> logger)
    {
        System.ArgumentNullException.ThrowIfNull(next);
        System.ArgumentNullException.ThrowIfNull(logger);
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context, RoutingService routingService, RateLimitingService rateLimitingService)
    {
        System.ArgumentNullException.ThrowIfNull(context);
        System.ArgumentNullException.ThrowIfNull(routingService);
        System.ArgumentNullException.ThrowIfNull(rateLimitingService);

        _logger.LogDebug("Processing rate limiting for request {Path}", context.Request.Path);

        try
        {
            if (!context.Items.TryGetValue(GatewayConstants.GatewayRouteItemKey, out var routeObj) || routeObj is not GatewayRoute route)
            {
                _logger.LogDebug("Bypassing rate limiting: no route found for {Path}", context.Request.Path);
                await _next(context); // No route found, bypass rate limiting
                return;
            }

            if (route.RateLimitPolicy is null || !route.RateLimitPolicy.Enabled)
            {
                _logger.LogDebug("Bypassing rate limiting: policy not enabled for route {RouteId} and request {Path}",
                    route.Id, context.Request.Path);
                await _next(context); // Rate limiting not enabled for this route
                return;
            }

            var policy = route.RateLimitPolicy;
            var key = GenerateRateLimitKey(context, route, policy);

            if (string.IsNullOrWhiteSpace(key))
            {
                _logger.LogWarning("Could not generate rate limit key for route {RouteId} and request {Path}. Bypassing rate limit.",
                    route.Id, context.Request.Path);
                await _next(context);
                return;
            }

            if (policy.BypassForAuthenticatedUsers && context.User.Identity?.IsAuthenticated == true)
            {
                _logger.LogDebug("Bypassing rate limiting for authenticated client {ClientKey} on route {RouteId} and request {Path}",
                    key, route.Id, context.Request.Path);
                await _next(context); // Bypass for authenticated users
                return;
            }

            var isAllowed = await rateLimitingService.IsAllowedAsync(key, policy);

            if (!isAllowed)
            {
                var info = await rateLimitingService.GetRateLimitInfoAsync(key, policy);
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;

                // Standard headers (RFC 6585)
                context.Response.Headers["Retry-After"] = info.Reset.ToString();
                context.Response.Headers["RateLimit-Limit"] = info.Limit.ToString();
                context.Response.Headers["RateLimit-Remaining"] = info.Remaining.ToString();

                // Existing custom gateway headers (preserved for backward compatibility)
                context.Response.Headers[GatewayConstants.RateLimitHeader] = info.Limit.ToString();
                context.Response.Headers[GatewayConstants.RateLimitRemainingHeader] = info.Remaining.ToString();
                context.Response.Headers[GatewayConstants.RateLimitResetHeader] = info.Reset.ToString();

                await context.Response.WriteAsync("Too Many Requests");
                _logger.LogWarning("Rate limit exceeded for client {ClientKey} on route {RouteId} and request {Path}. Limit: {Limit}, Remaining: {Remaining}",
                    key, route.Id, context.Request.Path, info.Limit, info.Remaining);
                return;
            }

            // Set response headers for allowed requests
            var allowedInfo = await rateLimitingService.GetRateLimitInfoAsync(key, policy);

            // Standard headers. Retry-After is only meaningful on rejected responses, so it is omitted here.
            context.Response.Headers["RateLimit-Limit"] = allowedInfo.Limit.ToString();
            context.Response.Headers["RateLimit-Remaining"] = allowedInfo.Remaining.ToString();

            // Existing custom gateway headers (preserved for backward compatibility)
            context.Response.Headers[GatewayConstants.RateLimitHeader] = allowedInfo.Limit.ToString();
            context.Response.Headers[GatewayConstants.RateLimitRemainingHeader] = allowedInfo.Remaining.ToString();
            context.Response.Headers[GatewayConstants.RateLimitResetHeader] = allowedInfo.Reset.ToString();

            await _next(context);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "An error occurred while processing rate limiting for request {Path}", context.Request.Path);
            throw;
        }
    }

    private string GenerateRateLimitKey(HttpContext context, GatewayRoute route, RateLimitPolicy policy)
    {
        // Counters are scoped to the route so that routes with different policies never share a bucket.
        var clientIp = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var key = policy.KeyGenerator.ToLowerInvariant() switch
        {
            "clientip" => clientIp,
            "authenticateduser" => context.User.Identity?.Name ?? "anonymous",
            "routeid" => route.Id,
            var s when s.StartsWith("customheader:") => ResolveCustomHeaderKey(context, s.Substring(13), clientIp),
            _ => "global" // Default fallback key
        };

        return $"{route.Id}:{key}";
    }

    // A missing or empty header falls back to the client IP so that omitting the header cannot bypass limits.
    private string ResolveCustomHeaderKey(HttpContext context, string headerName, string clientIp)
    {
        var value = context.Request.Headers[headerName].ToString();
        return string.IsNullOrWhiteSpace(value) ? clientIp : value;
    }
}

/// <summary>
/// Extension method for adding rate limiting middleware to the pipeline.
/// </summary>
public static class RateLimitingMiddlewareExtensions
{
    public static IApplicationBuilder UseRateLimitingMiddleware(this IApplicationBuilder builder)
    {
        System.ArgumentNullException.ThrowIfNull(builder);
        return builder.UseMiddleware<RateLimitingMiddleware>();
    }
}
