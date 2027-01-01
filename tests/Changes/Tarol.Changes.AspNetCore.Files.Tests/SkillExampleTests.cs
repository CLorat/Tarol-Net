using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Tarol.Files;
using Tarol.Persistence;
using Tarol.Security;

namespace Tarol.Changes.AspNetCore.Files.Tests;

/// <summary>The example of skills/tarol-file-endpoints/SKILL.md: its records are this project's Domain.cs, its registration compiles here.</summary>
public sealed class SkillExampleTests
{
    // artifacts/bin/<project>/<configuration>/: CI maps source paths to /_/ (deterministic builds), so not [CallerFilePath]
    internal static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../..");

    [Fact]
    public void The_skill_records_Should_be_the_tested_ones_verbatim()
    {
        var skill = File.ReadAllText(Path.Combine(Root, "src/Changes/Tarol.Changes.AspNetCore/skills/tarol-file-endpoints/SKILL.md"));
        var domain = File.ReadAllText(Path.Combine(Root, "tests/Changes/Tarol.Changes.AspNetCore.Files.Tests/Domain.cs"));
        var code = skill[(skill.IndexOf("```csharp", StringComparison.Ordinal) + 9)..skill.IndexOf("// registration", StringComparison.Ordinal)].Trim();

        foreach (var block in code.Split("\n\n"))
            domain.ShouldContain(block.Trim());
    }

    [Fact]
    public async Task The_skill_registration_Should_start()
    {
        using var master = new ConfiguredKeyEncryptionKey("k1", RandomNumberGenerator.GetBytes(32));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseSetting("urls", "http://127.0.0.1:0");
        // ── verbatim ──
        builder.Services.AddSingleton<IKeyStore>(p => new InMemoryKeyStore(master, p.GetRequiredService<TimeProvider>()));
        builder.Services.AddTarol(BikeJson.Default, codec => codec.Add<Bike>())
            .UseInMemoryStore()
            .AddSecurity(roles => roles.Role("owner").May<RegisterBike>().May<Read<Bike>>())
            .AddEndpoints()
            .AddFiles()
            .UseInMemoryBlobStore();
        // ── end ──
        builder.Services.AddAuthentication();
        builder.Services.AddAuthorization();
        await using var app = builder.Build();

        app.MapChanges().ShouldNotBeNull();
        app.Services.GetRequiredService<IFileStore>().ShouldBeOfType<FileStore>();
    }
}
