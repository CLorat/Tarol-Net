namespace Tarol.Files;

/// <summary>
/// How many uploads one process takes at once (<see cref="FilesTarolBuilderExtensions.LimitUploads"/>). An upload is received into an encrypted temporary
/// file first, however slow its sender is, and costs about 250 KiB of memory meanwhile. Only pictures that are cleaned or measured
/// (<see cref="FileRules.Picture"/>, files with a scope) are then held in memory whole, twice, <see cref="MaxCleaning"/> at a time.
/// The defaults fit a container of 256 MB and pictures of 10 MiB, as long as there is a directory to write to.
/// </summary>
public sealed class UploadOptions
{
    /// <summary>
    /// The most uploads received at once (default 32); the next ones wait. Each holds at most <see cref="FileRules.MaxBytes"/> in the temporary directory, so this times
    /// that is the space it needs, 320 MiB with the defaults.
    /// </summary>
    public int MaxReceiving { get; set; } = 32;

    /// <summary>
    /// The most uploads of one caller received at once (default 16); its next ones wait, and nobody else's do for them. So one caller who sends slowly can't keep the others
    /// out; an anonymous caller is one per tenant.
    /// </summary>
    public int MaxReceivingPerCaller { get; set; } = 16;

    /// <summary>The most pictures read into memory and cleaned at once (default 1; one of 10 MiB takes about 0.05 s and 20 MiB of memory, which the next one uses again).</summary>
    public int MaxCleaning { get; set; } = 1;

    /// <summary>The most uploads that wait to be received (default 64); one more is refused at once with <see cref="FileErrors.Busy"/>. 0: none waits.</summary>
    public int MaxWaiting { get; set; } = 64;

    /// <summary>How long an upload waits to be received (default 10 seconds), before anything of it is read; then it is refused with <see cref="FileErrors.Busy"/>.</summary>
    public TimeSpan MaxWait { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The directory of the temporary files; <see langword="null"/> (the default) for the system's (<see cref="Path.GetTempPath"/>). One that is named here has to be there and
    /// writable, else the host doesn't start. Where the system's can't be written (a container whose file system is read-only), uploads are held in memory instead, with a
    /// warning in the log: then only as many are received at once as a quarter of the memory holds (by <see cref="FileRules.MaxBytes"/>; four of 10 MiB in a container of 256 MB), and slow
    /// senders do keep others out. Mount a directory and name it here. One in memory (<c>tmpfs</c>) counts as the container's memory.
    /// </summary>
    public string? Directory { get; set; }

    internal void Check()
    {
        if (MaxReceiving < 1 || MaxReceivingPerCaller < 1 || MaxCleaning < 1 || MaxWaiting < 0 || MaxWait < TimeSpan.Zero || MaxWait.TotalMilliseconds > int.MaxValue)
            throw new InvalidOperationException($"UploadOptions: {nameof(MaxReceiving)}, {nameof(MaxReceivingPerCaller)} and {nameof(MaxCleaning)} must be at least 1, {nameof(MaxWaiting)} and {nameof(MaxWait)} not negative, and {nameof(MaxWait)} at most 24 days.");
    }
}
