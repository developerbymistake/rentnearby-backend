using RentNearBy.Tests.Trips;

namespace RentNearBy.Tests.Owner.Journeys;

// JT-B-SK-1 / FB-01 (was TripSharingOnWriteGuardTests on Api/Handlers/TripHandlers.cs): create, replay, update, complete and
// get answer the one OutingPageDto of OutingReader.PageAsync, so the going preview and the member block are never left out.
public class OutingWriteAnswerGuardTests
{
    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine([CompletionCounterGuardTests.Root(), .. parts]));

    private static string Handlers() => Read("RentNearBy.Api", "Handlers", "Trips", "TripItemHandlers.cs");

    private static string Service() => Read("RentNearBy.Infrastructure", "Services", "Outings", "OutingService.cs");

    private static string Body(string src, string signature, string nextMarker)
    {
        var start = src.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(start > 0, signature);
        var next = src.IndexOf(nextMarker, start + signature.Length, StringComparison.Ordinal);
        return next < 0 ? src[start..] : src[start..next];
    }

    private const string InsertSignature = "private async Task<OutingResult<OutingPageDto>?> InsertAsync(";

    private static string Handler(string name) => Body(Handlers(), $"public static async Task<IResult> {name}(", "    public static async Task<IResult> ");

    [Theory]
    [InlineData("Create", "outings.CreateAsync(")]
    [InlineData("Update", "outings.UpdateAsync(")]
    [InlineData("Complete", "outings.CompleteAsync(")]
    [InlineData("GetById", "reader.PageAsync(")]
    public void Every_owner_trip_answer_comes_from_the_outing_page(string handler, string call)
        => Assert.Contains(call, Handler(handler));

    [Fact]
    public void Every_write_answer_is_the_reader_page()
    {
        var service = Service();
        // The only success of a page answer is AnswerAsync, which reads OutingReader.PageAsync after the commit.
        Assert.Equal(1, service.Split("OutingResult<OutingPageDto>.Success(").Length - 1);
        Assert.Contains("=> await reader.PageAsync(me, tripId, ct) is { } page", Body(service, "private async Task<OutingResult<OutingPageDto>> AnswerAsync(", "    private "));

        var create = Body(service, "public async Task<OutingResult<OutingPageDto>> CreateAsync(", InsertSignature);
        foreach (var body in new[]
                 {
                     create,
                     Body(service, "public async Task<OutingResult<OutingPageDto>> UpdateAsync(", "    public async "),
                     Body(service, "public async Task<OutingResult<OutingPageDto>> CompleteAsync(", "    public async "),
                 })
        {
            Assert.Contains("return await AnswerAsync(me, ", body);
            Assert.DoesNotContain("new OutingPageDto", body);
        }

        // The replay before the insert and the replay of a lost unique race both answer the stored row's page.
        Assert.Equal(2, create.Split("await ReplayAsync(").Length - 1);
        Assert.Contains("return await AnswerAsync(me, trip.Id, created: true, ct);", create);

        // The third replay runs inside InsertAsync, after the owner lock, so a create that committed while this one waited is answered.
        var insert = Body(service, InsertSignature, "    private ");
        Assert.Equal(1, insert.Split("await ReplayAsync(").Length - 1);
        var lockAt = insert.IndexOf("await OutingOwnerLock.TakeAsync(db, me, ct);", StringComparison.Ordinal);
        Assert.True(lockAt > 0);
        Assert.True(insert.IndexOf("await ReplayAsync(", StringComparison.Ordinal) > lockAt);
        Assert.Contains("return await AnswerAsync(me, stored.Id, created: false, ct);", Body(service, "ReplayAsync(Guid me", "    private async Task<OutingResult<OutingPageDto>> AnswerAsync("));
    }
}
