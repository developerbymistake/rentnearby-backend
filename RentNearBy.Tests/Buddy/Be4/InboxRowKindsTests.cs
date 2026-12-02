using System.Text.Json;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Infrastructure.Services.Buddy.Be4;

namespace RentNearBy.Tests.Buddy.Be4;

// Owner order 2026-11-21 (kinds renamed 2026-12-02): friend accepted, joined, plan updated, new expense and share changed are stored inbox rows
// (frames 2.12, 3.5, 4.11), ids and numbers only, one row per user + kind + trip.
public class InboxRowKindsTests
{
    private static readonly Guid Trip = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly Guid Owner = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid Aman = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid Neha = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Expense = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid Expense2 = Guid.Parse("55555555-5555-4555-8555-555555555555");

    private static readonly string[] NewKinds =
        [NoticeKinds.FriendAccepted, NoticeKinds.PlanJoined, NoticeKinds.PlanUpdated, NoticeKinds.ExpenseAdded, NoticeKinds.ShareChanged];

    [Fact]
    public void New_kinds_have_the_wire_names_and_are_in_the_check_constraint()
    {
        Assert.Equal(["FriendAccepted", "PlanJoined", "PlanUpdated", "ExpenseAdded", "ShareChanged"], NewKinds);
        Assert.All(NewKinds, k =>
        {
            Assert.Contains(k, NoticeKinds.All);
            Assert.Contains($"'{k}'", NoticeKinds.SqlList);
            Assert.True(k.Length <= 20);
        });
        Assert.Equal(NoticeKinds.All.Count, NoticeKinds.All.Distinct().Count());
        Assert.Equal(NoticeKinds.All.Count, NoticeKinds.All.Distinct().Count());
        Assert.Contains(NoticeKinds.ExpenseAdded, NoticeKinds.WithAmount);
        Assert.Contains(NoticeKinds.ShareChanged, NoticeKinds.WithAmount);
        Assert.Equal([NoticeKinds.PlanUpdated, NoticeKinds.ExpenseAdded, NoticeKinds.ShareChanged], NoticeKinds.GoneOnRemove);
    }

