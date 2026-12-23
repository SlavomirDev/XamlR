using MongoDB.Bson;
using MongoDB.Driver;
using XamlR.Server.Storage.MongoDB;
using XamlR.Server.Storage.Tests;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.NoSql.Tests;

/// <summary>Contract and provider tests for <see cref="MongoXamlStore"/> against a real MongoDB (<c>XAMLR_TEST_MONGO</c>).</summary>
public sealed class MongoXamlStoreTests(ITestOutputHelper output) : XamlStoreContractTests(output), IAsyncLifetime
{
    private readonly List<string> _collections = [];

    /// <inheritdoc />
    protected override string UnavailableReason => $"{TestBackends.MongoVariable} is not set";

    /// <inheritdoc />
    protected override Task<IXamlStore?> CreateStoreAsync() => Task.FromResult<IXamlStore?>(CreateMongoStore());

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        if (TestBackends.MongoDatabase is { } database)
        {
            foreach (var name in _collections)
            {
                await database.DropCollectionAsync(name);
            }
        }
    }

    [Fact]
    public async Task Documents_have_the_documented_schema()
    {
        if (CreateMongoStore() is not { } store || TestBackends.MongoDatabase is not { } database)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var saved = await store.SaveAsync("settings/profile", Xaml1, null, "Zoë 👩‍💻");
        var raw = await database.GetCollection<BsonDocument>(store.CollectionName).Find(new BsonDocument("_id", "settings/profile")).SingleAsync();
        Assert.Equal(new[] { "_id", "xaml", "etag", "updatedAt", "updatedBy" }, raw.Names);
        Assert.Equal(Xaml1, raw["xaml"].AsString);
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml1), raw["etag"].AsString);
        Assert.Equal(BsonType.DateTime, raw["updatedAt"].BsonType);
        Assert.Equal(saved.UpdatedAt, new DateTimeOffset(raw["updatedAt"].ToUniversalTime()));
        Assert.Equal("Zoë 👩‍💻", raw["updatedBy"].AsString);

        await store.SaveAsync("settings/profile", Xaml2, saved.ETag, null);
        raw = await database.GetCollection<BsonDocument>(store.CollectionName).Find(new BsonDocument("_id", "settings/profile")).SingleAsync();
        Assert.False(raw.Contains("updatedBy"));
    }

    [Fact]
    public async Task Saved_record_equals_the_record_read_back()
    {
        if (CreateMongoStore() is not { } store)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var saved = await store.SaveAsync("home", Xaml1, null, "Jürgen O'Brien");
        Assert.Equal(saved, await store.GetAsync("home"));
        Assert.Equal(saved, Assert.Single(await store.ListAsync()));
    }

    [Fact]
    public async Task Documents_without_etag_field_written_by_other_tools_are_supported()
    {
        if (CreateMongoStore() is not { } store || TestBackends.MongoDatabase is not { } database)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        await database.GetCollection<BsonDocument>(store.CollectionName).InsertOneAsync(new BsonDocument { { "_id", "imported" }, { "xaml", Xaml1 } });
        var loaded = await store.GetAsync("imported");
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml1), loaded!.ETag);
        Assert.Null(loaded.UpdatedBy);

        await Assert.ThrowsAsync<XamlStoreConflictException>(() => store.SaveAsync("imported", Xaml2, XamlStoreKeys.ComputeETag(Xaml2), null));
        var saved = await store.SaveAsync("imported", Xaml2, loaded.ETag, "bob");
        Assert.Equal(Xaml2, (await store.GetAsync("imported"))!.Xaml);
        Assert.True(await store.DeleteAsync("imported", saved.ETag));
    }

    [Fact]
    public async Task Invalid_documents_in_the_collection_are_ignored_by_list()
    {
        if (CreateMongoStore() is not { } store || TestBackends.MongoDatabase is not { } database)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var collection = database.GetCollection<BsonDocument>(store.CollectionName);
        await collection.InsertOneAsync(new BsonDocument { { "_id", "Not A Key" }, { "xaml", Xaml1 } });
        await collection.InsertOneAsync(new BsonDocument { { "_id", 42 }, { "xaml", Xaml1 } });
        await store.SaveAsync("home", Xaml1, null, null);
        Assert.Equal("home", Assert.Single(await store.ListAsync()).Key);
    }

    [Fact]
    public async Task Concurrent_create_only_saves_let_exactly_one_win()
    {
        if (CreateMongoStore() is not { } store)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Succeeds(() => store.SaveAsync("new", Xaml2.Replace("v2", "n" + i), string.Empty, null))));
        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public async Task Concurrent_conditional_deletes_let_exactly_one_win()
    {
        if (CreateMongoStore() is not { } store)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var saved = await store.SaveAsync("gone", Xaml1, null, null);
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(async _ => await store.DeleteAsync("gone", saved.ETag)));
        Assert.Equal(1, results.Count(r => r));
        Assert.Null(await store.GetAsync("gone"));
    }

    [Fact]
    public async Task Stores_with_different_collections_are_isolated()
    {
        if (CreateMongoStore() is not { } first || CreateMongoStore() is not { } second)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        await first.SaveAsync("home", Xaml1, null, null);
        Assert.Null(await second.GetAsync("home"));
        Assert.Empty(await second.ListAsync());
    }

    private MongoXamlStore? CreateMongoStore()
    {
        if (TestBackends.MongoDatabase is not { } database)
        {
            return null;
        }

        var name = "xaml_" + Guid.NewGuid().ToString("N");
        _collections.Add(name);
        return new MongoXamlStore(database, new MongoXamlStoreOptions { CollectionName = name });
    }

    private static async Task<bool> Succeeds(Func<Task> action)
    {
        try
        {
            await action();
            return true;
        }
        catch (XamlStoreConflictException)
        {
            return false;
        }
    }
}
