using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tarol.RichText;

/// <summary>
/// Checks a text that somebody wants to save against the rules of its field and against the text that is stored. Pure: no database, no
/// clock, no state. Page and server find the same errors, except for targets, which only the server can look up.
/// </summary>
/// <remarks>
/// <b>What is there may stay.</b> A part equal to the stored one isn't checked again, and a changed part may go on using what it had: a
/// style, a link, being a table. Only a new part gets nothing but what the rules allow today. So stricter rules lose nothing and block
/// nobody; what no longer fits is something to do (<see cref="ToDos"/>).
/// </remarks>
public static partial class TextCheck
{
    /// <summary>The targets and pictures the application must look up before <see cref="Check"/>: those the stored text doesn't lead to yet.</summary>
    /// <param name="text">The new text.</param>
    /// <param name="stored">The stored text; <see langword="null"/>: none.</param>
    /// <param name="kinds">The application's kinds; <see langword="null"/>: none.</param>
    /// <returns>
    /// The targets, a picture as <c>("image", id)</c>. More than <see cref="TextLimits.MaxNewTargets"/>: look none up, the check refuses the
    /// text for their number. Nobody has checked their form yet: they are what a client sent.
    /// </returns>
    public static IReadOnlySet<TextTarget> NewTargets(FormattedText text, FormattedText? stored, TextKinds? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var led = TextWords.All(stored, kinds ?? TextKinds.None);
        var all = TextWords.All(text, kinds ?? TextKinds.None);
        all.ExceptWith(led);
        return all;
    }

