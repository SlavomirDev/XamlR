# XamlR.Server.Storage.S3

`IXamlStore` over Amazon S3 or an S3-compatible server (MinIO, Yandex Object Storage, Adobe S3Mock, …) via the official
AWS SDK (`AWSSDK.S3`). ARCHITECTURE §11.

```csharp
builder.Services.AddXamlR(...)
    .AddS3Storage(o =>
    {
        o.BucketName = "my-app-screens";
        o.Prefix = "xamlr/";          // default
        o.Region = "eu-central-1";        // optional: SDK default otherwise
        // Credentials: default AWS chain (env, profile, IAM role). Explicit keys are optional:
        // o.AccessKey = "..."; o.SecretKey = "...";
    });

// S3-compatible endpoint (path-style addressing is turned on automatically):
    .AddS3Storage(o => { o.BucketName = "screens"; o.ServiceUrl = "http://127.0.0.1:9000"; o.AccessKey = "..."; o.SecretKey = "..."; o.AutoCreateBucket = true; });

// Client from DI (e.g. AWSSDK.Extensions.NETCore.Setup); the store does not dispose it:
    .AddS3Storage(sp => sp.GetRequiredService<IAmazonS3>(), o => o.BucketName = "screens");
```

## Layout

| Item | Value |
|---|---|
| Object key | `{Prefix}{key}.xaml`; `Prefix` is used verbatim; keys may contain `/` (`xamlr/settings/profile.xaml`) |
| Body | the authoring XAML, UTF-8 without BOM, `Content-Type: application/xml` |
| `x-amz-meta-xamlr-etag` | content-hash ETag (`XamlStoreKeys.ComputeETag`), informational |
| `x-amz-meta-xamlr-updated-at` | save time, ISO 8601 UTC (`LastModified` is used when absent) |
| `x-amz-meta-updated-by` | editor name, UTF-8 percent-encoded (`S3XamlStore.EncodeMetadata`) so any name is a valid header |

The ETag returned by the store is always computed from the body, so objects uploaded by other tools work (they get
`UpdatedBy = null`, `UpdatedAt = LastModified`). `ListAsync` pages through `ListObjectsV2` (`ListPageSize`, default 1000),
skips objects that are not `*.xaml` or whose key is not a valid screen id, reads bodies with up to `MaxConcurrentReads`
parallel GETs and sorts by key (ordinal).

`AutoCreateBucket` defaults to `false` (on AWS buckets are provisioned separately and the app should not need
`s3:CreateBucket`). Required permissions: `s3:GetObject`, `s3:PutObject`, `s3:DeleteObject`, `s3:ListBucket`
(+ `s3:CreateBucket` with `AutoCreateBucket`).

## Concurrency guarantee

- Create-only (`expectedETag = ""`): `PUT` with `If-None-Match: *`.
- Expected ETag: `GET` (content hash + S3 ETag of the same version), compare, then `PUT` / `DELETE` with
  `If-Match: <S3 ETag>`. `412`, `409 ConditionalRequestConflict` and `404` become `XamlStoreConflictException` (with the
  re-read current ETag).
- Conditional operations on the same key are also serialized inside the process (striped async locks).

**Within one process, conditional saves and deletes are always atomic** (exactly one wins). **Across server instances**,
the guarantee depends on the server: atomic on Amazon S3 (conditional writes). **Adobe S3Mock**, the server used by the
tests, honours `If-Match` / `If-None-Match` for sequential requests (a stale `If-Match` returns 412 on PUT and DELETE;
`If-None-Match: *` on an existing key returns 412) but does **not** evaluate them atomically: with raw SDK calls, 2 to 6 of
8 concurrent conditional PUTs succeed. A server that ignores the headers gives last-writer-wins. With such servers, run a
single instance (or use the MongoDB / SQL providers).

## Local tests

`tests/docker-compose.storage.yml` → service `s3` (Adobe S3Mock, any keys, bucket `xamlr-tests`). On Windows use
`127.0.0.1`, not `localhost`, in `XAMLR_TEST_S3`: Docker Desktop may not respond on `[::1]`, and .NET then waits for
the 21 s TCP connect timeout before falling back to IPv4:

```powershell
$env:XAMLR_TEST_S3 = "ServiceUrl=http://127.0.0.1:59000;AccessKey=test;SecretKey=test;Bucket=xamlr-tests"
```
