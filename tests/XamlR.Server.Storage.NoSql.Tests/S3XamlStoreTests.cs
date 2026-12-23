using System.Net;
using System.Text;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Util;
using XamlR.Server.Storage.S3;
using XamlR.Server.Storage.Tests;
using Xunit.Abstractions;

namespace XamlR.Server.Storage.NoSql.Tests;

/// <summary>Contract and provider tests for <see cref="S3XamlStore"/> against a real S3-compatible server (<c>XAMLR_TEST_S3</c>).</summary>
public sealed class S3XamlStoreTests(ITestOutputHelper output) : XamlStoreContractTests(output), IAsyncLifetime
{
    private readonly List<(string Bucket, string Prefix)> _areas = [];
    private readonly List<string> _buckets = [];

    /// <inheritdoc />
    protected override string UnavailableReason => $"{TestBackends.S3Variable} is not set";

    /// <inheritdoc />
    protected override Task<IXamlStore?> CreateStoreAsync() => Task.FromResult<IXamlStore?>(CreateS3Store());

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        if (TestBackends.S3Server is not { } server)
        {
            return;
        }

        foreach (var (bucket, prefix) in _areas)
        {
            if (!await AmazonS3Util.DoesS3BucketExistV2Async(server.Client, bucket))
            {
                continue;
            }

            var response = await server.Client.ListObjectsV2Async(new ListObjectsV2Request { BucketName = bucket, Prefix = prefix });
            foreach (var item in response.S3Objects ?? [])
            {
                await server.Client.DeleteObjectAsync(bucket, item.Key);
            }
        }

