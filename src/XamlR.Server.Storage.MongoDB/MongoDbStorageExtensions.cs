using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

namespace XamlR.Server.Storage.MongoDB;

/// <summary>Registers <see cref="MongoXamlStore"/> as the XamlR <see cref="IXamlStore"/>.</summary>
public static class MongoDbStorageExtensions
{
    /// <summary>
    /// Stores screens in MongoDB: a singleton <see cref="MongoXamlStore"/> with its own <see cref="MongoClient"/>,
    /// replacing any previous <see cref="IXamlStore"/>. Works on a standalone server (no replica set required).
    /// </summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="connectionString">MongoDB connection string.</param>
    /// <param name="databaseName">Database name.</param>
    /// <param name="configure">Adjusts <see cref="MongoXamlStoreOptions"/> (collection name).</param>
    public static TBuilder AddMongoDbStorage<TBuilder>(this TBuilder builder, string connectionString, string databaseName, Action<MongoXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(databaseName);
        var options = BuildOptions(configure);
        return builder.AddXamlStore(sp => MongoXamlStore.Create(connectionString, databaseName, options, sp.GetService<TimeProvider>()));
    }

    /// <summary>Stores screens in <paramref name="database"/> (the caller owns its client).</summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="database">Database holding the collection.</param>
    /// <param name="configure">Adjusts <see cref="MongoXamlStoreOptions"/> (collection name).</param>
    public static TBuilder AddMongoDbStorage<TBuilder>(this TBuilder builder, IMongoDatabase database, Action<MongoXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(database);
        return builder.AddMongoDbStorage(_ => database, configure);
    }

    /// <summary>
    /// Stores screens in the database returned by <paramref name="databaseFactory"/> (resolved once, e.g. from an
    /// <see cref="IMongoClient"/> registered in DI; the caller owns the client).
    /// </summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="databaseFactory">Returns the database.</param>
    /// <param name="configure">Adjusts <see cref="MongoXamlStoreOptions"/> (collection name).</param>
    public static TBuilder AddMongoDbStorage<TBuilder>(this TBuilder builder, Func<IServiceProvider, IMongoDatabase> databaseFactory, Action<MongoXamlStoreOptions>? configure = null)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(databaseFactory);
        var options = BuildOptions(configure);
        return builder.AddXamlStore(sp => new MongoXamlStore(databaseFactory(sp), options, sp.GetService<TimeProvider>()));
    }

    private static MongoXamlStoreOptions BuildOptions(Action<MongoXamlStoreOptions>? configure)
    {
        var options = new MongoXamlStoreOptions();
        configure?.Invoke(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.CollectionName, nameof(MongoXamlStoreOptions.CollectionName));
        return options;
    }
}
