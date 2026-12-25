using System.ComponentModel;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Tarol.Primitives;
using Tarol.Results;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Changes.AspNetCore;

/// <summary>
/// An entry that is neither a change nor a read of stored data (Tarol-Language N-47, D-75): calling another system, making a
/// document, trying something out. <c>[Endpoint("POST …")]</c> goes on the class; the input is bound and validated like a
/// change's (on <c>GET</c>, the members outside the route are query parameters), granted with <c>May&lt;TInput&gt;()</c>, and
/// its <c>[Read]</c> ids are loaded and authorized (<c>Read&lt;T&gt;</c>, 404 when missing) before <see cref="Run"/>. The class is
/// made per request, its constructor's parameters are the request's services.
/// </summary>
/// <remarks>
/// The input's value rules run only when it is a <c>partial record … : IValidatable</c>; an input with rules that is not is TWEB009.
/// It changes nothing by itself: to change an aggregate, run a change through the <see cref="ChangePipeline"/> with
/// <see cref="ChangeContext.Operation"/>. It has no idempotency of its own: the same request twice runs twice.
/// </remarks>
/// <typeparam name="TInput">The input, a record.</typeparam>
/// <typeparam name="TResult">The answer (200): a type of the application's JSON context, or <see cref="FileAnswer"/> for a file.</typeparam>
public interface IOperation<TInput, TResult>
    where TResult : notnull
{
    /// <summary>Runs the operation.</summary>
    /// <param name="input">The bound input; valid when it is <see cref="IValidatable"/> (TWEB009 reports one with rules that is not).</param>
    /// <param name="context">Who asks and when; <c>context.Read&lt;T&gt;()</c> is the loaded aggregate of a <c>[Read]</c> member.</param>
    /// <param name="cancellationToken">The request's abort.</param>
    /// <returns>The answer, or the refusal (problem details with its code).</returns>
    Task<Result<TResult>> Run(TInput input, ChangeContext context, CancellationToken cancellationToken);
}

/// <summary>An operation without an answer (204): see <see cref="IOperation{TInput, TResult}"/>.</summary>
/// <typeparam name="TInput">The input, a record.</typeparam>
public interface IOperation<TInput>
{
    /// <summary>Runs the operation.</summary>
    /// <param name="input">The bound input; valid when it is <see cref="IValidatable"/> (TWEB009 reports one with rules that is not).</param>
    /// <param name="context">Who asks and when; <c>context.Read&lt;T&gt;()</c> is the loaded aggregate of a <c>[Read]</c> member.</param>
    /// <param name="cancellationToken">The request's abort.</param>
    /// <returns>Success, or the refusal (problem details with its code).</returns>
    Task<Result> Run(TInput input, ChangeContext context, CancellationToken cancellationToken);
}

/// <summary>
/// A file an operation makes on the fly (a PDF, an export); a stored file is a file view's (<see cref="IFileView{TAggregate, TSelf}"/>).
/// Its content type is the entry's <see cref="EndpointAttribute.Produces"/> unless <see cref="ContentType"/> says otherwise.
/// </summary>
/// <param name="Content">The bytes.</param>
/// <param name="Name">The name the browser saves it under, e.g. <c>report.pdf</c>.</param>
public sealed record FileAnswer(ReadOnlyMemory<byte> Content, string? Name = null)
{
    /// <summary>The content type, when it differs from the entry's <see cref="EndpointAttribute.Produces"/>.</summary>
    public string? ContentType { get; init; }

    /// <summary>Shown in the browser (<c>Content-Disposition: inline</c>) instead of downloaded.</summary>
    public bool Inline { get; init; }
}

