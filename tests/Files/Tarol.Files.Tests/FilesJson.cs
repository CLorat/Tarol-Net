using System.Text.Json;
using System.Text.Json.Serialization;
using Tarol.StronglyTypedId;

namespace Tarol.Files.Tests;

/// <summary>An event that keeps a photo, as an application declares it.</summary>
public sealed record PhotoSet(FileRef Photo);

[JsonSerializable(typeof(PhotoSet))]
internal sealed partial class FilesJson : JsonSerializerContext;

public sealed class FileRefJsonTests
{
    [Fact]
    public void A_FileRef_Should_round_trip_in_an_event_through_a_source_generated_context()
    {
        var photo = new FileRef(Id<IFile>.New(), FileTypes.Jpeg, 1234, new string('a', 64));
        var json = JsonSerializer.Serialize(new PhotoSet(photo), FilesJson.Default.PhotoSet);
        json.ShouldContain("\"ContentType\":\"image/jpeg\"");
        JsonSerializer.Deserialize(json, FilesJson.Default.PhotoSet).ShouldBe(new PhotoSet(photo));
    }
}
