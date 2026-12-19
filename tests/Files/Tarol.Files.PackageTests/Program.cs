using System.Security.Cryptography;
using Tarol.Files;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.StronglyTypedId;

using var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
var blobs = new InMemoryBlobStore();
var files = new FileStore(blobs, new InMemoryKeyStore(master, TimeProvider.System), TimeProvider.System);
var context = OperationContext.Start(Actor.User("ada"), Id<ITenant>.New(), TimeProvider.System);
byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4];

var put = await files.Put(context, new MemoryStream(png), "image/png", FileRules.Photos, default);
if (!put.TryGetValue(out FileRef? file) || !(await files.Open(context, file, default)).TryGetValue(out Stream? content))
{
    Console.Error.WriteLine($"Tarol.Files package consumer: unexpected result {put}");
    return 1;
}

await using (content)
{
    using var copy = new MemoryStream();
    await content.CopyToAsync(copy);
    if (!copy.ToArray().AsSpan().SequenceEqual(png))
    {
        Console.Error.WriteLine("Tarol.Files package consumer: the content changed");
        return 1;
    }
}

Console.WriteLine($"Tarol.Files package consumer: {file.ContentType}, {file.Length} bytes, {blobs.Count} blob");
return 0;
