using Microsoft.Extensions.DependencyInjection;

namespace XamlR.Server.Storage.MySQL;

/// <summary>Registration of <see cref="MySqlXamlStore"/> on the XamlR server builder.</summary>
public static class MySqlStorageExtensions
{
    /// <summary>Stores screens in MySQL / MariaDB (replaces any previously registered <see cref="IXamlStore"/>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">MySqlConnector connection string (the database is taken from it).</param>
    /// <param name="configure">Optional: table name, <see cref="Relational.DbXamlStoreOptions.AutoCreate"/>.</param>
    public static TBuilder AddMySqlStorage<TBuilder>(this TBuilder builder, string connectionString, Action<MySqlXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.AddMySqlStorage(_ => connectionString, configure);
    }

    /// <summary>Stores screens in MySQL / MariaDB, resolving the connection string from services (e.g. <c>IConfiguration</c>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">Returns the MySqlConnector connection string; called once, when the store is first resolved.</param>
    /// <param name="configure">Optional: table name, <see cref="Relational.DbXamlStoreOptions.AutoCreate"/>.</param>
    public static TBuilder AddMySqlStorage<TBuilder>(this TBuilder builder, Func<IServiceProvider, string> connectionString, Action<MySqlXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return builder.AddXamlStore(services =>
        {
            var options = new MySqlXamlStoreOptions { ConnectionString = connectionString(services) };
            configure?.Invoke(options);
            return new MySqlXamlStore(options, services.GetService<TimeProvider>());
        });
    }
}
