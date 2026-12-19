using System.Security.Cryptography;
using Tarol.Kernel;
using Tarol.Persistence;
using Tarol.Results;

namespace Tarol.Files.Tests;

/// <summary>The example of skills/tarol-files/SKILL.md, as written there.</summary>
public sealed class SkillExampleTests
{
    [Fact]
    public async Task The_example_of_the_skill_runs()
    {
        var ct = TestContext.Current.CancellationToken;
        var masterKey = RandomNumberGenerator.GetBytes(32);
        using var lab = new Lab();
        var context = lab.TenantA;
        var upload = new MemoryStream(Samples.Jpeg());
        var response = new MemoryStream();

        var result = await Example(masterKey, context, upload, response, ct);

        result.ShouldBeNull();
        response.ToArray().ShouldBe(Samples.Jpeg());
    }

    private static async Task<Violation?> Example(byte[] masterKey, OperationContext context, Stream upload, Stream response, CancellationToken ct)
    {
        // from the skill
        var keys = new InMemoryKeyStore(new ConfiguredKeyEncryptionKey("k1", masterKey), TimeProvider.System);
        var blobs = new InMemoryBlobStore();
        var files = new FileStore(blobs, keys, TimeProvider.System);   // an IFileStore

        var put = await files.Put(context, upload, "image/jpeg", FileRules.Photos, ct);
        if (put.TryGetValue(out Violation? refused))
            return refused;                              // File.TooLarge, File.TypeNotAllowed, …
        var photo = put.GetValueOrThrow();               // keep it in the event: new PhotoSet(photo)

        var opened = await files.Open(context, photo, ct);
        if (opened.TryGetValue(out Stream? content))
            await using (content)
                await content.CopyToAsync(response, ct);
        // end of the skill
        return null;
    }
}
