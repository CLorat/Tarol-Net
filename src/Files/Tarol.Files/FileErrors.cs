using Tarol.Results;

namespace Tarol.Files;

/// <summary>
/// The refusals of <see cref="IFileStore.Put"/>. The content refusals are <see cref="Invalid"/> with one field error whose field is
/// empty (the endpoint sets the member's path); a tenant whose keys are erased is a conflict.
/// </summary>
public static class FileErrors
{
    /// <summary>The code of an empty content.</summary>
    public const string EmptyCode = "File.Empty";

    /// <summary>The code of a content larger than <see cref="FileRules.MaxBytes"/>.</summary>
    public const string TooLargeCode = "File.TooLarge";

    /// <summary>The code of a content whose sniffed type the rules don't accept (or that is no known type).</summary>
    public const string TypeNotAllowedCode = "File.TypeNotAllowed";

    /// <summary>The code of a declared type that disagrees with the sniffed one.</summary>
    public const string TypeMismatchCode = "File.TypeMismatch";

    /// <summary>The code of a picture whose file is cut, damaged or not built as its kind (<see cref="FileRules.Picture"/>).</summary>
    public const string PictureBrokenCode = "File.PictureBroken";

    /// <summary>The code of a picture with more than <see cref="PictureRules.MaxPixels"/>.</summary>
    public const string TooManyPixelsCode = "File.TooManyPixels";

    /// <summary>The code of <see cref="NotUsable"/>.</summary>
    public const string NotUsableCode = "File.NotUsable";

    /// <summary>The code of <see cref="NoUploader"/>.</summary>
    public const string NoUploaderCode = "File.NoUploader";

    /// <summary>The code of <see cref="TenantErased"/>.</summary>
    public const string TenantErasedCode = "File.TenantErased";

    /// <summary>The code of <see cref="Busy"/>.</summary>
    public const string BusyCode = "File.Busy";

    /// <summary>The code of a file that is not there: a view whose aggregate refers to none, or whose content is gone (404).</summary>
    public const string NotFoundCode = "File.NotFound";

    /// <summary>The content is empty.</summary>
    /// <returns>The violation.</returns>
    public static Invalid Empty() => One(EmptyCode, "the file is empty");

    /// <summary>The content is larger than allowed.</summary>
    /// <param name="maxBytes">The limit.</param>
    /// <returns>The violation.</returns>
    public static Invalid TooLarge(long maxBytes) => One(TooLargeCode, $"the file is larger than {maxBytes} bytes");

    /// <summary>The content's type is not accepted.</summary>
    /// <param name="sniffed">The sniffed type, <see langword="null"/> when it is unknown.</param>
    /// <param name="allowed">The accepted types.</param>
    /// <returns>The violation.</returns>
    public static Invalid TypeNotAllowed(string? sniffed, IReadOnlyList<string> allowed) =>
        One(TypeNotAllowedCode, $"the file is {sniffed ?? "of an unknown type"}; accepted: {string.Join(", ", allowed)}");

    /// <summary>The declared type disagrees with the content.</summary>
    /// <param name="declared">The declared type.</param>
    /// <param name="sniffed">The sniffed type.</param>
    /// <returns>The violation.</returns>
    public static Invalid TypeMismatch(string declared, string sniffed) => One(TypeMismatchCode, $"the file is declared {declared} but is {sniffed}");

    /// <summary>The picture's file can't be read as its kind.</summary>
    /// <returns>The violation.</returns>
    public static Invalid PictureBroken() => One(PictureBrokenCode, "the picture's file is cut or damaged");

    /// <summary>The picture names more pixels than allowed.</summary>
    /// <param name="maxPixels">The limit.</param>
    /// <returns>The violation.</returns>
    public static Invalid TooManyPixels(long maxPixels) => One(TooManyPixelsCode, $"the picture has more than {maxPixels} pixels");

    /// <summary>
    /// A commit names a file of a scope (<see cref="FilesServiceCollectionExtensions.KeepFiles"/>) that isn't there, has expired, is of another
    /// scope, or is somebody else's upload that was never kept (409): one answer for all of them.
    /// </summary>
    /// <returns>The error.</returns>
    public static Error NotUsable() => Error.Conflict(NotUsableCode, "a file is not there any more or can't be used here");

    /// <summary>A file with a scope needs an uploader: an anonymous caller is none (403).</summary>
    /// <returns>The error.</returns>
    public static Error NoUploader() => Error.Forbidden(NoUploaderCode, "only a known caller uploads a file");

    /// <summary>The tenant's keys are erased: no new file is stored for it (409).</summary>
    /// <returns>The error.</returns>
    public static Error TenantErased() => Error.Conflict(TenantErasedCode, "the tenant's keys are erased");

    /// <summary>
    /// Too many uploads at once (<see cref="UploadOptions"/>): nothing of this one was read or stored, and the same request again in a few seconds may pass (503; the
    /// endpoints of Tarol.Changes.AspNetCore add <c>Retry-After</c>).
    /// </summary>
    /// <returns>The error.</returns>
    public static Error Busy() => Error.Unavailable(BusyCode, "too many files are being received: try again in a few seconds");

    /// <summary>No file: the aggregate refers to none, or its content is gone or unreadable (404).</summary>
    /// <param name="detail">What was asked for.</param>
    /// <returns>The error.</returns>
    public static Error NotFound(string? detail = null) => Error.NotFound(NotFoundCode, detail);

    private static Invalid One(string code, string detail) => new([new FieldError("", code, detail)]);
}
