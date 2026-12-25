---
name: tarol-operation-endpoints
description: >-
  Use when an HTTP entry neither changes an aggregate nor reads stored data: calling another system (an AI service, a price
  service), making a document (PDF, export), a preview or trial calculation. Covers IOperation<TInput, TResult>,
  IOperation<TInput>, FileAnswer, [Read] ids, query parameters on GET, Raises and Produces, fixing TWEB002/TWEB003/TWEB009 on an
  operation. Do not hand-write MapGet/MapPost lambdas for these, do not put a change or a list into an operation.
---
# Tarol.Changes.AspNetCore: operations

## Which entry

| The request … | Write |
|---|---|
| changes an aggregate | a change (`IChange<T>`, `ICreation<T>`; skill `tarol-changes`) |
| reads one aggregate / a list | a view / an `IQuery<TRow>` (skills `tarol-endpoints`, `tarol-list-endpoints`) |
| serves a stored file | `IFileView<TAggregate, TSelf>` (skill `tarol-file-endpoints`) |
| does anything else: calls out, computes, makes a document | **an operation** |

## Rules

1. **`[Endpoint("POST …")]` goes on the class** that implements `IOperation<TInput, TResult>` (answer: 200 with JSON),
   `IOperation<TInput, FileAnswer>` (a file made on the fly) or `IOperation<TInput>` (204). The input is its own public
   record; one operation per input. `app.MapChanges()` maps it with the other entries.
2. **The input binds like a change's**: route members, the JSON body, `IValidatable` rules, every problem at once (400). Rules run
   only when the input is a `partial record … : IValidatable`; without it `Run` gets unchecked values (TWEB009 warns). On
   `GET` the members outside the route are query parameters: an id, a text, a number, a `bool`, a date or time, an enum by its
   name, a value object of one of these; no lists or records (TWEB003: use `POST`).
3. **Grant the input**: `roles.Role("admin").May<DraftQuote>()`. Without a grant every call is 403 (the startup check warns).
   There is no aggregate, so row rules do not run for the operation itself. The grant is checked before the body is read:
   a caller without it gets 403, never the field errors.
4. **`[Read] Id<T>` loads before `Run`**: the caller must be allowed to read it (`May<Read<T>>()` and its row rules; 403), a
   missing one or another tenant's is 404. `context.Read<T>()` returns it. Anything else: `IAggregateReader` in the constructor.
5. **Services come through the constructor** (one public constructor), from the request's scope. A required one that is not
   registered stops the host at startup; make the parameter nullable when the operation can answer without it.
6. **Refuse with `Error`s**, never exceptions: another system that does not answer is `Error.Unavailable("Ai.Unavailable")` (503).
   Codes written as constants in the class are in the OpenAPI document; name the others in `[Endpoint(…, Raises = ["…"])]`.
   An undeclared code is answered and logged (event 1006).
7. **It changes nothing by itself.** To change an aggregate, run a change through the injected `ChangePipeline` with
   `context.Operation`. There is no idempotency: a repeated request runs again, so let `GET` have no effects, and let a
   `POST` that must not run twice be a change (with an effect, skill `tarol-messaging`) instead.
8. **JSON context**: list the input (unless `GET`) and the answer's type (TPRM035); not `FileAnswer`.

## Example

```csharp
public sealed partial record DraftQuote([Read] Id<Order> Order, Quantity Pieces, string? Wish = null) : IValidatable;

public sealed record Quote(string Text, int Pieces);

public interface IWriter { Task<string?> Write(string prompt, CancellationToken cancellationToken); }

[Endpoint("POST /orders/{order}/quote-draft", Policy = "orders:write")]
public sealed class DraftQuoteOperation(IWriter? writer) : IOperation<DraftQuote, Quote>
{
    public async Task<Result<Quote>> Run(DraftQuote input, ChangeContext context, CancellationToken cancellationToken)
    {
        var order = context.Read<Order>();                          // loaded and authorized
        if (writer is null || await writer.Write($"{order.Id} {input.Wish}", cancellationToken) is not { } text)
            return Error.Unavailable("Writer.Unavailable");
        return new Quote(text, input.Pieces.Value);
    }
}

public sealed record OrderSheet([Read] Id<Order> Order, bool Prices = false);

[Endpoint("GET /orders/{order}/sheet", Policy = "orders:read", Produces = "application/pdf")]   // ?prices=true
public sealed class OrderSheetOperation : IOperation<OrderSheet, FileAnswer>
{
    public Task<Result<FileAnswer>> Run(OrderSheet input, ChangeContext context, CancellationToken cancellationToken)
        => Task.FromResult<Result<FileAnswer>>(new FileAnswer(Draw(context.Read<Order>(), input.Prices), "order.pdf"));

    private static byte[] Draw(Order order, bool prices) => [];
}
```

`FileAnswer` downloads (`Content-Disposition: attachment`) unless `Inline = true`; `ContentType` overrides `Produces`. A `GET`
has an `ETag` by content and answers 304, after the operation has run.

## Common mistakes

| Mistake | What you get |
|---|---|
| `[Endpoint]` on the input record | TWEB002: it implements neither `IChange<T>` … nor `IOperation<TInput, TResult>` |
| a change as the input | TWEB002: put `[Endpoint]` on the change |
| `Anonymous`, `Capability`, `Restricted`, `Sensitive` | TWEB002: an operation is granted by role |
| an input with value objects that is not `IValidatable` | TWEB009 (warning): `Run` gets values nothing checked |
| a list or a record on `GET` | TWEB003: use `POST` |
| a `[File]` member | TWEB002: a file is stored with the change that refers to it |
| the service is not registered | `InvalidOperationException` from `MapChanges` naming operation and service |
| returning an aggregate, or a read aggregate's personal data to a role that may not read it | nothing stops you: answer a record of what the caller needs |

Native AOT: the generated code calls the constructor directly; no reflection.
