using Microsoft.Extensions.DependencyInjection;

namespace XamlR.Server.Storage.MSSQL;

/// <summary>Registration of <see cref="SqlServerXamlStore"/> on the XamlR server builder.</summary>
public static class SqlServerStorageExtensions
{
    /// <summary>Stores screens in SQL Server / Azure SQL (replaces any previously registered <see cref="IXamlStore"/>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">SqlClient connection string.</param>
    /// <param name="configure">Optional: table name, schema, <see cref="Relational.DbXamlStoreOptions.AutoCreate"/>.</param>
    public static TBuilder AddSqlServerStorage<TBuilder>(this TBuilder builder, string connectionString, Action<SqlServerXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        return builder.AddSqlServerStorage(_ => connectionString, configure);
    }

    /// <summary>Stores screens in SQL Server / Azure SQL, resolving the connection string from services (e.g. <c>IConfiguration</c>).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">Returns the SqlClient connection string; called once, when the store is first resolved.</param>
    /// <param name="configure">Optional: table name, schema, <see cref="Relational.DbXamlStoreOptions.AutoCreate"/>.</param>
    public static TBuilder AddSqlServerStorage<TBuilder>(this TBuilder builder, Func<IServiceProvider, string> connectionString, Action<SqlServerXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        return builder.AddXamlStore(services =>
        {
            var options = new SqlServerXamlStoreOptions { ConnectionString = connectionString(services) };
            configure?.Invoke(options);
            return new SqlServerXamlStore(options, services.GetService<TimeProvider>());
        });
    }
}
