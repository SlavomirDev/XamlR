using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using StackExchange.Redis;

namespace XamlR.Server.Redis;

/// <summary>Options of <see cref="RedisSessionStore"/>.</summary>
public sealed class RedisSessionStoreOptions
{
    /// <summary>Prefix of every session key. Default <c>xamlr:session:</c>.</summary>
    public string KeyPrefix { get; set; } = "xamlr:session:";

    /// <summary>Redis database number; -1 (default) uses the connection's default database.</summary>
    public int Database { get; set; } = -1;
}

/// <summary>
/// Distributed <see cref="ISessionStore"/> on Redis. Each session is one string key holding a version line and
/// <see cref="SessionDataSerializer"/> JSON (<c>v{version}\n{json}</c>; a bare JSON value written by older versions reads as
/// version 0) with a TTL equal to the sliding session timeout. Saves that must not extend the expiry use <c>KEEPTTL</c> and
/// only update an existing key, so pushes never resurrect a session.
/// Register an <see cref="IConnectionMultiplexer"/> and call <c>.AddSessionStore&lt;RedisSessionStore&gt;()</c>,
/// or use <see cref="RedisXamlRBuilderExtensions.AddRedisSessionStore(XamlRBuilder, string, Action{RedisSessionStoreOptions})"/>.
/// </summary>
/// <remarks>
/// <para>
/// Optimistic concurrency: the store remembers the version each <see cref="SessionData"/> it loaded or saved had, and
/// <see cref="SaveAsync"/> writes with a Lua compare-and-set. When another node saved the session in between, nothing is
/// written and <see cref="SessionConcurrencyException"/> is thrown (XamlR answers <c>stale_rev</c> and the client reloads its
/// screen), so concurrent changes are never lost silently. A session deleted after it was loaded is not recreated.
/// </para>
/// <para>
/// Session-lifetime screen instances and the per-session lock are node-local, so conflicts are only detected, not avoided:
/// with several server nodes route all traffic of a session (HTTP as well as SignalR, which needs it anyway) to one node with
/// sticky sessions, and keep durable state in <see cref="ISessionState"/>.
/// </para>
/// </remarks>
public sealed class RedisSessionStore : ISessionStore
{
    /// <summary>
    /// KEYS[1] = session key; ARGV[1] = JSON; ARGV[2] = version the session had when loaded (-1 = not loaded through this store:
    /// write without a version check); ARGV[3] = TTL in milliseconds (0 = keep the current TTL, the key must exist).
    /// Returns {1, newVersion} when written, {0, 0} when the key is missing and is not (re)created, {-1, storedVersion} on conflict.
    /// </summary>
    private const string SaveScript = """
        local current = redis.call('GET', KEYS[1])
        local expected = tonumber(ARGV[2])
        local ttl = tonumber(ARGV[3])
        local version = 0
        if current then
          if string.sub(current, 1, 1) == 'v' then
            local nl = string.find(current, '\n', 1, true)
            if nl then version = tonumber(string.sub(current, 2, nl - 1)) or 0 end
          end
          if expected >= 0 and version ~= expected then
            return {-1, version}
          end
        elseif ttl <= 0 or expected >= 0 then
          return {0, 0}
        end
        local written = version + 1
        local value = 'v' .. string.format('%d', written) .. '\n' .. ARGV[1]
        if ttl > 0 then
          redis.call('SET', KEYS[1], value, 'PX', ttl)
        else
          redis.call('SET', KEYS[1], value, 'KEEPTTL')
        end
        return {1, written}
        """;

    private readonly IConnectionMultiplexer _redis;
    private readonly RedisSessionStoreOptions _options;
    private readonly ConditionalWeakTable<SessionData, VersionBox> _versions = new();

    /// <summary>Creates the store.</summary>
    /// <param name="redis">Redis connection.</param>
    /// <param name="options">Store options.</param>
    public RedisSessionStore(IConnectionMultiplexer redis, IOptions<RedisSessionStoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(redis);
        ArgumentNullException.ThrowIfNull(options);
        _redis = redis;
        _options = options.Value;
    }