/// <summary>One authorized run of an operation: its context and the aggregates read for it. Made by generated code.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class OperationRequest
{
    private readonly ChangeEndpoints _web;
    private readonly HttpContext _http;
    private readonly ClaimsPrincipal _principal;
    private readonly ChangeContext _context;
    private Dictionary<string, object>? _reads;

    internal OperationRequest(ChangeEndpoints web, HttpContext http, ClaimsPrincipal principal, ChangeContext context)
        => (_web, _http, _principal, _context) = (web, http, principal, context);

    /// <summary>What the operation gets: who asks, the time, the read aggregates.</summary>
    public ChangeContext Context => _reads is null ? _context : _context with { Reads = new Reads(_reads) };

    /// <summary>Loads and authorizes the aggregate of a <c>[Read]</c> member; no id reads nothing.</summary>
    /// <typeparam name="T">The aggregate.</typeparam>
    /// <param name="member">The input member.</param>
    /// <param name="id">Its value.</param>
    /// <param name="optional">Whether a missing aggregate is left out instead of 404 (<c>[Read(Optional = true)]</c>).</param>
    /// <returns><see langword="false"/> when the answer is written (404, or 403 of the read grant).</returns>
    public async ValueTask<bool> Read<T>(string member, Id<T>? id, bool optional = false)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        if (id is not { } asked)
            return true;
        var read = await _web.ReadFor(asked, _context, _principal, _http.RequestAborted).ConfigureAwait(false);
        if (read.TryGetValue(out T? aggregate))
        {
            (_reads ??= new(StringComparer.Ordinal))[member] = aggregate;
            return true;
        }
        if (!read.TryGetValue(out Violation? refused) || (optional && refused is Error { Type: ErrorType.NotFound }))
            return true;
        await _web.Problem(_http, refused).ConfigureAwait(false);
        return false;
    }
}

public sealed partial class ChangeEndpoints
{
    /// <summary>The default <see cref="FileAnswer.ContentType"/> of an operation that declares none.</summary>
    private const string AnyFile = "application/octet-stream";

