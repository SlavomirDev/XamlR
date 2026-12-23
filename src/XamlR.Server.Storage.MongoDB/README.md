# XamlR.Server.Storage.MongoDB

`IXamlStore` over a MongoDB collection via `MongoDB.Driver`. ARCHITECTURE §11. Works on a standalone server: no replica
set, no transactions.

```csharp
builder.Services.AddXamlR(...)
    .AddMongoDbStorage("mongodb://127.0.0.1:27017", "myapp", o => o.CollectionName = "xamlr_xaml"); // default name

// Database from your own client (the store does not dispose it):
    .AddMongoDbStorage(sp => sp.GetRequiredService<IMongoClient>().GetDatabase("myapp"));
```

## Document

```json
{ "_id": "settings/profile", "xaml": "<ContentView …/>", "etag": "<content hash>",
  "updatedAt": ISODate("2026-11-29T10:00:00.123Z"), "updatedBy": "alice" }
```

`updatedAt` is a BSON date (UTC, millisecond precision; the returned record is truncated to milliseconds so it equals what
a later read returns). `updatedBy` is omitted when `null`. Documents inserted by other tools without `etag` are readable
(the ETag is then computed from `xaml`) and can be replaced/deleted conditionally (matched by their exact body).
`ListAsync` sorts by `_id` and skips documents whose `_id` is not a valid screen id.

## Concurrency guarantee

Atomic, enforced by the server for any number of processes/instances (single-document operations):

- create-only (`expectedETag = ""`): `insertOne`; a duplicate `_id` is a conflict (reported with the current ETag);
- expected ETag: `replaceOne` / `deleteOne` filtered by `{ _id, etag }`; on no match the store re-reads the record and reports a conflict;
- unconditional: `replaceOne` with upsert (a duplicate-key race between two upserts is retried).

Writes must be acknowledged (the default write concern); `w: 0` is not supported.