        foreach (var bucket in _buckets)
        {
            await server.Client.DeleteBucketAsync(bucket);
        }
    }

    [Fact]
    public async Task Objects_have_the_documented_layout()
    {
        if (CreateS3Store() is not { } store || TestBackends.S3Server is not { } server)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        const string user = "Zoë Saldaña 👩‍💻 <a@b>";
        var saved = await store.SaveAsync("settings/profile", Xaml1, null, user);
        Assert.Equal(store.Prefix + "settings/profile.xaml", store.GetObjectKey("settings/profile"));

        using var raw = await server.Client.GetObjectAsync(store.BucketName, store.GetObjectKey("settings/profile"));
        using var buffer = new MemoryStream();
        await raw.ResponseStream.CopyToAsync(buffer);
        Assert.Equal(Encoding.UTF8.GetBytes(Xaml1), buffer.ToArray()); // UTF-8, no BOM
        Assert.StartsWith(S3XamlStore.ContentType, raw.Headers.ContentType, StringComparison.Ordinal);
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml1), raw.Metadata[S3XamlStore.ETagMetadataKey]);

        var encodedUser = raw.Metadata[S3XamlStore.UpdatedByMetadataKey];
        Assert.All(encodedUser, c => Assert.InRange(c, ' ', '~'));
        Assert.Equal(user, S3XamlStore.DecodeMetadata(encodedUser));

        Assert.Equal(saved, await store.GetAsync("settings/profile"));
        Assert.Equal(saved, Assert.Single(await store.ListAsync()));
    }

    [Fact]
    public async Task List_pages_through_continuation_tokens()
    {
        if (CreateS3Store(o => o.ListPageSize = 2) is not { } store)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var keys = new[] { "a", "a-b", "a/b", "b", "c/d/e" };
        foreach (var key in keys)
        {
            await store.SaveAsync(key, Xaml2, null, null);
        }

        Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), (await store.ListAsync()).Select(r => r.Key));
    }

    [Fact]
    public async Task List_ignores_objects_that_are_not_store_records()
    {
        if (CreateS3Store() is not { } store || TestBackends.S3Server is not { } server)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        await store.SaveAsync("home", Xaml1, null, null);
        await server.Client.PutObjectAsync(new PutObjectRequest { BucketName = store.BucketName, Key = store.Prefix + "readme.txt", ContentBody = "x" });
        await server.Client.PutObjectAsync(new PutObjectRequest { BucketName = store.BucketName, Key = store.Prefix + "Bad Key.xaml", ContentBody = "x" });
        await server.Client.PutObjectAsync(new PutObjectRequest { BucketName = store.BucketName, Key = store.Prefix + ".xaml", ContentBody = "x" });
        Assert.Equal("home", Assert.Single(await store.ListAsync()).Key);
    }

    [Fact]
    public async Task Objects_written_by_other_tools_are_supported()
    {
        if (CreateS3Store() is not { } store || TestBackends.S3Server is not { } server)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        await server.Client.PutObjectAsync(new PutObjectRequest { BucketName = store.BucketName, Key = store.GetObjectKey("imported"), ContentBody = Xaml2 });
        var loaded = await store.GetAsync("imported");
        Assert.Equal(XamlStoreKeys.ComputeETag(Xaml2), loaded!.ETag);
        Assert.Null(loaded.UpdatedBy);
        Assert.InRange(loaded.UpdatedAt, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddMinutes(5)); // from LastModified

        var saved = await store.SaveAsync("imported", Xaml1, loaded.ETag, "bob");
        Assert.True(await store.DeleteAsync("imported", saved.ETag));
    }

    [Fact]
    public async Task Server_enforces_conditional_writes()
    {
        if (CreateS3Store() is not { } store || TestBackends.S3Server is not { } server)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        // Verifies the backend itself (not the store's pre-check) rejects stale If-Match / If-None-Match requests.
        var objectKey = store.GetObjectKey("guarded");
        await store.SaveAsync("guarded", Xaml1, null, null);
        var staleS3ETag = (await server.Client.GetObjectMetadataAsync(store.BucketName, objectKey)).ETag;
        await store.SaveAsync("guarded", Xaml2, null, null);

        var put = await Assert.ThrowsAsync<AmazonS3Exception>(() => server.Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = store.BucketName, Key = objectKey, ContentBody = "x", IfMatch = staleS3ETag,
        }));
        Assert.Equal(HttpStatusCode.PreconditionFailed, put.StatusCode);

        var create = await Assert.ThrowsAsync<AmazonS3Exception>(() => server.Client.PutObjectAsync(new PutObjectRequest
        {
            BucketName = store.BucketName, Key = objectKey, ContentBody = "x", IfNoneMatch = "*",
        }));
        Assert.Equal(HttpStatusCode.PreconditionFailed, create.StatusCode);

        var delete = await Assert.ThrowsAsync<AmazonS3Exception>(() => server.Client.DeleteObjectAsync(new DeleteObjectRequest
        {
            BucketName = store.BucketName, Key = objectKey, IfMatch = staleS3ETag,
        }));
        Assert.Equal(HttpStatusCode.PreconditionFailed, delete.StatusCode);
        Assert.Equal(Xaml2, (await store.GetAsync("guarded"))!.Xaml);
    }

    [Fact]
    public async Task Concurrent_create_only_saves_let_exactly_one_win()
    {
        if (CreateS3Store() is not { } store)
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
        if (CreateS3Store() is not { } store)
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
    public async Task Stores_with_different_prefixes_are_isolated()
    {
        if (CreateS3Store() is not { } first || CreateS3Store() is not { } second)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        await first.SaveAsync("home", Xaml1, null, null);
        Assert.Null(await second.GetAsync("home"));
        Assert.Empty(await second.ListAsync());
    }

    [Fact]
    public async Task Auto_create_bucket_creates_a_missing_bucket()
    {
        var bucket = "xamlr-auto-" + Guid.NewGuid().ToString("N")[..12];
        if (CreateS3Store(o => o.BucketName = bucket) is not { } store || TestBackends.S3Server is not { } server)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        _buckets.Add(bucket);
        Assert.False(await AmazonS3Util.DoesS3BucketExistV2Async(server.Client, bucket));
        await store.SaveAsync("home", Xaml1, null, null);
        Assert.True(await AmazonS3Util.DoesS3BucketExistV2Async(server.Client, bucket));
        Assert.Equal(Xaml1, (await store.GetAsync("home"))!.Xaml);
    }

    [Fact]
    public async Task Missing_bucket_without_auto_create_fails_clearly()
    {
        var bucket = "xamlr-missing-" + Guid.NewGuid().ToString("N")[..12];
        if (CreateS3Store(o => { o.BucketName = bucket; o.AutoCreateBucket = false; }) is not { } store)
        {
            Output.WriteLine($"SKIPPED: {UnavailableReason}.");
            return;
        }

        var ex = await Assert.ThrowsAsync<AmazonS3Exception>(() => store.SaveAsync("home", Xaml1, null, null));
        Assert.Equal(HttpStatusCode.NotFound, ex.StatusCode);
    }

    private S3XamlStore? CreateS3Store(Action<S3XamlStoreOptions>? configure = null)
    {
        if (TestBackends.S3Server is not { } server)
        {
            return null;
        }

        var options = server.Options("tests/" + Guid.NewGuid().ToString("N") + "/");
        configure?.Invoke(options);
        _areas.Add((options.BucketName, options.Prefix));
        return new S3XamlStore(server.Client, options);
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
