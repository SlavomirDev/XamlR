using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using XamlR.Protocol.Authoring;
using XamlR.Protocol.Caching;

namespace XamlR.Server.Storage;

/// <summary>
/// Persistent storage of authoring XAML (ARCHITECTURE §11): one record per key, where the key is a screen id
/// (<see cref="ScreenIds"/>) or <see cref="ScreenIds.ResourcePackKey"/>. Saving creates or replaces the record (no history).
/// Implementations must be thread-safe and must honour <c>expectedETag</c> atomically.
/// </summary>
/// <remarks>
/// Providers: <c>XamlR.Server.Storage.PostgreSQL</c>, <c>.MSSQL</c>, <c>.MySQL</c>, <c>.MongoDB</c>, <c>.S3</c>;
/// built in: <see cref="InMemoryXamlStore"/>, <see cref="FileSystemXamlStore"/>. Contract tests in
/// <c>tests/XamlR.Server.Storage.Tests</c> (<c>XamlStoreContractTests</c>) define the exact behaviour.
/// </remarks>
public interface IXamlStore
{
    /// <summary>Returns the record, or <see langword="null"/> when the key does not exist.</summary>
    /// <param name="key">Screen id or <see cref="ScreenIds.ResourcePackKey"/>.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<XamlRecord?> GetAsync(string key, CancellationToken cancellationToken = default);

    /// <summary>Returns every record, ordered by key (ordinal).</summary>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<IReadOnlyList<XamlRecord>> ListAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates or replaces a record. <paramref name="expectedETag"/>: <see langword="null"/> = unconditional;
    /// <see cref="string.Empty"/> = create only; otherwise the current record must have exactly this ETag.
    /// </summary>
    /// <param name="key">Screen id or <see cref="ScreenIds.ResourcePackKey"/> (validated with <see cref="XamlStoreKeys.Validate"/>).</param>
    /// <param name="xaml">Authoring XAML (stored verbatim).</param>
    /// <param name="expectedETag">Concurrency condition.</param>
    /// <param name="updatedBy">User name for bookkeeping.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <returns>The stored record (with its new ETag and timestamp).</returns>
    /// <exception cref="XamlStoreConflictException">The condition in <paramref name="expectedETag"/> failed.</exception>
    Task<XamlRecord> SaveAsync(string key, string xaml, string? expectedETag, string? updatedBy, CancellationToken cancellationToken = default);

    /// <summary>Deletes a record. Returns <see langword="false"/> when it did not exist.</summary>
    /// <param name="key">Key.</param>
    /// <param name="expectedETag"><see langword="null"/> = unconditional; otherwise the current ETag must match.</param>
    /// <param name="cancellationToken">Cancellation.</param>
    /// <exception cref="XamlStoreConflictException">The record exists with a different ETag.</exception>
    Task<bool> DeleteAsync(string key, string? expectedETag, CancellationToken cancellationToken = default);
}

/// <summary>A stored authoring XAML document.</summary>
/// <param name="Key">Screen id or <see cref="ScreenIds.ResourcePackKey"/>.</param>
/// <param name="Xaml">Authoring XAML, verbatim.</param>
/// <param name="ETag">Concurrency token: <see cref="XamlStoreKeys.ComputeETag"/> of <paramref name="Xaml"/>.</param>
/// <param name="UpdatedAt">Last save time (UTC).</param>
/// <param name="UpdatedBy">Last editor, if known.</param>
public sealed record XamlRecord(string Key, string Xaml, string ETag, DateTimeOffset UpdatedAt, string? UpdatedBy);

/// <summary>Thrown when an <c>expectedETag</c> condition fails (HTTP 409 in the management API).</summary>
public sealed class XamlStoreConflictException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="key">Key that conflicted.</param>
    /// <param name="currentETag">ETag currently stored, or <see langword="null"/> when the record does not exist.</param>
    public XamlStoreConflictException(string key, string? currentETag)
        : base(currentETag is null ? $"'{key}' does not exist." : $"'{key}' was changed by someone else.")
    {
        Key = key;
        CurrentETag = currentETag;
    }

    /// <summary>The key.</summary>
    public string Key { get; }

    /// <summary>The ETag currently stored, or <see langword="null"/> when the record does not exist.</summary>
    public string? CurrentETag { get; }
}

