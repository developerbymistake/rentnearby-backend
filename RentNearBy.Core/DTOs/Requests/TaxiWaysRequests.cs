namespace RentNearBy.Core.DTOs.Requests;

public class AskLegRequest
{
    public int LegIndex { get; set; }
    public string LegKey { get; set; } = string.Empty;
    public string FromName { get; set; } = string.Empty;
    public string ToName { get; set; } = string.Empty;
    // Ignored: the lead's listed rate is priced on the server (JourneyLegFares, JourneyLegPricing.CarsFor).
    public int? ListedFare { get; set; }
    public List<Guid> TaxiIds { get; set; } = new();
    public int CarOf { get; set; } = 1;
    public string? ComesFrom { get; set; }
}

public class AskDriversRequest
{
    public DateOnly Date { get; set; }
    public int People { get; set; }
    public Guid JourneyId { get; set; }
    public string FromName { get; set; } = string.Empty;
    public string ToName { get; set; } = string.Empty;
    public List<AskLegRequest> Legs { get; set; } = new();
    public Guid? ClientRequestId { get; set; }
    public string? StepKey { get; set; }
}