    /// <summary>
    /// Refuses a change or operation before its input is read when nothing could grant it to the caller (WS-26): no grant of the
    /// caller's roles names it and no row rule covers it (<see cref="IChangeAuthorization.MayBeGrantedTo"/>), so a caller without
    /// the grant learns nothing from the binder or the input's rules. Called by generated code, first.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="intent">The entry's input type.</param>
    /// <returns><see langword="false"/> when the answer is written (401, 403, or the edge's refusal).</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public ValueTask<bool> Enter(HttpContext http, Type intent)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(intent);
        return _authorization.MayBeGrantedTo(intent, http.User ?? NoOne) is false ? Refuse(http, intent) : new(true);
    }

    private async ValueTask<bool> Refuse(HttpContext http, Type intent)
    {
        var (operation, options, refused) = Edge(http);
        if (refused is null
            && !(await _authorization.CheckEntry(intent, new ChangeContext(operation, _time.GetUtcNow()), options.Principal ?? NoOne, http.RequestAborted)
                .ConfigureAwait(false)).TryGetValue(out refused))
            return true;
        await Problem(http, refused).ConfigureAwait(false);
        return false;
    }

    /// <summary>Starts an operation (N-47): the edge, the role map's <c>May&lt;TInput&gt;</c>, then the input's rules. Called by generated code.</summary>
    /// <typeparam name="TInput">The input.</typeparam>
    /// <param name="http">The request.</param>
    /// <param name="input">The bound input.</param>
    /// <returns>The run, or <see langword="null"/> when the answer is written (400, 401, 403, 404).</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async ValueTask<OperationRequest?> Operation<TInput>(HttpContext http, TInput input)
        where TInput : notnull
    {
        ArgumentNullException.ThrowIfNull(http);
        var (operation, options, refused) = Edge(http);
        var context = new ChangeContext(operation, _time.GetUtcNow()) { Confirmations = options.Confirmed };
        var principal = options.Principal ?? NoOne;
        // the grant before the input's rules (WS-26): a caller without it gets 403, never the field errors
        if (refused is null
            && (await _authorization.CheckOperation(input, context, principal, http.RequestAborted).ConfigureAwait(false)).TryGetValue(out Violation? denied))
            refused = denied;
        if (refused is null && input is IValidatable validatable)
        {
            var errors = default(ValidationErrors);
            validatable.Validate(ref errors);
            refused = errors.ToInvalid();
        }
        if (refused is null)
            return new OperationRequest(this, http, principal, context);
        await Problem(http, refused).ConfigureAwait(false);
        return null;
    }

    internal async ValueTask<Result<T>> ReadFor<T>(Id<T> id, ChangeContext context, ClaimsPrincipal principal, CancellationToken cancellationToken)
        where T : AggregateRoot<T>, IAggregateRoot<T>
    {
        if (!(await Reader.Load(id, context.Operation, cancellationToken).ConfigureAwait(false)).TryGetValue(out T? aggregate))
            return Error.NotFound($"{typeof(T).Name}.NotFound", id.ToString());
        var allowed = await _authorization.Check(Tarol.Security.Read<T>.Instance, aggregate, context, principal, cancellationToken).ConfigureAwait(false);
        return allowed.TryGetValue(out Violation? denied) ? denied : aggregate;
    }

    /// <summary>Answers an operation: 200 with the value as JSON (a <c>GET</c> with an <c>ETag</c> by content and 304), or the problem.</summary>
    /// <typeparam name="TResult">The answer's type.</typeparam>
    /// <param name="http">The request.</param>
    /// <param name="result">What the operation returned.</param>
    /// <returns>The write.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async Task Answer<TResult>(HttpContext http, Result<TResult> result)
        where TResult : notnull
    {
        ArgumentNullException.ThrowIfNull(http);
        if (await Refused(http, result.ToResult()).ConfigureAwait(false))
            return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(result.GetValueOrThrow(), Json.GetTypeInfo<TResult>());
        await Made(http, bytes, "application/json").ConfigureAwait(false);
    }

    /// <summary>Answers an operation without a value: 204, or the problem.</summary>
    /// <param name="http">The request.</param>
    /// <param name="result">What the operation returned.</param>
    /// <returns>The write.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async Task Answer(HttpContext http, Result result)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (!await Refused(http, result).ConfigureAwait(false))
            http.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    /// <summary>
    /// Answers an operation that makes a file: 200 with its bytes, <c>Content-Disposition</c> <c>attachment</c> (or <c>inline</c>) with
    /// its name, <c>nosniff</c> and a sandbox; or the problem.
    /// </summary>
    /// <param name="http">The request.</param>
    /// <param name="result">What the operation returned.</param>
    /// <param name="contentType">The entry's <see cref="EndpointAttribute.Produces"/>.</param>
    /// <returns>The write.</returns>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public async Task AnswerFile(HttpContext http, Result<FileAnswer> result, string? contentType)
    {
        ArgumentNullException.ThrowIfNull(http);
        if (await Refused(http, result.ToResult()).ConfigureAwait(false))
            return;
        var file = result.GetValueOrThrow();
        var disposition = new ContentDispositionHeaderValue(file.Inline ? "inline" : "attachment");
        if (file.Name is { Length: > 0 } name)
            disposition.SetHttpFileName(name);
        var headers = http.Response.Headers;
        headers.ContentDisposition = disposition.ToString();
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "sandbox";
        await Made(http, file.Content, file.ContentType ?? contentType ?? AnyFile).ConfigureAwait(false);
    }

    // a GET may be asked again: its ETag is the content's hash, never a version (what it is made of is the operation's own)
    private static async Task Made(HttpContext http, ReadOnlyMemory<byte> bytes, string contentType)
    {
        CacheHeaders.Apply(http);
        if (HttpMethods.IsGet(http.Request.Method))
        {
            var etag = "\"" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes.Span).AsSpan(0, 16)) + "\"";
            http.Response.Headers.ETag = etag;
            if (EntityTags.Matches(http.Request.Headers.IfNoneMatch, etag))
            {
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
        }
        http.Response.StatusCode = StatusCodes.Status200OK;
        http.Response.ContentType = contentType;
        http.Response.ContentLength = bytes.Length;
        await http.Response.Body.WriteAsync(bytes, http.RequestAborted).ConfigureAwait(false);
    }

    private async ValueTask<bool> Refused(HttpContext http, Result result)
    {
        if (!result.TryGetValue(out Violation? refused))
            return false;
        // a code the entry does not declare is answered anyway, and logged: the document and its clients do not know it
        if (refused is Error error && http.GetEndpoint()?.Metadata.GetMetadata<TarolEndpointMetadata>() is { } entry
            && !entry.Errors.Contains(error.Code, StringComparer.Ordinal)
            && http.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("Tarol.Changes.AspNetCore.Operations") is { } log)
            LogUndeclared(log, entry.Input.Name, error.Code);
        await Problem(http, refused).ConfigureAwait(false);
        return true;
    }

    [LoggerMessage(EventId = 1006, Level = LogLevel.Warning, Message = "The operation {Operation} answered the code {Code}, which it does not declare (Raises)")]
    private static partial void LogUndeclared(ILogger logger, string operation, string code);

    /// <summary>Fails at startup when a service an operation's constructor needs is not registered. Called by generated code.</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="entry">The operation, for the message.</param>
    /// <param name="needed">The constructor's parameter types.</param>
    /// <exception cref="InvalidOperationException">One is not registered.</exception>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public static void RequireServices(IServiceProvider services, string entry, params Type[] needed)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(needed);
        if (services.GetService<IServiceProviderIsService>() is not { } known)
            return;
        foreach (var type in needed)
            if (!known.IsService(type))
                throw new InvalidOperationException($"The operation {entry} needs {Name(type)}, which is not registered: add it to the services, or make the constructor's parameter nullable when the operation runs without it.");
    }
}
