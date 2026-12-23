using Microsoft.Extensions.DependencyInjection;

namespace XamlR.Server.Storage.PostgreSQL;

/// <summary>Registration of <see cref="PostgreSqlXamlStore"/> on the XamlR server builder.</summary>
public static class PostgreSqlStorageExtensions
{
    /// <summary>Stores screens in PostgreSQL (replaces any previously registered <see cref="IXamlStore"/>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">Npgsql connection string.</param>
    /// <param name="configure">Optional: table name, schema, <see cref="Relational.DbXamlStoreOptions.AutoCreate"/>.</param>
    public static TBuilder AddPostgreSqlStorage<TBuilder>(this TBuilder builder, string connectionString, Action<PostgreSqlXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.AddPostgreSqlStorage(_ => connectionString, configure);
    }

    /// <summary>Stores screens in PostgreSQL, resolving the connection string from services (e.g. <c>IConfiguration</c>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">Returns the Npgsql connection string; called once, when the store is first resolved.</param>
    /// <param name="configure">Optional: table name, schema, <see cref="Relational.DbXamlStoreOptions.AutoCreate"/>.</param>
    public static TBuilder AddPostgreSqlStorage<TBuilder>(this TBuilder builder, Func<IServiceProvider, string> connectionString, Action<PostgreSqlXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return builder.AddXamlStore(services =>
        {
            var options = new PostgreSqlXamlStoreOptions { ConnectionString = connectionString(services) };
            configure?.Invoke(options);
            return new PostgreSqlXamlStore(options, services.GetService<TimeProvider>());
        });
    }
}