    /// <inheritdoc />
    public async Task<SessionData?> LoadAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        var value = await Db.StringGetAsync(Key(sessionId)).WaitAsync(cancellationToken).ConfigureAwait(false);
        if (value.IsNullOrEmpty)
        {
            return null;
        }

        var (version, json) = ParseEnvelope(value.ToString());
        var session = SessionDataSerializer.Deserialize(json);
        _versions.AddOrUpdate(session, new VersionBox(version));
        return session;
    }

    /// <inheritdoc />
    /// <exception cref="SessionConcurrencyException">The session was saved by someone else after this instance loaded it.</exception>
    public async Task SaveAsync(SessionData session, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(session);
        var json = SessionDataSerializer.Serialize(session);
        var expected = _versions.TryGetValue(session, out var box) ? box.Value : -1;
        var ttl = expiry is { } value ? Math.Max(1, (long)value.TotalMilliseconds) : 0;
        var result = await Db.ScriptEvaluateAsync(SaveScript, [Key(session.Id)], [json, expected, ttl]).WaitAsync(cancellationToken).ConfigureAwait(false);
        var parts = (RedisResult[])result!;
        var outcome = (long)parts[0];
        var version = (long)parts[1];
        if (outcome < 0)
        {
            throw new SessionConcurrencyException(expected, version);
        }

        if (outcome > 0)
        {
            _versions.AddOrUpdate(session, new VersionBox(version));
        }
    }

    /// <inheritdoc />
    public Task RemoveAsync(string sessionId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sessionId);
        return Db.KeyDeleteAsync(Key(sessionId)).WaitAsync(cancellationToken);
    }

    /// <summary>Splits a stored value into its version and JSON; a bare JSON value (no <c>v{n}</c> line) is version 0.</summary>
    /// <param name="value">The stored string.</param>
    internal static (long Version, string Json) ParseEnvelope(string value)
    {
        if (value.Length > 1 && value[0] == 'v')
        {
            var newline = value.IndexOf('\n', StringComparison.Ordinal);
            if (newline > 1 && long.TryParse(value.AsSpan(1, newline - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var version))
            {
                return (version, value[(newline + 1)..]);
            }
        }

        return (0, value);
    }

    private IDatabase Db => _redis.GetDatabase(_options.Database);

    private RedisKey Key(string sessionId) => _options.KeyPrefix + sessionId;

    private sealed class VersionBox(long value)
    {
        public long Value { get; } = value;
    }
}

/// <summary>Registration helpers for <see cref="RedisSessionStore"/>.</summary>
public static class RedisXamlRBuilderExtensions
{
    /// <summary>
    /// Connects to Redis (StackExchange.Redis configuration string, e.g. <c>localhost:6379</c>) and replaces the
    /// session store with <see cref="RedisSessionStore"/>. The connection is created lazily on first use.
    /// </summary>
    /// <param name="builder">XamlR builder.</param>
    /// <param name="configuration">StackExchange.Redis configuration string.</param>
    /// <param name="configure">Optional store options.</param>
    public static XamlRBuilder AddRedisSessionStore(this XamlRBuilder builder, string configuration, Action<RedisSessionStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        builder.Services.TryAddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(configuration));
        return builder.AddRedisSessionStore(configure);
    }

    /// <summary>
    /// Replaces the session store with <see cref="RedisSessionStore"/> using an <see cref="IConnectionMultiplexer"/>
    /// already registered in DI.
    /// </summary>
    /// <param name="builder">XamlR builder.</param>
    /// <param name="configure">Optional store options.</param>
    public static XamlRBuilder AddRedisSessionStore(this XamlRBuilder builder, Action<RedisSessionStoreOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<RedisSessionStoreOptions>();
        if (configure is not null)
        {
            options.Configure(configure);
        }

        return builder.AddSessionStore<RedisSessionStore>();
    }
}
