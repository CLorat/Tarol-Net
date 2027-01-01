namespace Tarol.Files;

/// <summary>When uploads no event has kept are deleted (<see cref="FilesTarolBuilderExtensions.AddScopedFiles"/>).</summary>
public sealed class ScopedFileOptions
{
    /// <summary>After which time an upload no event has kept is deleted (default 7 days), on the application's clock. Longer than a draft lives.</summary>
    public TimeSpan Expiry { get; set; } = TimeSpan.FromDays(7);

    /// <summary>How often expired uploads are looked for (default every hour; the first time when the host starts).</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    /// <summary>The most files one statement deletes (default 1000); a run repeats until fewer are deleted.</summary>
    public int Batch { get; set; } = 1000;

    internal void Check()
    {
        if (Expiry <= TimeSpan.Zero || Interval <= TimeSpan.Zero || Batch < 1)
            throw new InvalidOperationException("ScopedFileOptions: Expiry and Interval must be positive and Batch at least 1.");
    }
}
