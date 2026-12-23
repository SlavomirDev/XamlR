using Amazon.S3;
using MongoDB.Driver;
using XamlR.Server.Storage.S3;

namespace XamlR.Server.Storage.NoSql.Tests;

/// <summary>
/// Backends from <c>tests/docker-compose.storage.yml</c>, configured through environment variables (see the compose file
/// header). Missing variables make the backend unavailable and the tests log "SKIPPED".
/// </summary>
internal static class TestBackends
{
    /// <summary>MongoDB connection string variable, e.g. <c>mongodb://localhost:57017</c>.</summary>
    public const string MongoVariable = "XAMLR_TEST_MONGO";

    /// <summary>S3 settings variable, e.g. <c>ServiceUrl=http://localhost:59000;AccessKey=test;SecretKey=test;Bucket=xamlr-tests</c>.</summary>
    public const string S3Variable = "XAMLR_TEST_S3";

    /// <summary>Database used by the MongoDB tests (each test uses its own collection).</summary>
    public const string MongoDatabaseName = "xamlr_tests";

    private static readonly Lazy<IMongoDatabase?> Mongo = new(() =>
        Environment.GetEnvironmentVariable(MongoVariable) is { Length: > 0 } cs
            ? new MongoClient(cs).GetDatabase(MongoDatabaseName)
            : null);

    private static readonly Lazy<S3Backend?> S3 = new(CreateS3);

    /// <summary>The MongoDB test database, or <see langword="null"/> when not configured.</summary>
    public static IMongoDatabase? MongoDatabase => Mongo.Value;

    /// <summary>The S3 test backend, or <see langword="null"/> when not configured.</summary>
    public static S3Backend? S3Server => S3.Value;

    private static S3Backend? CreateS3()
    {
        if (Environment.GetEnvironmentVariable(S3Variable) is not { Length: > 0 } value)
        {
            return null;
        }

        var settings = value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2))
            .Where(pair => pair.Length == 2)
            .ToDictionary(pair => pair[0], pair => pair[1], StringComparer.OrdinalIgnoreCase);
        var template = new S3XamlStoreOptions
        {
            BucketName = settings.GetValueOrDefault("Bucket") ?? "xamlr-tests",
            ServiceUrl = settings.GetValueOrDefault("ServiceUrl"),
            Region = settings.GetValueOrDefault("Region"),
            AccessKey = settings.GetValueOrDefault("AccessKey"),
            SecretKey = settings.GetValueOrDefault("SecretKey"),
            AutoCreateBucket = true,
        };
        return new S3Backend(template, template.CreateClient());
    }
}

/// <summary>A configured S3 test server.</summary>
/// <param name="Template">Options read from the environment (bucket, endpoint, credentials).</param>
/// <param name="Client">Client shared by the S3 tests.</param>
internal sealed record S3Backend(S3XamlStoreOptions Template, IAmazonS3 Client)
{
    /// <summary>Options for a store under <paramref name="prefix"/>.</summary>
    /// <param name="prefix">Object key prefix.</param>
    public S3XamlStoreOptions Options(string prefix) => new()
    {
        BucketName = Template.BucketName,
        ServiceUrl = Template.ServiceUrl,
        Region = Template.Region,
        AccessKey = Template.AccessKey,
        SecretKey = Template.SecretKey,
        AutoCreateBucket = Template.AutoCreateBucket,
        Prefix = prefix,
    };
}