    [Theory]
    [InlineData(NoticeKinds.PlanJoined, "/outing", "tripId", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")]
    [InlineData(NoticeKinds.PlanUpdated, "/outing", "tripId", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")]
    [InlineData(NoticeKinds.ExpenseAdded, "/trip-expenses", "tripId", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")]
    [InlineData(NoticeKinds.ShareChanged, "/trip-expenses", "tripId", "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa")]
    public void New_kinds_route_to_the_right_screen(string kind, string route, string argKey, string argValue)
    {
        var r = NoticeRoutes.For(kind, Trip, Expense);
        Assert.Equal(route, r.Route);
        Assert.Equal(argValue, r.Args[argKey]);
        Assert.Single(r.Args);
    }

    [Fact]
    public void Writer_moves_actor_ref_and_amount_on_the_in_place_upsert()
    {
        Assert.Contains("\"ActorUserId\" = EXCLUDED.\"ActorUserId\"", NoticeWriter.UpsertSql);
        Assert.Contains("\"RefId\" = EXCLUDED.\"RefId\"", NoticeWriter.UpsertSql);
        Assert.Contains("\"Amount\" = EXCLUDED.\"Amount\"", NoticeWriter.UpsertSql);
        Assert.Contains("\"UpdatedAt\" = now()", NoticeWriter.UpsertSql);
        Assert.Contains("unnest(@kinds, @users)", NoticeWriter.DeletePairsSql);
        var rows = NoticeWriter.Distinct(
        [
            new NoticeUpsert(Owner, NoticeKinds.PlanJoined, Trip, Aman),
            new NoticeUpsert(Owner, NoticeKinds.PlanJoined, Trip, Neha),
            new NoticeUpsert(Aman, NoticeKinds.FriendAccepted, NoticeKinds.NoTrip, Neha),
            new NoticeUpsert(Neha, NoticeKinds.FriendRequest, NoticeKinds.NoTrip, Aman),
        ]);
        Assert.Equal(3, rows.Count);
        Assert.Equal(Neha, rows.Single(r => r.Kind == NoticeKinds.PlanJoined).ActorUserId);
    }

    [Fact]
    public void Reader_dto_carries_ids_and_numbers_under_the_wire_names()
    {
        var now = DateTime.UtcNow;
        var dto = NoticeReader.ToDto(new NoticeReader.Row
        {
            Id = Guid.NewGuid(), Kind = NoticeKinds.ExpenseAdded, TripId = Trip, TripTitle = "Goa", ActorUserId = Owner, ActorName = "Rahul",
            RefId = Expense, Amount = 6400, Count = 3, CreatedAt = now, UpdatedAt = now, RefTitle = "Taxi", Travellers = null,
        });
        Assert.Equal("/trip-expenses", dto.Route);
        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("ExpenseAdded", root.GetProperty("kind").GetString());
        Assert.Equal(Owner, root.GetProperty("actorUserId").GetGuid());
        Assert.Equal(Expense, root.GetProperty("refId").GetGuid());
        Assert.Equal(6400, root.GetProperty("amount").GetInt32());
        Assert.Equal(3, root.GetProperty("count").GetInt32());
        Assert.Equal("Rahul", root.GetProperty("actorName").GetString());
        Assert.Equal("Taxi", root.GetProperty("refTitle").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("travellers").ValueKind);

        var friend = NoticeReader.ToDto(new NoticeReader.Row { Id = Guid.NewGuid(), Kind = NoticeKinds.FriendAccepted, TripId = NoticeKinds.NoTrip, ActorUserId = Aman, Count = 2, CreatedAt = now, UpdatedAt = now });
        Assert.Null(friend.TripId);
        Assert.Equal("/friends", friend.Route);

        var joined = NoticeReader.ToDto(new NoticeReader.Row { Id = Guid.NewGuid(), Kind = NoticeKinds.PlanJoined, TripId = Trip, ActorUserId = Aman, Count = 1, Travellers = 2, CreatedAt = now, UpdatedAt = now });
        Assert.Equal(2, joined.Travellers);
        Assert.Null(joined.RefTitle);
    }

    [Fact]
    public void Page_sql_joins_expense_title_and_one_grouped_traveller_count()
    {
        foreach (var sql in new[] { NoticeReader.FirstPageSql, NoticeReader.NextPageSql })
        {
            Assert.Contains("LEFT JOIN \"TripExpenses\" e ON e.\"Id\" = n.\"RefId\"", sql);
            Assert.Contains("e.\"DeletedAt\" IS NULL", sql);
            Assert.Contains("GROUP BY m.\"TripId\"", sql);
            Assert.Contains("LIMIT @take", sql);
            Assert.DoesNotContain("LATERAL", sql);
        }
        Assert.Contains("(n.\"UpdatedAt\", n.\"Id\") < (@at, @id)", NoticeReader.NextPageSql);
        Assert.DoesNotContain("@at", NoticeReader.FirstPageSql);
    }

    [Fact]
    public void Pushes_of_these_events_stay_collapsing_and_carry_no_inbox_id()
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        PushSpec[] specs =
        [
            OutingPushCopy.MemberJoined(Owner, Trip, Aman, OutingKinds.Plan, "Aman"),
            OutingPushCopy.Updated(Aman, Trip, OutingKinds.Plan, "Neha", DateTime.UtcNow),
            BuddyPushCopy.TripExpensesUpdated(Aman, Trip, "Rahul", DateTime.UtcNow),
        ];
        Assert.All(specs, spec =>
        {
            var payload = JsonSerializer.Deserialize<OutboxPushPayload>(NoticeWriter.Payload(spec), json)!;
            Assert.Null(payload.NotificationId);
            Assert.Equal("1", payload.Data!["collapse"]);
            Assert.Equal(spec.PushKind, payload.Kind);
        });
        Assert.Equal(TimeSpan.FromMinutes(10), specs[1].Delay);
    }

    private static ExpenseFacts Facts(params (Guid User, int Share)[] shares)
        => new(shares.Sum(s => s.Share), "Taxi", ExpenseCategories.Taxi, 1, null, null, Owner, SplitModes.AllTravellers, null, null,
            shares.Select(s => new SplitShare(s.User, s.Share)).ToList());

    [Fact]
    public void A_create_gives_ExpenseAdded_with_each_share_and_nothing_else()
    {
        var now = Facts((Owner, 6400), (Aman, 6400), (Neha, 6400));
        var rows = TripExpenseRules.MoneyNotices(Trip, Owner, [Aman, Neha], [(Expense, null, now)]);
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r =>
        {
            Assert.Equal(NoticeKinds.ExpenseAdded, r.Kind);
            Assert.Equal(Expense, r.RefId);
            Assert.Equal(6400, r.Amount);
            Assert.Equal(Owner, r.ActorUserId);
            Assert.Equal(Trip, r.TripId);
        });
    }

    [Fact]
    public void An_edit_gives_ShareChanged_to_moved_shares_and_ExpensesChanged_to_the_rest()
    {
        var old = Facts((Owner, 6400), (Aman, 6400), (Neha, 6400));
        var now = Facts((Owner, 6400), (Aman, 6166), (Neha, 6400));
        var rows = TripExpenseRules.MoneyNotices(Trip, Owner, [Aman, Neha], [(Expense, old, now)]);
        var aman = rows.Single(r => r.UserId == Aman);
        Assert.Equal(NoticeKinds.ShareChanged, aman.Kind);
        Assert.Equal(6166, aman.Amount);
        Assert.Equal(Expense, aman.RefId);
        var neha = rows.Single(r => r.UserId == Neha);
        Assert.Equal(NoticeKinds.ExpensesChanged, neha.Kind);
        Assert.Null(neha.Amount);
        Assert.Single(rows, r => r.UserId == Neha);
    }

    [Fact]
    public void A_person_dropped_from_the_split_gets_ShareChanged_to_zero()
    {
        var old = Facts((Owner, 100), (Aman, 100));
        var now = Facts((Owner, 200));
        var row = Assert.Single(TripExpenseRules.MoneyNotices(Trip, Owner, [Aman], [(Expense, old, now)]));
        Assert.Equal(NoticeKinds.ShareChanged, row.Kind);
        Assert.Equal(0, row.Amount);
    }

    [Fact]
    public void A_delete_gives_ExpensesChanged_only()
    {
        var old = Facts((Owner, 100), (Aman, 100));
        var row = Assert.Single(TripExpenseRules.MoneyNotices(Trip, Owner, [Aman], [(Expense, old, null)]));
        Assert.Equal(NoticeKinds.ExpensesChanged, row.Kind);
        Assert.Null(row.RefId);
    }

    [Fact]
    public void Share_with_over_several_expenses_keeps_the_last_moved_share()
    {
        var rows = TripExpenseRules.MoneyNotices(Trip, Owner, [Aman, Neha],
        [
            (Expense, Facts((Owner, 300), (Aman, 300)), Facts((Owner, 200), (Aman, 200), (Neha, 200))),
            (Expense2, Facts((Owner, 90), (Aman, 90)), Facts((Owner, 60), (Aman, 60), (Neha, 60))),
        ]);
        var aman = rows.Single(r => r.UserId == Aman);
        Assert.Equal((NoticeKinds.ShareChanged, Expense2, 60), (aman.Kind, aman.RefId!.Value, aman.Amount!.Value));
        var neha = rows.Single(r => r.UserId == Neha);
        Assert.Equal((NoticeKinds.ShareChanged, Expense2, 60), (neha.Kind, neha.RefId!.Value, neha.Amount!.Value));
    }
}

// PlanUpdated.Amount = the one day whose places changed; null when more than one day or anything else moved.
public class PlanChangedDayTests
{



}
