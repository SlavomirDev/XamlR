using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;
using XamlR.Server.Storage.MongoDB;
using XamlR.Server.Storage.S3;

namespace XamlR.Server.Storage.NoSql.Tests;

/// <summary>DI registration of the MongoDB and S3 providers (no backend needed: clients connect lazily).</summary>
public sealed class RegistrationTests
{
    [Fact]
    public void AddMongoDbStorage_with_connection_string_replaces_the_store()
    {
        var builder = new TestServerBuilder();
        builder.Services.AddSingleton<IXamlStore, InMemoryXamlStore>();
        Assert.Same(builder, builder.AddMongoDbStorage("mongodb://localhost:1", "app", o => o.CollectionName = "screens"));

        using var services = builder.Services.BuildServiceProvider();
        var store = Assert.IsType<MongoXamlStore>(services.GetRequiredService<IXamlStore>());
        Assert.Equal("screens", store.CollectionName);
        Assert.Equal("app", store.DatabaseName);
        Assert.Same(store, services.GetRequiredService<IXamlStore>());
        Assert.Single(builder.Services, d => d.ServiceType == typeof(IXamlStore));
    }

    [Fact]
    public void AddMongoDbStorage_with_database_uses_the_default_collection()
    {
        using var client = new MongoClient("mongodb://localhost:1");
        var builder = new TestServerBuilder().AddMongoDbStorage(client.GetDatabase("app"));

        using var services = builder.Services.BuildServiceProvider();
        var store = Assert.IsType<MongoXamlStore>(services.GetRequiredService<IXamlStore>());
        Assert.Equal(MongoXamlStoreOptions.DefaultCollectionName, store.CollectionName);
        Assert.Equal("xamlr_xaml", store.CollectionName);
    }

    [Fact]
    public void AddMongoDbStorage_with_factory_resolves_the_database_from_services()
    {
        using var client = new MongoClient("mongodb://localhost:1");
        var builder = new TestServerBuilder();
        builder.Services.AddSingleton<IMongoClient>(client);
        builder.AddMongoDbStorage(sp => sp.GetRequiredService<IMongoClient>().GetDatabase("from-di"));

        using var services = builder.Services.BuildServiceProvider();
        Assert.Equal("from-di", Assert.IsType<MongoXamlStore>(services.GetRequiredService<IXamlStore>()).DatabaseName);
    }

    [Fact]
    public void AddMongoDbStorage_rejects_missing_arguments()
    {
        var builder = new TestServerBuilder();
        Assert.ThrowsAny<ArgumentException>(() => builder.AddMongoDbStorage("", "app"));
        Assert.ThrowsAny<ArgumentException>(() => builder.AddMongoDbStorage("mongodb://localhost:1", " "));
        Assert.ThrowsAny<ArgumentException>(() => builder.AddMongoDbStorage("mongodb://localhost:1", "app", o => o.CollectionName = ""));
    }

    [Fact]
    public void AddS3Storage_builds_a_client_from_options()
    {
        var builder = new TestServerBuilder();
        builder.Services.AddSingleton<IXamlStore, InMemoryXamlStore>();
        builder.AddS3Storage(o =>
        {
            o.BucketName = "screens";
            o.ServiceUrl = "http://localhost:1";
            o.AccessKey = "key";
            o.SecretKey = "secret";
        });

        using var services = builder.Services.BuildServiceProvider();
        var store = Assert.IsType<S3XamlStore>(services.GetRequiredService<IXamlStore>());
        Assert.Equal("screens", store.BucketName);
        Assert.Equal(S3XamlStoreOptions.DefaultPrefix, store.Prefix);
        Assert.Equal("xamlr/home.xaml", store.GetObjectKey("home"));
        Assert.Single(builder.Services, d => d.ServiceType == typeof(IXamlStore));
    }

    [Fact]
    public void AddS3Storage_with_client_factory_uses_that_client_and_does_not_dispose_it()
    {
        var client = FakeS3.Create(out var fake);
        var builder = new TestServerBuilder();
        builder.Services.AddSingleton(client);
        builder.AddS3Storage(sp => sp.GetRequiredService<IAmazonS3>(), o => { o.BucketName = "b"; o.Prefix = "app/"; });

        var services = builder.Services.BuildServiceProvider();
        var store = Assert.IsType<S3XamlStore>(services.GetRequiredService<IXamlStore>());
        Assert.Equal("app/settings/profile.xaml", store.GetObjectKey("settings/profile"));
        store.Dispose();
        Assert.False(fake.Disposed);
    }

    [Fact]
    public void Options_are_copied_at_registration()
    {
        S3XamlStoreOptions? captured = null;
        var builder = new TestServerBuilder().AddS3Storage(FakeS3Factory, o => { o.BucketName = "first"; captured = o; });
        captured!.BucketName = "changed";

        using var services = builder.Services.BuildServiceProvider();
        Assert.Equal("first", Assert.IsType<S3XamlStore>(services.GetRequiredService<IXamlStore>()).BucketName);
    }

