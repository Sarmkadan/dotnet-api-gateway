#nullable enable
// =============================================================================
// Author: Vladyslav Zaiets | https://sarmkadan.com
// CTO & Software Architect
// =============================================================================

namespace DotNetApiGateway.Configuration;

/// <summary>
/// Size bounds for the in-memory response cache
/// </summary>
public sealed class CacheServiceOptions
{
    public const string SectionName = "ResponseCache";

    /// <summary>
    /// Maximum number of cached entries. Must be at least 1. When an insert exceeds this,
    /// expired entries are removed first, then least-recently-accessed entries until the count is at most 90% of this value.
    /// </summary>
    public int MaxEntries { get; set; } = 10_000;

    /// <summary>
    /// Maximum combined size of cached entries in bytes (see <see cref="CacheEntry.GetSizeBytes"/>), or null for no byte limit.
    /// When set, must be positive. Eviction targets 90% of this value.
    /// </summary>
    public long? MaxTotalBytes { get; set; } = 256L * 1024 * 1024;
}
