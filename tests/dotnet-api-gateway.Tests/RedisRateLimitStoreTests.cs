#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

using DotNetApiGateway.Repositories;
using FluentAssertions;

namespace DotNetApiGateway.Tests.Repositories;

/// <summary>
/// Unit tests for <see cref="RedisRateLimitStore.RedactConnectionString"/>, which keeps
/// Redis credentials out of the initialization log.
/// </summary>
public class RedisRateLimitStoreTests
{
    [Fact]
    public void RedactConnectionString_PasswordOnly_RedactsPasswordAndKeepsHost()
    {
        var result = RedisRateLimitStore.RedactConnectionString("localhost:6379,password=s3cret");

        result.Should().Be("localhost:6379,password=***");
        result.Should().NotContain("s3cret");
        result.Should().Contain("localhost:6379");
    }

    [Fact]
    public void RedactConnectionString_UserAndPasswordWithSsl_RedactsCredentialsAndKeepsOtherOptions()
    {
        var result = RedisRateLimitStore.RedactConnectionString("redis:6379,user=a,password=b,ssl=true");

        result.Should().Be("redis:6379,user=***,password=***,ssl=true");
        result.Should().NotContain("password=b");
        result.Should().Contain("redis:6379");
        result.Should().Contain("ssl=true");
    }

    [Fact]
    public void RedactConnectionString_KeysAreCaseInsensitive()
    {
        var result = RedisRateLimitStore.RedactConnectionString("redis:6379,Password=s3cret");

        result.Should().Be("redis:6379,Password=***");
    }

    [Fact]
    public void RedactConnectionString_NoCredentials_ReturnsInputUnchanged()
    {
        const string input = "redis-a:6379,redis-b:6380,connectTimeout=5000";

        RedisRateLimitStore.RedactConnectionString(input).Should().Be(input);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void RedactConnectionString_NullOrWhitespace_Throws(string? input)
    {
        var act = () => RedisRateLimitStore.RedactConnectionString(input!);

        act.Should().Throw<ArgumentException>();
    }
}
