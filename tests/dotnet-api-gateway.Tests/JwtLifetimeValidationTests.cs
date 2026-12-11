#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using DotNetApiGateway.Models;
using DotNetApiGateway.Services;
using FluentAssertions;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace DotNetApiGateway.Tests;

/// <summary>
/// Covers the lifetime (exp/nbf), signature-bypass, issuer/audience and claim-mapping
/// behaviour of <see cref="JwtValidationService"/> that the general JWT tests do not reach.
/// </summary>
public sealed class JwtLifetimeValidationTests
{
    private const string Secret = "lifetime-test-secret-key-that-is-at-least-32-bytes-long";
    private const string OtherSecret = "a-different-signing-key-also-at-least-thirty-two-bytes";
    private const string Issuer = "test-issuer";
    private const string Audience = "test-audience";

    private static string MintToken(
        DateTime notBefore,
        DateTime expires,
        string signingSecret = Secret,
        string issuer = Issuer,
        string audience = Audience,
        IEnumerable<Claim>? extraClaims = null)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(signingSecret)),
            SecurityAlgorithms.HmacSha256);

        var claims = new List<Claim> { new("sub", "user-1") };
        if (extraClaims is not null)
            claims.AddRange(extraClaims);

        var token = new JwtSecurityToken(
            issuer,
            audience,
            claims,
            notBefore: notBefore,
            expires: expires,
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    /// <summary>A token that is valid now: nbf one minute ago, exp one hour ahead.</summary>
    private static string ValidToken(IEnumerable<Claim>? extraClaims = null) =>
        MintToken(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1), extraClaims: extraClaims);

    private static AuthenticationPolicy Policy(
        int clockSkewSeconds = 0,
        bool validateExpiration = true,
        bool validateSignature = true,
        string? issuer = Issuer,
        string? audience = Audience) => new()
    {
        Enabled = true,
        Type = AuthenticationType.Bearer,
        JwtSecret = Secret,
        JwtIssuer = issuer,
        JwtAudience = audience,
        ValidateSignature = validateSignature,
        ValidateExpiration = validateExpiration,
        ClockSkewSeconds = clockSkewSeconds
    };

    [Fact]
    public async Task ValidateTokenAsync_ExpiredWithinClockSkew_IsAccepted()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddSeconds(-10));

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy(clockSkewSeconds: 30));

        // Assert
        identity.Subject.Should().Be("user-1");
    }

    [Fact]
    public async Task ValidateTokenAsync_ExpiredWithZeroClockSkew_IsRejected()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-20), DateTime.UtcNow.AddSeconds(-10));

        // Act
        var act = () => service.ValidateTokenAsync(token, Policy(clockSkewSeconds: 0));

        // Assert
        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task ValidateTokenAsync_NotBeforeHalfSecondAhead_IsAccepted()
    {
        // Arrange
        // nbf is serialized as whole seconds (floored), so the effective offset is at most 0.5 s.
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMilliseconds(500), DateTime.UtcNow.AddHours(1));

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy(clockSkewSeconds: 0));

        // Assert
        identity.Subject.Should().Be("user-1");
    }

    [Fact]
    public async Task ValidateTokenAsync_NotBeforeFiveSecondsAhead_IsRejectedEvenWithLargeClockSkew()
    {
        // Arrange
        // Documents the current asymmetry: ClockSkewSeconds applies to 'exp' only,
        // 'nbf' always gets the fixed 1 s tolerance.
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddSeconds(5), DateTime.UtcNow.AddHours(1));

        // Act
        var act = () => service.ValidateTokenAsync(token, Policy(clockSkewSeconds: 300));

        // Assert
        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task ValidateTokenAsync_ExpiredWithValidateExpirationDisabled_IsAccepted()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-1));

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy(validateExpiration: false));

        // Assert
        identity.Subject.Should().Be("user-1");
    }

    [Fact]
    public async Task ValidateTokenAsync_SignatureNotValidated_AcceptsTokenSignedWithDifferentKey()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1), signingSecret: OtherSecret);

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy(validateSignature: false));

        // Assert
        identity.Subject.Should().Be("user-1");
    }

    [Fact]
    public async Task ValidateTokenAsync_SignatureNotValidated_StillEnforcesIssuer()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1),
            signingSecret: OtherSecret, issuer: "wrong-issuer");

        // Act
        var act = () => service.ValidateTokenAsync(token, Policy(validateSignature: false));

        // Assert
        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task ValidateTokenAsync_SignatureNotValidated_StillEnforcesAudience()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1),
            signingSecret: OtherSecret, audience: "wrong-audience");

        // Act
        var act = () => service.ValidateTokenAsync(token, Policy(validateSignature: false));

        // Assert
        await act.Should().ThrowAsync<AuthenticationException>();
    }

    [Fact]
    public async Task ValidateTokenAsync_WrongIssuer_ThrowsAuthenticationException()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1), issuer: "wrong-issuer");

        // Act
        var act = () => service.ValidateTokenAsync(token, Policy());

        // Assert
        await act.Should().ThrowAsync<AuthenticationException>().WithMessage("*Token validation failed*");
    }

    [Fact]
    public async Task ValidateTokenAsync_SubClaim_IsUsedAsIdAndSubject()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = MintToken(DateTime.UtcNow.AddMinutes(-1), DateTime.UtcNow.AddHours(1),
            extraClaims: [new Claim(ClaimTypes.NameIdentifier, "nameid-ignored")]);

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy());

        // Assert
        identity.Id.Should().Be("user-1");
        identity.Subject.Should().Be("user-1");
    }

    [Fact]
    public async Task ValidateTokenAsync_ScopeClaim_IsSplitOnSpaces()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = ValidToken([new Claim("scope", "orders.read  orders.write profile")]);

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy());

        // Assert
        identity.Scopes.Should().BeEquivalentTo(["orders.read", "orders.write", "profile"], options => options.WithStrictOrdering());
    }

    [Fact]
    public async Task ValidateTokenAsync_MultipleRoleClaims_AreAllExtracted()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = ValidToken([new Claim("role", "admin"), new Claim("role", "auditor")]);

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy());

        // Assert
        identity.Roles.Should().BeEquivalentTo(["admin", "auditor"]);
    }

    [Fact]
    public async Task ValidateTokenAsync_CustomClaim_IsKeptInIdentityClaims()
    {
        // Arrange
        var service = new JwtValidationService();
        var token = ValidToken([new Claim("tenant_id", "acme")]);

        // Act
        var identity = await service.ValidateTokenAsync(token, Policy());

        // Assert
        identity.Claims.Should().ContainKey("tenant_id");
        identity.Claims["tenant_id"].Should().Be("acme");
    }
}
