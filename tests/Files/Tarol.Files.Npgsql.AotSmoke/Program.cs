using System.Security.Cryptography;
using Npgsql;
using Tarol.Files;
using Tarol.Files.Npgsql;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    if (!ok)
        failures++;
}

await using (var none = new NpgsqlSlimDataSourceBuilder("Host=localhost").Build())
{
    var script = new NpgsqlBlobStore(none, "smoke").Script();
    Check("the DDL: the files table and its chunks", script.Contains("smoke.files", StringComparison.Ordinal)
        && script.Contains("smoke.file_chunks", StringComparison.Ordinal) && script.Contains("ON DELETE CASCADE", StringComparison.Ordinal));
}

var connectionString = Environment.GetEnvironmentVariable("TAROL_PG");
if (string.IsNullOrWhiteSpace(connectionString))
{
    Console.WriteLine("skip database checks: TAROL_PG is not set");
}
else
{
    await using var db = new NpgsqlSlimDataSourceBuilder(connectionString).Build();
    var schema = $"files_smoke_{Environment.ProcessId}";
    var blobs = new NpgsqlBlobStore(db, schema);
    using var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
    var files = new FileStore(blobs, new InMemoryKeyStore(master, TimeProvider.System), TimeProvider.System);
    var context = OperationContext.Start(Actor.User("anna"), Id<ITenant>.New(), TimeProvider.System);
    var photo = RandomNumberGenerator.GetBytes(600_000);
    new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 }.CopyTo(photo, 0);

    var put = await files.Put(context, new MemoryStream(photo), "image/jpeg", new FileRules { Types = [FileTypes.Jpeg] }, CancellationToken.None);
    Check("a photo is stored", put.IsSuccess);
    var stored = put.GetValueOrThrow();
    using var copy = new MemoryStream();
    if ((await files.Open(context, stored, CancellationToken.None)).TryGetValue(out Stream? content))
    {
        await using (content)
            await content.CopyToAsync(copy);
    }

    Check("it reads back byte for byte over three chunks", copy.ToArray().AsSpan().SequenceEqual(photo));
    Check("it is deleted", await files.Delete(context, stored.Id, CancellationToken.None));
    var again = (await files.Put(context, new MemoryStream(photo), null, new FileRules { Types = [FileTypes.Jpeg] }, CancellationToken.None)).GetValueOrThrow();
    var tenant = context.Tenant.GetValueOrThrow().Value;
    Check("a tenant erasure deletes the tenant's files", await blobs.ForgetTenant(tenant, CancellationToken.None) == 1
        && await blobs.Open(tenant, again.Id.Value, CancellationToken.None) is null);
    await using (var streams = db.CreateCommand(Tarol.Persistence.Npgsql.NpgsqlSchema.Script(schema)))
        await streams.ExecuteNonQueryAsync();
    var orphan = (await files.Put(context, new MemoryStream(photo), null, new FileRules { Types = [FileTypes.Jpeg] }, CancellationToken.None)).GetValueOrThrow();
    Check("the sweep deletes a file no state refers to", await blobs.Sweep(schema, TimeProvider.System.GetUtcNow().AddMinutes(1), 100, [], CancellationToken.None) == 1
        && await blobs.Open(tenant, orphan.Id.Value, CancellationToken.None) is null);
    await using var drop = db.CreateCommand($"DROP SCHEMA {schema} CASCADE");
    await drop.ExecuteNonQueryAsync();
}

Console.WriteLine(failures == 0 ? "ALL CHECKS PASSED" : $"{failures} CHECK(S) FAILED");
return failures == 0 ? 0 : 1;
