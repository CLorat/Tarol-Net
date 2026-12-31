using System.Security.Cryptography;

namespace Tarol.RichText;

/// <summary>Ids for what came without one: from an assistant, an import, a test.</summary>
internal static class TextIds
{
    private const string Characters = "abcdefghijklmnopqrstuvwxyz0123456789";
    private const int Length = 10;

    public static IReadOnlyList<TextPart> Fill(IReadOnlyList<TextPart> parts)
    {
        if (parts.All(p => p.Id.Length > 0 && (p.Columns ?? []).All(c => c.Id.Length > 0) && (p.Rows ?? []).All(r => r.Id.Length > 0)))
            return parts;
        var taken = parts.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. parts.Select(p =>
            {
                var inTable = (p.Columns ?? []).Select(c => c.Id).Concat((p.Rows ?? []).Select(r => r.Id)).ToHashSet(StringComparer.Ordinal);
                return p with
                {
                    Id = Or(p.Id, taken),
                    Columns = p.Columns is null ? null : [.. p.Columns.Select(c => c with { Id = Or(c.Id, inTable) })],
                    Rows = p.Rows is null ? null : [.. p.Rows.Select(r => r with { Id = Or(r.Id, inTable) })],
                };
            }),
        ];
    }

    private static string Or(string id, HashSet<string> taken)
    {
        while (id.Length == 0)
        {
            var made = RandomNumberGenerator.GetString(Characters, Length);
            if (taken.Add(made))
                id = made;
        }

        return id;
    }
}
