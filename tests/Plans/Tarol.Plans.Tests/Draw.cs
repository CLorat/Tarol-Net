using Tarol.Files;
using Tarol.StronglyTypedId;

namespace Tarol.Plans.Tests;

/// <summary>Short ways to write plans and files.</summary>
internal static class Draw
{
    public static Guid Id(int n) => Guid.Parse($"0197a000-0000-7000-8000-{n:000000000000}");

    public static Id<PlanSheet> SheetId(int n) => (Id<PlanSheet>)Id(n);

    public static Id<IFile> FileId(int n) => (Id<IFile>)Id(n);

    /// <summary>A sheet with a picture; without a size as a page sends it.</summary>
    public static PlanSheet Sheet(int id, string name, int picture, int width = 0, int height = 0, int? small = null)
        => new() { Id = SheetId(id), Name = name, Picture = new PlanPicture { Id = FileId(picture), Width = width, Height = height, Small = small is { } s ? FileId(s) : null } };

    public static PlanSheets Plan(params PlanSheet[] sheets) => PlanSheets.Create(sheets);

    public static StoredFile File(int id, int width, int height, long bytes = 1000, string type = FileTypes.Png)
        => new(new FileRef(FileId(id), type, bytes, new string('0', 64)), width > 0 ? new PictureSize(width, height) : null);

    /// <summary>What a check says, one line each: <c>2 Plan.NameTwice</c>.</summary>
    public static string[] Said(this CheckedPlan check) => [.. check.Errors.Select(static e => $"{(e.Path.Length == 0 ? "" : e.Path[^2..].TrimStart('0'))} {e.Code} {e.Detail}".Trim())];
}
