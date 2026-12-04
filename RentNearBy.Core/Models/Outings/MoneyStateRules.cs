using RentNearBy.Core.DTOs.Outings;
using RentNearBy.Core.Models.Buddy;

namespace RentNearBy.Core.Models.Outings;

public static class MoneyStates
{
    public const string Owe = "owe", Confirm = "confirm", Owed = "owed", Waiting = "waiting", Settled = "settled", None = "none";
}

// OtherUserIds = the distinct counterparts of the matching rows.
public sealed record MoneyStanding(string State, int Amount, IReadOnlyList<Guid> OtherUserIds)
{
    // Something is still open for me: owe, confirm or owed.
    public bool IsOpen => State is MoneyStates.Owe or MoneyStates.Confirm or MoneyStates.Owed;
}

// The money of one ended plan as one person sees it, from the ledger snapshot (Home card and trip page). First match wins.
public static class MoneyStateRules
{
    public static MoneyStanding Of(TripLedgerSnapshot ledger, Guid me)
    {
        var mine = ledger.Open.Where(o => o.FromUserId == me).ToList();
        if (mine.Count > 0) return Sum(MoneyStates.Owe, mine.Select(o => (o.ToUserId, o.Amount)));

        var toConfirm = ledger.Payments.Where(p => p.ToUserId == me && p.State == PaymentStates.SaidPaid).ToList();
        if (toConfirm.Count > 0) return Sum(MoneyStates.Confirm, toConfirm.Select(p => (p.FromUserId, p.Amount)));

        var owedToMe = ledger.Open.Where(o => o.ToUserId == me).ToList();
        if (owedToMe.Count > 0) return Sum(MoneyStates.Owed, owedToMe.Select(o => (o.FromUserId, o.Amount)));

        // I said I paid and the other person has not confirmed yet: nothing for me to do, but not settled.
        var sent = ledger.Payments.Where(p => p.FromUserId == me && p.State == PaymentStates.SaidPaid).ToList();
        if (sent.Count > 0) return Sum(MoneyStates.Waiting, sent.Select(p => (p.ToUserId, p.Amount)));

        return new MoneyStanding(ledger.ExpenseCount == 0 ? MoneyStates.None : MoneyStates.Settled, 0, []);
    }

    public static string? FirstName(string? name)
    {
        var parts = name?.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts is { Length: > 0 } ? parts[0] : null;
    }

    // names: user id -> display name of the trip's travellers. The name is sent only when there is exactly one counterpart.
    public static TripMoneyStateDto Dto(MoneyStanding standing, IReadOnlyDictionary<Guid, string> names, bool frozen, bool canAdd) => new()
    {
        State = standing.State,
        Amount = standing.IsOpen ? standing.Amount : null,
        People = standing.IsOpen ? standing.OtherUserIds.Count : null,
        Name = standing.OtherUserIds.Count == 1 && names.TryGetValue(standing.OtherUserIds[0], out var name) ? FirstName(name) : null,
        Frozen = frozen,
        CanAdd = canAdd,
    };

    private static MoneyStanding Sum(string state, IEnumerable<(Guid Other, int Amount)> rows)
    {
        var list = rows.ToList();
        return new MoneyStanding(state, list.Sum(r => r.Amount), list.Select(r => r.Other).Distinct().ToList());
    }
}
