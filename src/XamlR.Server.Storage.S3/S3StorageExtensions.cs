using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Microsoft.Extensions.DependencyInjection;

namespace XamlR.Server.Storage.S3;

/// <summary>Options of <see cref="S3XamlStore"/>.</summary>
public sealed class S3XamlStoreOptions
{
    /// <summary>The default object key prefix: <c>xamlr/</c>.</summary>
    public const string DefaultPrefix = "xamlr/";

    /// <summary>Bucket name (required).</summary>
    public string BucketName { get; set; } = string.Empty;

    /// <summary>
    /// Object key prefix, used verbatim: objects are <c>{Prefix}{key}.xaml</c> (end it with <c>/</c> for a "folder").
    /// Empty = bucket root.
    /// </summary>
    public string Prefix { get; set; } = DefaultPrefix;

    /// <summary>
    /// Endpoint of an S3-compatible server (MinIO, Yandex Object Storage, S3Mock, …), e.g. <c>http://localhost:9000</c>.
    /// <see langword="null"/> = Amazon S3.
    /// </summary>
    public string? ServiceUrl { get; set; }

    /// <summary>
    /// Region system name (e.g. <c>eu-central-1</c>). <see langword="null"/> = the SDK default (environment / profile);
    /// with <see cref="ServiceUrl"/> it is the signing region (default <c>us-east-1</c>).
    /// </summary>
    public string? Region { get; set; }

    /// <summary>Path-style addressing (<c>host/bucket/key</c>). <see langword="null"/> = on with <see cref="ServiceUrl"/>, off otherwise.</summary>
    public bool? ForcePathStyle { get; set; }

    /// <summary>Access key; with <see cref="SecretKey"/>. <see langword="null"/> = the default AWS credential chain.</summary>
    public string? AccessKey { get; set; }

    /// <summary>Secret key; with <see cref="AccessKey"/>.</summary>
    public string? SecretKey { get; set; }

    /// <summary>Session token for temporary credentials (optional, with <see cref="AccessKey"/>/<see cref="SecretKey"/>).</summary>
    public string? SessionToken { get; set; }

    /// <summary>
    /// Creates the bucket on first use when it does not exist. Default <see langword="false"/>: on Amazon S3 buckets are
    /// usually provisioned separately and the application should not need <c>s3:CreateBucket</c>.
    /// </summary>
    public bool AutoCreateBucket { get; set; }

    /// <summary><c>ListObjectsV2</c> page size (1–1000, default 1000).</summary>
    public int ListPageSize { get; set; } = 1000;

    /// <summary>Maximum concurrent object reads in <see cref="S3XamlStore.ListAsync"/> (default 8).</summary>
    public int MaxConcurrentReads { get; set; } = 8;

    /// <summary>Throws <see cref="ArgumentException"/> when the options are not usable.</summary>
    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(BucketName))
        {
            throw new ArgumentException("S3 storage needs a bucket name.", nameof(BucketName));
        }

        if (ListPageSize is < 1 or > 1000)
        {
            throw new ArgumentException("ListPageSize must be between 1 and 1000.", nameof(ListPageSize));
        }

        if (MaxConcurrentReads < 1)
        {
            throw new ArgumentException("MaxConcurrentReads must be at least 1.", nameof(MaxConcurrentReads));
        }

        if (string.IsNullOrEmpty(AccessKey) != string.IsNullOrEmpty(SecretKey))
        {
            throw new ArgumentException("AccessKey and SecretKey must be set together.", nameof(AccessKey));
        }

        if (!string.IsNullOrWhiteSpace(ServiceUrl) && !Uri.TryCreate(ServiceUrl, UriKind.Absolute, out _))
        {
            throw new ArgumentException($"'{ServiceUrl}' is not an absolute URL.", nameof(ServiceUrl));
        }
    }

    /// <summary>Creates an <see cref="AmazonS3Client"/> from these options (the caller owns it).</summary>
    public AmazonS3Client CreateClient()
    {
        Validate();
        var config = new AmazonS3Config();
        if (!string.IsNullOrWhiteSpace(Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(Region);
        }

        if (!string.IsNullOrWhiteSpace(ServiceUrl))
        {
            config.ServiceURL = ServiceUrl;
            config.ForcePathStyle = ForcePathStyle ?? true;
            config.AuthenticationRegion = string.IsNullOrWhiteSpace(Region) ? "us-east-1" : Region;

            // S3-compatible servers often lack the SDK's default flexible checksums (aws-chunked bodies with trailers).
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        else if (ForcePathStyle is { } pathStyle)
        {
            config.ForcePathStyle = pathStyle;
        }

        if (string.IsNullOrEmpty(AccessKey))
        {
            return new AmazonS3Client(config);
        }

        AWSCredentials credentials = string.IsNullOrEmpty(SessionToken)
            ? new BasicAWSCredentials(AccessKey, SecretKey)
            : new SessionAWSCredentials(AccessKey, SecretKey, SessionToken);
        return new AmazonS3Client(credentials, config);
    }

    internal S3XamlStoreOptions Clone() => (S3XamlStoreOptions)MemberwiseClone();
}

/// <summary>Registers <see cref="S3XamlStore"/> as the XamlR <see cref="IXamlStore"/>.</summary>
public static class S3StorageExtensions
{
    /// <summary>
    /// Stores screens in S3: a singleton <see cref="S3XamlStore"/> with its own <see cref="AmazonS3Client"/> built from the
    /// options, replacing any previous <see cref="IXamlStore"/>.
    /// </summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="configure">Sets <see cref="S3XamlStoreOptions"/> (<see cref="S3XamlStoreOptions.BucketName"/> is required).</param>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public static TBuilder AddS3Storage<TBuilder>(this TBuilder builder, Action<S3XamlStoreOptions> configure)
        where TBuilder : IXamlRServerBuilder
    {
        var options = BuildOptions(configure);
        return builder.AddXamlStore(sp => S3XamlStore.Create(options, sp.GetService<TimeProvider>()));
    }

    /// <summary>
    /// Stores screens in S3 through a client from <paramref name="clientFactory"/> (resolved once; the caller owns it, e.g. an
    /// <see cref="IAmazonS3"/> registered by <c>AWSSDK.Extensions.NETCore.Setup</c>). Endpoint and credential options are ignored.
    /// </summary>
    /// <typeparam name="TBuilder">Builder type (kept for chaining).</typeparam>
    /// <param name="builder">The XamlR server builder.</param>
    /// <param name="clientFactory">Returns the S3 client.</param>
    /// <param name="configure">Sets <see cref="S3XamlStoreOptions"/> (<see cref="S3XamlStoreOptions.BucketName"/> is required).</param>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public static TBuilder AddS3Storage<TBuilder>(this TBuilder builder, Func<IServiceProvider, IAmazonS3> clientFactory, Action<S3XamlStoreOptions> configure)
        where TBuilder : IXamlRServerBuilder
    {
        ArgumentNullException.ThrowIfNull(clientFactory);
        var options = BuildOptions(configure);
        return builder.AddXamlStore(sp => new S3XamlStore(clientFactory(sp), options, sp.GetService<TimeProvider>()));
    }

    private static S3XamlStoreOptions BuildOptions(Action<S3XamlStoreOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new S3XamlStoreOptions();
        configure(options);
        options.Validate();
        return options.Clone();
    }
}
