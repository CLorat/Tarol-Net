namespace Tarol.Files;

/// <summary>
/// Marks a <see cref="FileRef"/> member of a change input as a file the request carries (files.md FI-2, step FI-B): the
/// generated endpoint reads it from a <c>multipart/form-data</c> part named like the member, checks it against these rules and
/// stores it before the change runs. A <see cref="FileRef"/> member without it does not compile (TWEB008): a file reference
/// never comes from the request's JSON.
/// </summary>
[AttributeUsage(AttributeTargets.Parameter | AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class FileAttribute : Attribute
{
    /// <summary>The accepted media types, each one of <see cref="FileTypes.Known"/> (e.g. <see cref="FileTypes.Jpeg"/>); required.</summary>
    public string[] Types { get; init; } = [];

    /// <summary>The largest file accepted, in bytes; at least 1 (default <see cref="FileRules.DefaultMaxBytes"/>).</summary>
    public long MaxBytes { get; init; } = FileRules.DefaultMaxBytes;
}
