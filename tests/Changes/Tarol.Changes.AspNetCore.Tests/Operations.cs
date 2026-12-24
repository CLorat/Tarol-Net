using System.Text;
using System.Text.Json.Serialization;
using Tarol.Results;
using Tarol.StronglyTypedId;
using Tarol.Validations;

namespace Tarol.Changes.AspNetCore.Tests;

// Operations (Tarol-Language N-47): entries that are neither a change nor a read of stored data.

/// <summary>Another system: what a lot is worth.</summary>
public sealed class Appraiser
{
    public bool Down { get; set; }

    public int Calls { get; private set; }

    public decimal? Worth(string title)
    {
        Calls++;
        return Down ? null : title.Length * 100;
    }
}

/// <summary>A service no host registers: the operation runs without it.</summary>
public interface ISecondOpinion
{
    decimal Worth(string title);
}

public sealed partial record AppraiserNote(string Text, int Stars) : IValidatable;

public sealed partial record AppraiseLot(Title Title, AppraiserNote? Note = null, [Length(0, 5)] string Mood = "plain") : IValidatable;

public sealed record Appraisal(string Title, decimal Worth, string By, bool SecondOpinion);

[Endpoint("POST /appraisals", Raises = ["Appraisal.Offline"])]
public sealed class AppraiseLotOperation(Appraiser appraiser, ISecondOpinion? second) : IOperation<AppraiseLot, Appraisal>
{
    // the declared code is built at run time, so only Raises can name it
    private static readonly string Offline = string.Concat("Appraisal", ".Offline");

    public Task<Result<Appraisal>> Run(AppraiseLot input, ChangeContext context, CancellationToken cancellationToken)
        => Task.FromResult<Result<Appraisal>>(
            input.Note?.Text == "secret" ? Error.Conflict(string.Concat("Appraisal", ".Undeclared"))
            : input.Title.Value.StartsWith("Fake", StringComparison.Ordinal) ? Error.UnprocessableEntity("Appraisal.Forgery")
            : appraiser.Worth(input.Title.Value) is not { } worth ? Error.Unavailable(Offline, "the appraiser does not answer")
            : new Appraisal(input.Title.Value, worth, context.Operation.Actor.Id, second is not null));
}

/// <summary>A document made from a loaded aggregate.</summary>
public sealed partial record AuctionReport([Read] Id<Auction> Auction, bool Trail = false);

[Endpoint("GET /auctions/{auction}/report", Produces = "text/plain")]
public sealed class AuctionReportOperation : IOperation<AuctionReport, FileAnswer>
{
    public Task<Result<FileAnswer>> Run(AuctionReport input, ChangeContext context, CancellationToken cancellationToken)
    {
        var auction = context.Read<Auction>();
        return Task.FromResult<Result<FileAnswer>>(new FileAnswer(Encoding.UTF8.GetBytes(auction.Title + (input.Trail ? " with its trail" : "")), $"{auction.Title} · report.txt"));
    }
}

/// <summary>Every kind of query-string member.</summary>
public sealed partial record SuggestReserves(int Count, Title? Like = null, AuctionStatus Status = AuctionStatus.Open, DateOnly? Day = null,
    [Read] Id<Auction>? Than = null, [Range(0, 9)] int Level = 1) : IValidatable;

[Endpoint("GET /reserves")]
public sealed class SuggestReservesOperation : IOperation<SuggestReserves, IReadOnlyList<Appraisal>>
{
    public async Task<Result<IReadOnlyList<Appraisal>>> Run(SuggestReserves input, ChangeContext context, CancellationToken cancellationToken)
    {
        await Task.Yield();
        var title = context.TryRead(out Auction? than) ? than.Title : input.Like?.Value ?? "-";
        return Enumerable.Range(1, input.Count).Select(i => new Appraisal(title, i * 10, $"{input.Status} {input.Day:yyyy-MM-dd} {input.Level}", false)).ToArray();
    }
}

public sealed record RemindBidders(string Text);

[Endpoint("POST /reminders")]
public sealed class RemindBiddersOperation : IOperation<RemindBidders>
{
    public Task<Result> Run(RemindBidders input, ChangeContext context, CancellationToken cancellationToken)
        => Task.FromResult(input.Text == "spam" ? Error.TooManyRequests("Reminder.TooMany") : Result.Success());
}

/// <summary>An operation changes an aggregate through the pipeline only: the event has its actor and the guards ran.</summary>
public sealed record CloseByOperation(Id<Auction> Auction);

[Endpoint("POST /auctions/{auction}/close-by-operation")]
public sealed class CloseByOperationOperation(ChangePipeline pipeline) : IOperation<CloseByOperation>
{
    public async Task<Result> Run(CloseByOperation input, ChangeContext context, CancellationToken cancellationToken)
        => (await pipeline.Run(new CloseAuction(input.Auction), context.Operation, cancellationToken: cancellationToken)).ToResult();
}

// on this part of the context: the projects that link Domain.cs without the operations do not need their types
[JsonSerializable(typeof(AppraiseLot)), JsonSerializable(typeof(Appraisal)), JsonSerializable(typeof(RemindBidders)), JsonSerializable(typeof(IReadOnlyList<Appraisal>))]
public sealed partial class AppJson;
