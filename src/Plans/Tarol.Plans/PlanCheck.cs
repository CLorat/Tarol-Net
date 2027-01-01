using Tarol.Files;
using Tarol.RichText;
using Tarol.StronglyTypedId;

namespace Tarol.Plans;

/// <summary>What <see cref="PlanCheck.Check"/> says.</summary>
/// <param name="Plan">The plan to store: the one that was sent, each picture with the size its file has. Only when there is no error.</param>
/// <param name="Errors">What isn't allowed, at most <see cref="PlanLimits.MaxErrors"/>.</param>
public sealed record CheckedPlan(PlanSheets Plan, IReadOnlyList<PlanError> Errors);

/// <summary>Checks a plan that somebody wants to save against the rules of its field, the stored plan and the files. Pure: no store, no clock, no state.</summary>
/// <remarks>
/// <b>What is there may stay.</b> A name, a picture and a number of sheets that are stored aren't checked again, so stricter rules block nobody. <b>Removing a sheet is never
/// refused</b>, also while something stands on it: its places become something to do (<see cref="PlaceCheck.ToDo"/>), and the same sheet put back brings them back.
/// </remarks>
public static class PlanCheck
{
    /// <summary>The files the application must ask for before <see cref="Check"/>: those the stored plan doesn't have yet.</summary>
    /// <param name="plan">The new plan.</param>
    /// <param name="stored">The stored plan; <see langword="null"/>: none.</param>
    /// <returns>What to give to <see cref="IScopedFileStore.Usable"/>, in the scope of this plan. Empty for a plan with too many sheets: the check refuses it for their number.</returns>
    public static IReadOnlyList<Id<IFile>> NewFiles(PlanSheets plan, PlanSheets? stored)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Sheets.Count > Most(PlanLimits.MaxSheets, stored))
            return [];
        var before = new Stored(stored);
        return [.. plan.Sheets.SelectMany(s => before.Lacks(s.Picture)).Distinct()];
    }

    /// <summary>Checks a plan and gives each picture the size of its stored file. What the plan says about a size is ignored: a request may say anything.</summary>
    /// <param name="rules">What the field allows.</param>
    /// <param name="plan">The new plan.</param>
    /// <param name="stored">The plan in the store; <see langword="null"/>: none.</param>
    /// <param name="files">Of <see cref="NewFiles"/>, those that are there <b>and</b> that this writer may use. Both cases get the same answer, or the check would be a way to ask.</param>
    /// <returns>The plan to store, and the errors.</returns>
    public static CheckedPlan Check(PlanRules rules, PlanSheets plan, PlanSheets? stored, IReadOnlyCollection<StoredFile> files)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(files);
        if (plan.Unknown is { } unknown)
            return new(plan, [new("", PlanErrors.UnknownMemberCode, unknown)]);
        // alone: nothing else is worth a word, and the files weren't looked up
        var max = Math.Clamp(rules.Max ?? PlanLimits.MaxSheets, 0, PlanLimits.MaxSheets);
        if (plan.Sheets.Count > Most(max, stored))
            return new(plan, [new("", PlanErrors.TooManySheetsCode, $"{plan.Sheets.Count}/{max}")]);
        return new Checker(new Stored(stored), files).Of(plan);
    }

    /// <summary>The limit, or what was stored already: a long plan can become shorter.</summary>
    private static int Most(int limit, PlanSheets? stored) => Math.Max(limit, stored?.Sheets.Count ?? 0);

    /// <summary>What the stored plan says about sheets and pictures.</summary>
    private sealed class Stored
    {
        private readonly Dictionary<Id<PlanSheet>, PlanSheet> _sheets = [];
        private readonly Dictionary<Id<IFile>, PictureSize> _sizes = [];
        private readonly HashSet<(Id<IFile>, Id<IFile>)> _small = [];
        private readonly HashSet<Id<IFile>> _smalls = [];

        public Stored(PlanSheets? plan)
        {
            foreach (var sheet in plan?.Sheets ?? [])
            {
                _sheets.TryAdd(sheet.Id, sheet);
                // one that nobody measured is as good as new
                if (sheet.Picture.Width == 0)
                    continue;
                _sizes.TryAdd(sheet.Picture.Id, new PictureSize(sheet.Picture.Width, sheet.Picture.Height));
                if (sheet.Picture.Small is { } small)
                {
                    _small.Add((sheet.Picture.Id, small));
                    _smalls.Add(small);
                }
            }
        }

        public PlanSheet? Sheet(Id<PlanSheet> id) => _sheets.GetValueOrDefault(id);

        public PictureSize? Size(Id<IFile> picture) => _sizes.GetValueOrDefault(picture);

        public bool HasSmall(PlanPicture picture) => picture.Small is not { } small || _small.Contains((picture.Id, small));

        /// <summary>Whether a picture of the stored plan has this small one.</summary>
        public bool IsSmall(Id<IFile> file) => _smalls.Contains(file);

        public IEnumerable<Id<IFile>> Lacks(PlanPicture picture)
        {
            if (Size(picture.Id) is null)
                yield return picture.Id;
            if (!HasSmall(picture))
                yield return picture.Small!.Value;
        }
    }

    private sealed class Checker(Stored stored, IReadOnlyCollection<StoredFile> files)
    {
        private readonly Dictionary<Id<IFile>, StoredFile> _files = files.DistinctBy(static f => f.File.Id).ToDictionary(static f => f.File.Id);
        private readonly List<PlanError> _errors = [];

        public CheckedPlan Of(PlanSheets plan)
        {
            var ids = new HashSet<Id<PlanSheet>>();
            // a name that stays is there first, wherever its sheet stands now: the new one is told
            var names = plan.Sheets.Where(Stays).Select(static s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var sheets = new List<PlanSheet>();
            foreach (var sheet in plan.Sheets)
            {
                if (!ids.Add(sheet.Id))
                    Add(sheet, PlanErrors.SheetTwiceCode);
                if (!Stays(sheet))
                    Name(sheet, names);
                sheets.Add(sheet with { Picture = Picture(sheet) });
            }

            return new(PlanSheets.Of(sheets), _errors);
        }

        private bool Stays(PlanSheet sheet) => stored.Sheet(sheet.Id)?.Name == sheet.Name;

        private void Add(PlanSheet sheet, string code, string? detail = null)
        {
            if (_errors.Count < PlanLimits.MaxErrors)
                _errors.Add(new($"{sheet.Id}", code, detail));
        }

        private void Name(PlanSheet sheet, HashSet<string> names)
        {
            if (sheet.Name.Length == 0)
                Add(sheet, PlanErrors.NameEmptyCode);
            else if (sheet.Name.Length > PlanLimits.MaxName)
                Add(sheet, PlanErrors.NameTooLongCode, $"{sheet.Name.Length}/{PlanLimits.MaxName}");
            else if (TextLetters.Refused(sheet.Name, breaks: false) is { } hidden)
                Add(sheet, PlanErrors.CharacterCode, hidden);
            else if (!names.Add(sheet.Name))
                Add(sheet, PlanErrors.NameTwiceCode);
        }

        /// <summary>The picture with the size its file has.</summary>
        private PlanPicture Picture(PlanSheet sheet)
        {
            var picture = sheet.Picture;
            var size = stored.Size(picture.Id);
            if (size is null)
            {
                if (File(sheet, picture.Id) is not { } file)
                    return picture with { Width = 0, Height = 0 };
                size = file.Size!;
                if (file.File.Length > PlanLimits.Picture.MaxBytes)
                    Add(sheet, PlanErrors.PictureTooLargeCode, $"bytes {file.File.Length}/{PlanLimits.Picture.MaxBytes}");
                else if ((long)size.Width * size.Height is var pixels && pixels > PictureRules.DefaultMaxPixels)
                    Add(sheet, PlanErrors.PictureTooLargeCode, $"pixels {pixels}/{PictureRules.DefaultMaxPixels}");
            }

            if (stored.Sheet(sheet.Id)?.Picture is { Width: > 0 } old && old.Id != picture.Id && !Same(size, new(old.Width, old.Height)))
                Add(sheet, PlanErrors.ProportionsCode, $"{size.Width}x{size.Height}/{old.Width}x{old.Height}");
            if (!stored.HasSmall(picture) && File(sheet, picture.Small!.Value) is { } small)
                Small(sheet, small, size);
            return picture with { Width = size.Width, Height = size.Height };
        }

        /// <summary>A new file, when it is there and a picture.</summary>
        private StoredFile? File(PlanSheet sheet, Id<IFile> id)
        {
            if (!_files.TryGetValue(id, out var file))
                Add(sheet, PlanErrors.PictureUnknownCode, $"{id}");
            else if (file.Size is null || !PlanLimits.Picture.Types.Contains(file.File.ContentType))
                Add(sheet, PlanErrors.NoPictureCode, file.File.ContentType);
            else
                return file;
            return null;
        }

        private void Small(PlanSheet sheet, StoredFile file, PictureSize picture)
        {
            var size = file.Size!;
            var side = Math.Max(size.Width, size.Height);
            if (file.File.Length > PlanLimits.Small.MaxBytes)
                Add(sheet, PlanErrors.SmallTooLargeCode, $"bytes {file.File.Length}/{PlanLimits.Small.MaxBytes}");
            else if (side > PlanLimits.MaxSmallSide)
                Add(sheet, PlanErrors.SmallTooLargeCode, $"side {side}/{PlanLimits.MaxSmallSide}");
            // a small one of the plan belongs to another picture, or it wouldn't be asked here: the page forgot to make a new one
            else if (stored.IsSmall(file.File.Id) || !(Same(size, picture) || IsNarrowed(size, picture)))
                Add(sheet, PlanErrors.SmallOtherCode, $"{size.Width}x{size.Height}/{picture.Width}x{picture.Height}");
        }

        /// <summary>Whether two pictures have the same proportions, within 0.5 %.</summary>
        private static bool Same(PictureSize one, PictureSize other)
        {
            var (across, down) = Crossed(one, other);
            return Int128.Abs(across - down) * 200 <= Int128.Max(across, down);
        }

        /// <summary>
        /// Whether a small picture is as near as whole pixels come: a long and narrow one made smaller is up to a pixel of its shorter side away, which is more than
        /// 0.5 % there. Not one that is hardly a picture, where a pixel is a large part of it. Never asked of a drawing: the places stand on its proportions.
        /// </summary>
        private static bool IsNarrowed(PictureSize small, PictureSize picture)
        {
            var (across, down) = Crossed(small, picture);
            return Math.Max(small.Width, small.Height) >= 200 && Int128.Abs(across - down) <= Math.Max(picture.Width, picture.Height);
        }

        private static (Int128 Across, Int128 Down) Crossed(PictureSize one, PictureSize other) => ((Int128)one.Width * other.Height, (Int128)one.Height * other.Width);
    }
}
