# Tarol.Files.Npgsql

The PostgreSQL blob store of [Tarol.Files](https://github.com/CLorat/Tarol-Net/blob/main/src/Files/Tarol.Files/README.md), in the
event store's own database. Native-AOT ready.

```csharp
builder.Services.AddTarol(AppJson.Default, codec => codec.Add<Bike>())
    .UseNpgsqlStore(connectionString)
    .UseNpgsqlKeyStore()           // every file is encrypted: a key store is required
    .AddFiles()
    .UseNpgsqlBlobStore();         // the event store's schema by default
```

* `<schema>.files` holds the header: tenant, id, type, length, SHA-256, the sealed file key, the creation time, the chunk count.
* `<schema>.file_chunks` holds the encrypted content in 256 KiB `bytea` rows (`ON DELETE CASCADE` from `files`).
* A file is written in one transaction (a failed upload leaves nothing) and read one chunk per query, so a download holds no
  connection between chunks and at most one chunk in memory.
* Every query is scoped by tenant. A tenant erasure deletes the tenant's files (the erasure participant `files`); the content
  was unreadable already, because the tenant's key is blanked.
* The tables are created on first use and by `TarolStore.Prepare`. With `UseNpgsqlBlobStore(ensureSchema: false)` a migration
  tool runs `NpgsqlBlobStore.Script()`.
* One blob store per application: swapping to another provider (an S3 store later) copies nothing.

Licence: AGPL-3.0-only, or the owner's commercial licence.