/// <summary>Helpers shared by all <see cref="IXamlStore"/> implementations.</summary>
public static class XamlStoreKeys
{
    /// <summary>Maximum stored XAML length in characters (1 MiB).</summary>
    public const int MaxXamlLength = 1024 * 1024;

    /// <summary>Returns <see langword="true"/> when <paramref name="key"/> may be stored.</summary>
    /// <param name="key">Candidate key.</param>
    public static bool IsValid(string? key) => key == ScreenIds.ResourcePackKey || ScreenIds.IsValid(key);

    /// <summary>Throws <see cref="ArgumentException"/> for an invalid key or oversize XAML.</summary>
    /// <param name="key">Key.</param>
    /// <param name="xaml">XAML (optional).</param>
    public static void Validate(string key, string? xaml = null)
    {
        if (!IsValid(key))
        {
            throw new ArgumentException($"'{key}' is not a valid screen id or reserved key.", nameof(key));
        }

        if (xaml is not null && xaml.Length > MaxXamlLength)
        {
            throw new ArgumentException($"XAML is longer than {MaxXamlLength} characters.", nameof(xaml));
        }
    }

    /// <summary>The ETag of a XAML body: its content hash (<see cref="TemplateHash.ComputeContent"/>).</summary>
    /// <param name="xaml">XAML.</param>
    public static string ComputeETag(string xaml) => TemplateHash.ComputeContent(xaml);

    /// <summary>Checks an <c>expectedETag</c> condition against the current ETag (<see langword="null"/> = absent).</summary>
    /// <param name="key">Key (for the exception).</param>
    /// <param name="expectedETag">Condition.</param>
    /// <param name="currentETag">Current state.</param>
    /// <exception cref="XamlStoreConflictException">The condition fails.</exception>
    public static void CheckCondition(string key, string? expectedETag, string? currentETag)
    {
        if (expectedETag is null)
        {
            return;
        }

        if (expectedETag.Length == 0 ? currentETag is not null : !string.Equals(expectedETag, currentETag, StringComparison.Ordinal))
        {
            throw new XamlStoreConflictException(key, currentETag);
        }
    }
}

/// <summary>
/// Implemented by the XamlR server builder (<c>AddXamlR(...)</c>) so storage packages can add fluent
/// <c>.AddPostgreSqlStorage(...)</c>-style extensions without referencing the server package.
/// </summary>
public interface IXamlRServerBuilder
{
    /// <summary>The application's service collection.</summary>
    IServiceCollection Services { get; }
}

/// <summary>Registration helpers for <see cref="IXamlStore"/>.</summary>
public static class XamlStoreServiceCollectionExtensions
{
    /// <summary>Uses <typeparamref name="TStore"/> (singleton) as the XAML store, replacing any previous registration.</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <typeparam name="TStore">Store type.</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    public static TBuilder AddXamlStore<TBuilder, TStore>(this TBuilder builder)
        where TBuilder : IXamlRServerBuilder
        where TStore : class, IXamlStore
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.RemoveAll<IXamlStore>();
        builder.Services.AddSingleton<IXamlStore, TStore>();
        return builder;
    }

    /// <summary>Uses a store created by <paramref name="factory"/> (singleton), replacing any previous registration.</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="factory">Creates the store.</param>
    public static TBuilder AddXamlStore<TBuilder>(this TBuilder builder, Func<IServiceProvider, IXamlStore> factory)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(factory);
        builder.Services.RemoveAll<IXamlStore>();
        builder.Services.AddSingleton(factory);
        return builder;
    }

    /// <summary>Stores XAML as JSON files in <paramref name="directory"/> (<see cref="FileSystemXamlStore"/>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="directory">Directory (created when missing; relative paths are resolved against the current directory).</param>
    public static TBuilder AddFileSystemStorage<TBuilder>(this TBuilder builder, string directory)
        where TBuilder : IXamlRServerBuilder
        => builder.AddXamlStore(_ => new FileSystemXamlStore(directory));
}
