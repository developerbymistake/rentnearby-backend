using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Tests.Buddy.Be4;

// ARCH 5.12 (rule 12, C21): a push names at most the actor's FIRST name and never the outing title; the title stays in the
// in-app notice. These lines are what a lock screen shows.
public class BuddyPushCopyTests
{
    private const string Title = "Surprise for Riya";
    private static readonly Guid User = Guid.NewGuid();
    private static readonly Guid Trip = Guid.NewGuid();
    private static readonly Guid Payment = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 12, 2, 6, 0, 0, DateTimeKind.Utc);

    private static PushSpec[] All() =>
    [
        BuddyPushCopy.TripExpensesUpdated(User, Trip, "Rahul Sharma", Now),
        BuddyPushCopy.ManualReminder(User, Trip, [("Aman Rawat", 1200L)], new DateOnly(2026, 12, 2)),
        BuddyPushCopy.ManualReminder(User, Trip, [("Aman Rawat", 1200L), ("Neha Bisht", 300L)], new DateOnly(2026, 12, 2)),
        BuddyPushCopy.AutoReminder(User, Trip, [("Aman Rawat", 1200L)], 3),
        BuddyPushCopy.PaymentSaidPaid(User, Payment, Trip, "Aman Rawat", 1200, "Rahul Sharma", toOwner: true),
        BuddyPushCopy.PaymentSaidPaid(User, Payment, Trip, "Aman Rawat", 1200, "Rahul Sharma", toOwner: false),
        BuddyPushCopy.PaymentReceived(User, Payment, Trip, "Aman Rawat", "Neha Bisht", 1200, toPayer: true),
        BuddyPushCopy.PaymentReceived(User, Payment, Trip, "Aman Rawat", "Neha Bisht", 1200, toPayer: false),
        BuddyPushCopy.PaymentWithdrawn(User, Payment, Trip, "Aman Rawat", 1200),
        BuddyPushCopy.PaymentNotReceived(User, Payment, Trip, "Rahul Sharma", 1200),
        BuddyPushCopy.TripDeletedForViewer(User, Trip, "Rahul Sharma"),
        BuddyPushCopy.TripDeletedForViewer(User, Trip, null),
        BuddyPushCopy.PlanDeletedForMember(User, Trip, "P"),
    ];

    [Fact]
    public void No_money_or_deleted_push_carries_a_surname()
    {
        foreach (var push in All())
            foreach (var surname in new[] { "Sharma", "Rawat", "Bisht" })
                Assert.DoesNotContain(surname, push.Title + " " + push.Body);
    }

    [Fact]
    public void The_copy_methods_take_no_outing_title()
    {
        foreach (var name in new[]
                 {
                     nameof(BuddyPushCopy.TripExpensesUpdated), nameof(BuddyPushCopy.ManualReminder), nameof(BuddyPushCopy.AutoReminder),
                     nameof(BuddyPushCopy.PaymentSaidPaid), nameof(BuddyPushCopy.PaymentReceived), nameof(BuddyPushCopy.PaymentWithdrawn),
                     nameof(BuddyPushCopy.PaymentNotReceived), nameof(BuddyPushCopy.TripDeletedForViewer), nameof(BuddyPushCopy.PlanDeletedForMember),
                 })
            Assert.DoesNotContain(typeof(BuddyPushCopy).GetMethod(name)!.GetParameters(), p => p.Name == "title");
        Assert.DoesNotContain(Title, string.Join(' ', All().Select(p => p.Title + " " + p.Body)));
    }

    [Fact]
    public void Expense_line()
    {
        var p = BuddyPushCopy.TripExpensesUpdated(User, Trip, "Rahul Sharma", Now);
        Assert.Equal("Expenses updated", p.Title);
        Assert.Equal("Rahul updated the expenses of your trip.", p.Body);
    }

    [Fact]
    public void Settle_reminder_lines()
    {
        Assert.Equal("You owe Aman \u20B91,200.", BuddyPushCopy.ManualReminder(User, Trip, [("Aman Rawat", 1200L)], new DateOnly(2026, 12, 2)).Body);
        Assert.Equal("You owe \u20B91,500 on your trip.",
            BuddyPushCopy.AutoReminder(User, Trip, [("Aman Rawat", 1200L), ("Neha Bisht", 300L)], 3).Body);
    }

    [Fact]
    public void Payment_lines()
    {
        var toOwner = BuddyPushCopy.PaymentSaidPaid(User, Payment, Trip, "Aman Rawat", 1200, "Rahul Sharma", toOwner: true);
        Assert.Equal("Aman says paid", toOwner.Title);
        Assert.Equal("\u20B91,200. Mark it received when it is in your account.", toOwner.Body);
        Assert.Equal("\u20B91,200. Rahul will mark it as received.",
            BuddyPushCopy.PaymentSaidPaid(User, Payment, Trip, "Aman Rawat", 1200, "Rahul Sharma", toOwner: false).Body);
        Assert.Equal("Neha got your \u20B91,200.", BuddyPushCopy.PaymentReceived(User, Payment, Trip, "Aman Rawat", "Neha Bisht", 1200, toPayer: true).Body);
        Assert.Equal("Aman's \u20B91,200 to you is marked as received.",
            BuddyPushCopy.PaymentReceived(User, Payment, Trip, "Aman Rawat", "Neha Bisht", 1200, toPayer: false).Body);
        var withdrawn = BuddyPushCopy.PaymentWithdrawn(User, Payment, Trip, "Aman Rawat", 1200);
        Assert.Equal("Aman took back a payment", withdrawn.Title);
        Assert.Equal("\u20B91,200 is open again.", withdrawn.Body);
        Assert.Equal("Rahul has not got your \u20B91,200 yet. Please check.",
            BuddyPushCopy.PaymentNotReceived(User, Payment, Trip, "Rahul Sharma", 1200).Body);
    }

    [Fact]
    public void Trip_deleted_lines()
    {
        Assert.Equal("Rahul deleted a trip you joined.", BuddyPushCopy.TripDeletedForViewer(User, Trip, "Rahul Sharma").Body);
        Assert.Equal("A trip you joined was deleted.", BuddyPushCopy.TripDeletedForViewer(User, Trip, null).Body);
    }
}
