#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetApiGateway.Configuration;
using DotNetApiGateway.Integration;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace DotNetApiGateway.Tests.Integration;

/// <summary>
/// Tests for <see cref="WebhookCallbackUrlValidator"/> SSRF rules. All URLs use IP literals
/// so that no DNS lookups are performed.
/// </summary>
public sealed class WebhookCallbackUrlValidatorTests
{
    /// <summary>
    /// Verifies that each built-in denied range rejects a callback URL with default options.
    /// </summary>
    [Theory]
    [InlineData("https://169.254.169.254/latest/meta-data/")]
    [InlineData("https://10.1.2.3/hook")]
    [InlineData("https://172.16.0.1/hook")]
    [InlineData("https://172.31.255.254/hook")]
    [InlineData("https://192.168.1.1/hook")]
    [InlineData("https://100.64.0.1/hook")]
    [InlineData("https://0.1.2.3/hook")]
    [InlineData("https://0.0.0.0/hook")]
    [InlineData("https://127.0.0.1/hook")]
    [InlineData("https://[fc00::1]/hook")]
    [InlineData("https://[fd12:3456::1]/hook")]
    [InlineData("https://[::]/hook")]
    [InlineData("https://[::1]/hook")]
    [InlineData("https://[fe80::1]/hook")]
    public async Task ValidateAsync_BuiltInDeniedRange_IsRejected(string callbackUrl)
    {
        // Arrange
        var validator = CreateValidator();

        // Act
        var result = await validator.ValidateAsync(callbackUrl);

        // Assert
        result.IsAllowed.Should().BeFalse();
        result.Error.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Verifies that an IPv4-mapped IPv6 address is checked against the IPv4 built-in ranges.
    /// </summary>
    [Fact]
    public async Task ValidateAsync_IPv4MappedPrivateAddress_IsRejected()
    {
        // Arrange
        var validator = CreateValidator();

        // Act
        var result = await validator.ValidateAsync("https://[::ffff:10.0.0.1]/hook");

        // Assert
        result.IsAllowed.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that a public IPv4 address is accepted with default options.
    /// </summary>
    [Fact]
    public async Task ValidateAsync_PublicAddress_IsAllowed()
    {
        // Arrange
        var validator = CreateValidator();

        // Act
        var result = await validator.ValidateAsync("https://93.184.216.34/hook");

        // Assert
        result.IsAllowed.Should().BeTrue();
        result.Error.Should().BeNull();
    }

    /// <summary>
    /// Verifies that an AllowCidrs entry permits a target inside a built-in denied range.
    /// </summary>
    [Fact]
    public async Task ValidateAsync_AllowCidrsOverridesBuiltInRange_IsAllowed()
    {
        // Arrange
        var validator = CreateValidator(options => options.AllowCidrs.Add("10.20.0.0/16"));

        // Act
        var allowed = await validator.ValidateAsync("https://10.20.1.5/hook");
        var stillDenied = await validator.ValidateAsync("https://10.30.0.1/hook");

        // Assert
        allowed.IsAllowed.Should().BeTrue();
        stillDenied.IsAllowed.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that an explicit DenyCidrs entry takes precedence over an overlapping AllowCidrs entry.
    /// </summary>
    [Fact]
    public async Task ValidateAsync_DenyCidrsBeatsAllowCidrs_IsRejected()
    {
        // Arrange
        var validator = CreateValidator(options =>
        {
            options.DenyCidrs.Add("93.184.216.0/24");
            options.AllowCidrs.Add("93.184.216.0/24");
        });

        // Act
        var result = await validator.ValidateAsync("https://93.184.216.34/hook");

        // Assert
        result.IsAllowed.Should().BeFalse();
    }

    /// <summary>
    /// Verifies that plain http is rejected by default and accepted when AllowHttp is set.
    /// </summary>
    [Fact]
    public async Task ValidateAsync_HttpScheme_RejectedUnlessAllowHttp()
    {
        // Arrange
        var defaultValidator = CreateValidator();
        var httpValidator = CreateValidator(options => options.AllowHttp = true);

        // Act
        var rejected = await defaultValidator.ValidateAsync("http://93.184.216.34/hook");
        var accepted = await httpValidator.ValidateAsync("http://93.184.216.34/hook");

        // Assert
        rejected.IsAllowed.Should().BeFalse();
        accepted.IsAllowed.Should().BeTrue();
    }

    /// <summary>
    /// Verifies that relative and malformed URIs are rejected without attempting resolution.
    /// </summary>
    [Theory]
    [InlineData("/webhooks/callback")]
    [InlineData("not a uri")]
    public async Task ValidateAsync_RelativeOrInvalidUri_IsRejected(string callbackUrl)
    {
        // Arrange
        var validator = CreateValidator();

        // Act
        var result = await validator.ValidateAsync(callbackUrl);

        // Assert
        result.IsAllowed.Should().BeFalse();
        result.Error.Should().NotBeNullOrEmpty();
    }

    private static WebhookCallbackUrlValidator CreateValidator(Action<WebhookSecurityOptions>? configure = null)
    {
        var options = new WebhookSecurityOptions();
        configure?.Invoke(options);
        return new WebhookCallbackUrlValidator(
            Options.Create(options),
            new Mock<ILogger<WebhookCallbackUrlValidator>>().Object);
    }
}