    [Fact]
    public void AddS3Storage_validates_options()
    {
        var builder = new TestServerBuilder();
        Assert.Throws<ArgumentException>(() => builder.AddS3Storage(_ => { }));
        Assert.Throws<ArgumentException>(() => builder.AddS3Storage(o => { o.BucketName = "b"; o.ListPageSize = 0; }));
        Assert.Throws<ArgumentException>(() => builder.AddS3Storage(o => { o.BucketName = "b"; o.ListPageSize = 1001; }));
        Assert.Throws<ArgumentException>(() => builder.AddS3Storage(o => { o.BucketName = "b"; o.MaxConcurrentReads = 0; }));
        Assert.Throws<ArgumentException>(() => builder.AddS3Storage(o => { o.BucketName = "b"; o.AccessKey = "only-key"; }));
        Assert.Throws<ArgumentException>(() => builder.AddS3Storage(o => { o.BucketName = "b"; o.ServiceUrl = "not a url"; }));
    }

    [Fact]
    public void Updated_by_metadata_encoding_is_ascii_and_reversible()
    {
        foreach (var name in new[] { "alice", "Zoë Saldaña", "👩‍💻 dev", "50% off", "a+b=c; d" })
        {
            var encoded = S3XamlStore.EncodeMetadata(name);
            Assert.All(encoded, c => Assert.InRange(c, '!', '~'));
            Assert.Equal(name, S3XamlStore.DecodeMetadata(encoded));
        }
    }

    private static IAmazonS3 FakeS3Factory(IServiceProvider services) => FakeS3.Create(out _);

    private sealed class TestServerBuilder : IXamlRServerBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }
}

/// <summary><see cref="S3XamlStore.ListAsync"/> paging over more than 1000 objects, against an in-memory fake.</summary>
public sealed class S3XamlStorePagingTests
{
    [Fact]
    public async Task List_reads_every_page_of_more_than_1000_objects()
    {
        var client = FakeS3.Create(out var fake);
        var keys = Enumerable.Range(0, 2500).Select(i => i % 2 == 0 ? $"screen-{i:D4}" : $"screen-{i:D4}/detail").ToList();
        foreach (var key in keys)
        {
            fake.Objects["p/" + key + ".xaml"] = "<ContentView>" + key + "</ContentView>";
        }

        fake.Objects["p/notes.txt"] = "ignored";
        using var store = new S3XamlStore(client, new S3XamlStoreOptions { BucketName = "b", Prefix = "p/" });

        var records = await store.ListAsync();
        Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), records.Select(r => r.Key));
        Assert.All(records, r => Assert.Equal("<ContentView>" + r.Key + "</ContentView>", r.Xaml));
        Assert.Equal(3, fake.ListRequests.Count);
        Assert.All(fake.ListRequests, r => Assert.Equal(1000, r.MaxKeys));
        Assert.Null(fake.ListRequests[0].ContinuationToken);
        Assert.NotNull(fake.ListRequests[2].ContinuationToken);
    }
}

/// <summary>
/// Minimal in-memory <see cref="IAmazonS3"/> (via <see cref="DispatchProxy"/>): <c>ListObjectsV2Async</c> with paging and
/// <c>GetObjectAsync</c>. Anything else throws <see cref="NotSupportedException"/>.
/// </summary>
public class FakeS3 : DispatchProxy
{
    /// <summary>Objects by key (UTF-8 bodies).</summary>
    public SortedDictionary<string, string> Objects { get; } = new(StringComparer.Ordinal);

    /// <summary>Received list requests.</summary>
    public List<ListObjectsV2Request> ListRequests { get; } = [];

    /// <summary>Whether <see cref="IDisposable.Dispose"/> was called.</summary>
    public bool Disposed { get; private set; }

    /// <summary>Creates the fake.</summary>
    public static IAmazonS3 Create(out FakeS3 fake)
    {
        var proxy = Create<IAmazonS3, FakeS3>();
        fake = (FakeS3)(object)proxy;
        return proxy;
    }

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        switch (targetMethod?.Name)
        {
            case nameof(IDisposable.Dispose):
                Disposed = true;
                return null;
            case nameof(IAmazonS3.ListObjectsV2Async) when args is [ListObjectsV2Request list, ..]:
                return Task.FromResult(List(list));
            case nameof(IAmazonS3.GetObjectAsync) when args is [GetObjectRequest get, ..]:
                return Task.FromResult(Get(get.Key));
            default:
                throw new NotSupportedException(targetMethod?.Name);
        }
    }

    private ListObjectsV2Response List(ListObjectsV2Request request)
    {
        ListRequests.Add(request);
        var start = request.ContinuationToken is { } token ? int.Parse(token, CultureInfo.InvariantCulture) : 0;
        var matching = Objects.Keys.Where(k => k.StartsWith(request.Prefix ?? string.Empty, StringComparison.Ordinal)).ToList();
        var page = matching.Skip(start).Take(Math.Min(request.MaxKeys ?? 1000, 1000)).ToList();
        var next = start + page.Count;
        return new ListObjectsV2Response
        {
            S3Objects = page.Select(k => new S3Object { Key = k }).ToList(),
            IsTruncated = next < matching.Count,
            NextContinuationToken = next < matching.Count ? next.ToString(CultureInfo.InvariantCulture) : null,
        };
    }

    private GetObjectResponse Get(string key)
    {
        string? body;
        lock (Objects)
        {
            Objects.TryGetValue(key, out body);
        }

        if (body is null)
        {
            throw new AmazonS3Exception("Not found") { StatusCode = HttpStatusCode.NotFound };
        }

        return new GetObjectResponse
        {
            ResponseStream = new MemoryStream(Encoding.UTF8.GetBytes(body)),
            ETag = "\"" + key.Length.ToString(CultureInfo.InvariantCulture) + "\"",
            LastModified = DateTime.UtcNow,
        };
    }
}