    /// <summary>Checks a text.</summary>
    /// <param name="rules">What the field allows.</param>
    /// <param name="text">The new text.</param>
    /// <param name="stored">The text in the store, not the last one an editor drew; <see langword="null"/>: none.</param>
    /// <param name="known">Of <see cref="NewTargets"/>, those that are there <b>and</b> that this writer may see. Both cases get the same answer, or the check would be a way to ask.</param>
    /// <param name="kinds">The application's kinds; <see langword="null"/>: none.</param>
    /// <returns>At most <see cref="TextLimits.MaxErrors"/> errors, none twice; empty when the text may be saved.</returns>
    public static IReadOnlyList<TextError> Check(TextRules rules, FormattedText text, FormattedText? stored, IReadOnlySet<TextTarget> known, TextKinds? kinds = null)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(known);
        return new Checker(rules, stored, known, kinds ?? TextKinds.None).Of(text);
    }

    /// <summary>What there is to do in a stored text: everything that couldn't be written anew today. Shown to who may change the field, never a refusal.</summary>
    /// <remarks>
    /// A target that is gone and one this reader may not see get the same answer, as in <see cref="Check"/>: it is for them something to replace
    /// or to ask about. A list for somebody who may see everything (a report, a job) is made with everything that is there as
    /// <paramref name="known"/>, and isn't shown to others.
    /// </remarks>
    /// <param name="rules">What the field allows.</param>
    /// <param name="stored">The stored text.</param>
    /// <param name="known">Of all its targets (<see cref="TextWords.Targets"/>), those that are there <b>and</b> that this reader may see: else the list would say which hidden thing still exists.</param>
    /// <param name="kinds">The application's kinds; <see langword="null"/>: none.</param>
    /// <returns>At most <see cref="TextLimits.MaxErrors"/> errors.</returns>
    public static IReadOnlyList<TextError> ToDos(TextRules rules, FormattedText stored, IReadOnlySet<TextTarget> known, TextKinds? kinds = null) => Check(rules, stored, null, known, kinds);

    [GeneratedRegex(@"^[a-z0-9]{6,12}\z")]
    private static partial Regex PartId();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._:-]{0,99}\z")]
    private static partial Regex TargetId();

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,39}\z")]
    private static partial Regex TargetKind();

    [GeneratedRegex(@"[\s""<>\\^`{|}]")]
    private static partial Regex NeverInAnAddress();

    // a host begins with a letter or a digit, or is an address in brackets, and nothing in it is written as %40. No user in front of it
    // (https://bank.example@evil.example), and nothing but the three schemes: no javascript:, no data:
    [GeneratedRegex(@"^(https?://(\[[0-9a-f:.]+\]|[a-z0-9\u0080-\uffff][^\s/?#@:%[\]]*)(:[0-9]{1,5})?([/?#]\S*)?|mailto:[^\s?@]+@[^\s?@]+(\?\S*)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Address();

    private static bool IsAddress(string address)
        => address.Length <= TextLimits.MaxAddress && !NeverInAnAddress().IsMatch(address) && TextLetters.Refused(address, breaks: false) is null && Address().IsMatch(address);

    /// <summary>Whether a part holds something only a newer version, or an application with another kind, understands. It can stay, move or go.</summary>
    private static bool IsNewer(TextPart part, TextKinds kinds)
        => !(TextForm.IsBuiltIn(part.Kind) || kinds.Block(part.Kind, out _))
        || UnknownMember(part) is not null
        || TextForm.RunsOf(part).Any(r => r is { Text: null, Target: null, Inline: null });

    /// <summary>The first member this version doesn't know, wherever it stands in the part.</summary>
    internal static string? UnknownMember(TextPart part)
        => new[] { part.Unknown }
            .Concat((part.Columns ?? []).Select(c => c.Unknown))
            .Concat((part.Rows ?? []).Select(r => r.Unknown))
            .Concat((part.Rows ?? []).SelectMany(r => r.Cells).Select(c => c.Unknown))
            .Concat(TextForm.LinesOf(part).Select(l => l.Unknown))
            .Concat(TextForm.RunsOf(part).Select(r => r.Unknown))
            .FirstOrDefault(u => u is not null)?.Keys.Order(StringComparer.Ordinal).First();

    /// <summary>What a client sent, in an answer: a hint, not all of it.</summary>
    private static string Cut(string text, int most = 40) => text.Length > most ? text[..most] : text;

    /// <summary>An own inline without its look: two of them are the same thing when this is.</summary>
    private static string Bare(TextRun run) => TextJsonWriter.Of(new TextRun { Inline = run.Inline, Data = run.Data, Alt = run.Alt });

    /// <summary>One check: what the stored text had, and the errors found so far.</summary>
    private sealed class Checker(TextRules rules, FormattedText? stored, IReadOnlySet<TextTarget> known, TextKinds kinds)
    {
        private readonly List<TextError> _errors = [];
        private readonly HashSet<TextTarget> _led = TextWords.All(stored, kinds);
        private readonly HashSet<string> _inlines = [.. (stored?.Parts ?? []).SelectMany(TextForm.RunsOf).Where(r => r.Inline is not null).Select(Bare)];

        public List<TextError> Of(FormattedText text)
        {
            if (text == stored)
                return [];
            if (Whole(text) is { } alone)
                return [alone];

            // the first one of an id: a stored text has it once
            var before = (stored?.Parts ?? []).DistinctBy(p => p.Id, StringComparer.Ordinal).ToDictionary(p => p.Id, StringComparer.Ordinal);
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var stoodUnder = LevelsAbove();
            var level = 0;
            for (var i = 0; i < text.Parts.Count; i++)
            {
                var part = text.Parts[i];
                var above = level;
                level = TextForm.LevelOf(part.Kind, part.Level);
                if (!PartId().IsMatch(part.Id))
                {
                    Add($"parts[{i}]", TextErrors.PartIdCode);
                    continue;
                }

                if (!ids.Add(part.Id))
                    Add(part.Id, TextErrors.PartTwiceCode);
                var old = before.GetValueOrDefault(part.Id);
                var equal = old is not null && TextJsonWriter.Of(old) == TextJsonWriter.Of(part);
                // an equal part under the level it stood under is where it was, also when nobody ever checked it
                if (!(equal && stoodUnder[part.Id] == above) && Misplaced(part, old, above) is { } fitting)
                    Add(part.Id, TextErrors.LevelCode, fitting);
                if (equal)
                    continue;                                                  // only its place could have become wrong
                if (old is null || !IsNewer(old, kinds))
                    Part(part, old);
                else if (WithoutLevel(old) != WithoutLevel(part))
                    Add(part.Id, TextErrors.NewerPartCode);
            }

            var (images, wereImages) = (Images(text), Images(stored));
            if (images > Math.Max(TextLimits.MaxImages, wereImages))
                Add("", TextErrors.TooManyImagesCode, $"{images}/{TextLimits.MaxImages}");
            if (rules.Max is { } max && TextWords.Length(text) is var length && length > Math.Max(max, stored is null ? 0 : TextWords.Length(stored)))
                Add("", TextErrors.TooLongCode, $"{length}/{max}");
            return _errors;
        }

        /// <summary>For each stored part the level above it.</summary>
        private Dictionary<string, int> LevelsAbove()
        {
            var levels = new Dictionary<string, int>(StringComparer.Ordinal);
            var above = 0;
            foreach (var part in stored?.Parts ?? [])
            {
                levels.TryAdd(part.Id, above);
                above = TextForm.LevelOf(part.Kind, part.Level);
            }

            return levels;
        }

        /// <summary>The levels that would fit a part, when its own doesn't. An unknown kind may keep any it has; what follows it is judged by it.</summary>
        private string? Misplaced(TextPart part, TextPart? old, int above)
        {
            var item = TextForm.IsItem(part);
            if (item || TextForm.IsBuiltIn(part.Kind) || kinds.Block(part.Kind, out _))
                return Misplaced(part.Kind, item, part.Level, above);
            // nobody here knows whether it is an item: from none to one deeper than what stands above
            var most = Math.Min(above + 1, TextLimits.MaxLevel);
            return old is not null && old.Level != part.Level && (part.Level < 0 || part.Level > most) ? $"0..{most}" : null;
        }

        /// <summary>What makes every other question pointless, so it stands alone. Each limit is the larger one of the limit and what was stored: a long text can become shorter.</summary>
        private TextError? Whole(FormattedText text)
        {
            if (text.Version != FormattedText.CurrentVersion)
                return new("", TextErrors.VersionCode, $"{text.Version}");
            if (stored is not null && stored.Version != FormattedText.CurrentVersion)
                return new("", TextErrors.VersionCode, $"{stored.Version}");
            foreach (var name in (text.Unknown?.Keys ?? []).Concat(stored?.Unknown?.Keys ?? []).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))
                if (Beside(text, name) != Beside(stored, name))
                    return new("", TextErrors.BesideCode, Cut(name));
            if (text.Json.Length > Math.Max(TextLimits.MaxBytes, stored?.Json.Length ?? 0))
                return new("", TextErrors.TooLargeCode, $"{text.Json.Length}/{TextLimits.MaxBytes}");
            if (text.Parts.Count > Math.Max(TextLimits.MaxParts, stored?.Parts.Count ?? 0))
                return new("", TextErrors.TooManyPartsCode, $"{text.Parts.Count}/{TextLimits.MaxParts}");
            var fresh = TextWords.All(text, kinds).Count(t => !_led.Contains(t));
            return fresh > TextLimits.MaxNewTargets ? new("", TextErrors.TooManyTargetsCode, $"{fresh}/{TextLimits.MaxNewTargets}") : null;
        }

        private static string? Beside(FormattedText? text, string name) => text?.Unknown is { } unknown && unknown.TryGetValue(name, out var value) ? value.GetRawText() : null;

        private static int Images(FormattedText? text) => text?.Parts.Count(p => p.Image is not null) ?? 0;

        private static string WithoutLevel(TextPart part) => TextJsonWriter.Of(part.Kind == TextPartKinds.Heading ? part : part with { Level = 0 });

        /// <summary>The levels that would fit, when this one doesn't: an item is at most one deeper than what stands above, anything else belongs to it.</summary>
        private static string? Misplaced(string kind, bool item, int level, int above)
        {
            var at = kind == TextPartKinds.Heading ? 0 : level;
            var (least, most) = item ? (1, Math.Min(above + 1, TextLimits.MaxLevel)) : (0, kind == TextPartKinds.Heading ? 0 : above);
            return at < least || at > most ? $"{least}..{most}" : null;
        }

        private static bool Starts(string kind, int? start) => start is null || (kind == TextPartKinds.Number && start is >= 1 and <= TextLimits.MaxStart);

        private void Part(TextPart part, TextPart? was)
        {
            var own = kinds.Block(part.Kind, out var kind) ? kind : null;
            if (own is null && !TextForm.IsBuiltIn(part.Kind))
            {
                Add(part.Id, TextErrors.UnknownKindCode, Cut(part.Kind));
                return;
            }

            if (UnknownMember(part) is { } unknown)
                Add(part.Id, TextErrors.UnknownMemberCode, Cut(unknown));
            if (!Fits(part, own))
            {
                Add(part.Id, TextErrors.ShapeCode, part.Kind);
                return;
            }

            if (!Allowed(part, was))
                Add(part.Id, TextErrors.NotAllowedCode, part.Kind == TextPartKinds.Heading ? $"heading {part.Level}" : part.Kind);
            if (part.Kind == TextPartKinds.Image)
            {
                LooksUp(part.Id, new TextTarget(TextTarget.Image, part.Image!), TextErrors.ImageUnknownCode, part.Image!);
                if (part.Alt is { } alt && alt != was?.Alt)
                    Alt(part.Id, alt);
            }

            if (own is not null && !(was is not null && was.Kind == part.Kind && was.Alt == part.Alt && was.Data?.GetRawText() == part.Data?.GetRawText()))
                Data(part.Id, part.Data, part.Alt, own);
            var had = new Had(was);
            Style(part.Id, part.Style, had);
            foreach (var run in part.Runs ?? [])
                Run(part.Id, run, had);
            if (part.Kind == TextPartKinds.Table)
                Table(part, was, had);
        }

        /// <summary>Whether a part has the members of its kind, and only those.</summary>
        private static bool Fits(TextPart part, TextKind? own)
        {
            // a line: what an image and a table have isn't there
            var line = part is { Image: null, Width: null, Columns: null, Head: false, Rows: null };
            return part.Kind switch
            {
                TextPartKinds.Heading => line && part is { Level: >= 1 and <= 3, Runs: not null, Start: null, Style: null, Alt: null, Data: null },
                TextPartKinds.Paragraph or TextPartKinds.Bullet or TextPartKinds.Number => line && Starts(part.Kind, part.Start) && part is { Runs: not null, Alt: null, Data: null },
                TextPartKinds.Image => part is { Image: not null, Width: null or (>= 10 and <= 100), Start: null, Style: null, Runs: null, Columns: null, Head: false, Rows: null, Data: null }
                    && TargetId().IsMatch(part.Image),
                TextPartKinds.Table => part is { Columns: not null, Rows: not null, Start: null, Style: null, Runs: null, Image: null, Alt: null, Width: null, Data: null },
                _ => line && part is { Start: null, Style: null } && (own!.Place == TextKindPlace.Line ? part.Runs is not null : part is { Runs: null, Alt: not null }),
            };
        }

        private bool Allowed(TextPart part, TextPart? was) => part.Kind switch
        {
            TextPartKinds.Paragraph => true,
            TextPartKinds.Heading => rules.Headings.Contains(part.Level) || (was?.Kind == TextPartKinds.Heading && was.Level == part.Level),
            TextPartKinds.Bullet or TextPartKinds.Number => rules.Lists || was?.Kind is TextPartKinds.Bullet or TextPartKinds.Number,
            TextPartKinds.Image => rules.Images || was?.Kind == part.Kind,
            TextPartKinds.Table => rules.Tables || was?.Kind == part.Kind,
            _ => rules.Blocks.Contains(part.Kind) || was?.Kind == part.Kind,
        };

        private void LooksUp(string path, TextTarget target, string code, string detail)
        {
            // whole: who reads it must find out which one of two is meant
            if (!_led.Contains(target) && !known.Contains(target))
                Add(path, code, Cut(detail, 141));
        }

        private void Alt(string path, string alt)
        {
            if (alt.Length > TextLimits.MaxAlt)
                Add(path, TextErrors.AltTooLongCode, $"{alt.Length}/{TextLimits.MaxAlt}");
            if (TextLetters.Refused(alt, breaks: false) is { } character)
                Add(path, TextErrors.CharacterCode, character);
        }

        private void Data(string path, JsonElement? data, string? alt, TextKind kind)
        {
            var value = TextKinds.DataOf(data);
            var large = Encoding.UTF8.GetByteCount(value.GetRawText()) > TextLimits.MaxData ? "size" : null;
            if ((large ?? Wrong(value, 1) ?? kind.Check(value)) is { } wrong)
            {
                Add(path, TextErrors.DataCode, wrong);
                return;
            }

            if (alt is not null)
                Alt(path, alt);
            if (kind.AltOf(value) is { } words && words != (alt ?? ""))
                Add(path, TextErrors.AltCode);
            foreach (var target in kind.Targets(value))
                LooksUp(path, target, TextErrors.TargetUnknownCode, target.ToString());
        }

        /// <summary>What no kind's data may hold: too deep, a number the two sides write differently, a character nobody sees.</summary>
        private static string? Wrong(JsonElement value, int depth)
        {
            if (depth > TextLimits.MaxDataDepth)
                return "depth";
            return value.ValueKind switch
            {
                JsonValueKind.Number => TextJsonWriter.Exact(value) is null ? "number" : null,
                JsonValueKind.String => TextLetters.Refused(value.GetString()!, breaks: true) is null ? null : "text",
                JsonValueKind.Array => value.EnumerateArray().Select(Inside).FirstOrDefault(w => w is not null),
                JsonValueKind.Object => value.EnumerateObject().Select(m => TextLetters.Refused(m.Name, breaks: false) is null ? Inside(m.Value) : "text").FirstOrDefault(w => w is not null),
                _ => null,
            };

            string? Inside(JsonElement inner) => Wrong(inner, inner.ValueKind is JsonValueKind.Array or JsonValueKind.Object ? depth + 1 : depth);
        }

        private void Table(TextPart table, TextPart? was, Had had)
        {
            var (columns, rows) = (table.Columns!, table.Rows!);
            if (columns.Count > Math.Max(TextLimits.MaxColumns, was?.Columns?.Count ?? 0))
                Add(table.Id, TextErrors.TooManyColumnsCode, $"{columns.Count}/{TextLimits.MaxColumns}");
            else if (rows.Count > Math.Max(TextLimits.MaxRows, was?.Rows?.Count ?? 0))
                Add(table.Id, TextErrors.TooManyRowsCode, $"{rows.Count}/{TextLimits.MaxRows}");
            else if (!Usable(columns.Select(c => c.Id)))
                Add(table.Id, TextErrors.TableCode, "columns");
            else if (!Usable(rows.Select(r => r.Id)))
                Add(table.Id, TextErrors.TableCode, "rows");
            else if (rows.Any(r => r.Cells.Count != columns.Count))
                Add(table.Id, TextErrors.TableCode, "cells");
            else
                foreach (var row in rows)
                    for (var x = 0; x < columns.Count; x++)
                        Cell($"{table.Id}/{row.Id}/{columns[x].Id}", row.Cells[x], had);

            static bool Usable(IEnumerable<string> ids)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                return ids.All(id => PartId().IsMatch(id) && seen.Add(id)) && seen.Count > 0;
            }
        }

        private void Cell(string path, TextCell cell, Had had)
        {
            var level = 0;
            foreach (var line in cell.Lines)
            {
                if (line.Kind is not (TextPartKinds.Paragraph or TextPartKinds.Bullet or TextPartKinds.Number) || !Starts(line.Kind, line.Start))
                {
                    Add(path, TextErrors.ShapeCode, "line");
                    return;
                }

                var item = line.Kind != TextPartKinds.Paragraph;
                if (Misplaced(line.Kind, item, line.Level, level) is { } fitting)
                    Add(path, TextErrors.LevelCode, fitting);
                level = TextForm.LevelOf(line.Kind, line.Level);
                if (item && !rules.Lists && !had.Lists)
                    Add(path, TextErrors.NotAllowedCode, line.Kind);
                Style(path, line.Style, had);
                foreach (var run in line.Runs)
                    Run(path, run, had);
            }
        }

        private void Style(string path, string? style, Had had)
        {
            if (style is not null && !rules.ParagraphStyles.Contains(style) && !had.Styles.Contains(style))
                Add(path, TextErrors.StyleNotAllowedCode, Cut(style));
        }

        private void Run(string path, TextRun run, Had had)
        {
            if (!Fits(run))
            {
                Add(path, TextErrors.ShapeCode, "run");
                return;
            }

            if (run.Text is { } text && TextLetters.Refused(text, breaks: true) is { } character)
                Add(path, TextErrors.CharacterCode, character);
            if (run.Bold && !rules.Bold && !had.Bold)
                Add(path, TextErrors.NotAllowedCode, "bold");
            if (run.Italic && !rules.Italic && !had.Italic)
                Add(path, TextErrors.NotAllowedCode, "italic");
            if (run.Style is { } style && !rules.TextStyles.Contains(style) && !had.TextStyles.Contains(style))
                Add(path, TextErrors.StyleNotAllowedCode, Cut(style));
            if (run.Link is { } link && !had.Links.Contains(link))
            {
                if (!rules.WebLinks)
                    Add(path, TextErrors.NotAllowedCode, "link");
                else if (!IsAddress(link))
                    Add(path, TextErrors.AddressCode, Cut(link));
            }

            if (run.Target is { } kind && new TextTarget(kind, run.Id!) is var target && !had.Targets.Contains(target))
            {
                if (!rules.Targets.Contains(kind))
                    Add(path, TextErrors.NotAllowedCode, kind);
                else
                    LooksUp(path, target, TextErrors.TargetUnknownCode, target.ToString());
            }

            if (run.Inline is not null)
                Inline(path, run, had);
        }

        /// <summary>Exactly one of text, target and own inline, with what belongs to it.</summary>
        private static bool Fits(TextRun run) => run switch
        {
            { Text: not null } => run is { Target: null, Id: null, Inline: null, Data: null, Alt: null },
            { Target: not null } => run is { Id: not null, Inline: null, Data: null, Alt: null, Link: null }
                && run.Target != TextTarget.Image && TargetKind().IsMatch(run.Target) && TargetId().IsMatch(run.Id),
            _ => run is { Inline: not null, Alt: not null, Id: null, Link: null },
        };

        private void Inline(string path, TextRun run, Had had)
        {
            // an equal one was stored: it may stand anywhere in the text
            var stays = _inlines.Contains(Bare(run));
            if (!kinds.Inline(run.Inline!, out var own))
            {
                if (!stays)
                    Add(path, TextErrors.UnknownKindCode, Cut(run.Inline!));
                return;
            }

            if (!rules.Inlines.Contains(run.Inline!) && !had.Inlines.Contains(run.Inline!))
                Add(path, TextErrors.NotAllowedCode, run.Inline);
            if (!stays)
                Data(path, run.Data, run.Alt, own);
        }

        private void Add(string path, string code, string? detail = null)
        {
            var error = new TextError(path, code, detail);
            if (_errors.Count < TextLimits.MaxErrors && !_errors.Contains(error))
                _errors.Add(error);
        }
    }

    /// <summary>What the stored part with this id had: the changed one may go on using it. How often isn't counted, or an old table couldn't get a row.</summary>
    private sealed class Had
    {
        public Had(TextPart? was)
        {
            if (was is null)
                return;
            if (was.Style is not null)
                Styles.Add(was.Style);
            foreach (var line in TextForm.LinesOf(was))
            {
                Lists |= line.Kind != TextPartKinds.Paragraph;
                if (line.Style is not null)
                    Styles.Add(line.Style);
            }

            foreach (var run in TextForm.RunsOf(was))
            {
                Bold |= run.Bold;
                Italic |= run.Italic;
                if (run.Style is not null)
                    TextStyles.Add(run.Style);
                if (run.Link is not null)
                    Links.Add(run.Link);
                if (run is { Target: not null, Id: not null })
                    Targets.Add(new TextTarget(run.Target, run.Id));
                if (run.Inline is not null)
                    Inlines.Add(run.Inline);
            }
        }

        public bool Lists { get; }
        public bool Bold { get; }
        public bool Italic { get; }
        public HashSet<string> Styles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> TextStyles { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Links { get; } = new(StringComparer.Ordinal);
        public HashSet<TextTarget> Targets { get; } = [];
        public HashSet<string> Inlines { get; } = new(StringComparer.Ordinal);
    }
}
