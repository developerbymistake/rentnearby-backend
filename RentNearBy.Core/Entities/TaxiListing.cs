namespace RentNearBy.Core.Entities;

// One taxi per driver while not deleted (ix_taxilistings_user_live). Step fields stay nullable while
// the taxi is a Draft; TaxiSetupRules derives the step flags from them.
public class TaxiListing
{
    public Guid Id { get; set; }
    public Guid UserId { get; set; }

    public Guid? VehicleTypeId { get; set; }
    public short? Seats { get; set; }   // 12 = "12+"
    public string? NumberPlate { get; set; }   // normalised, see TaxiPlate
    public string? PlatePhotoUrl { get; set; }
    public string? PlatePhotoPath { get; set; }
    // Cover of Photos (first by PhotoOrder), written with every photo change. PlatePhoto* above is the private proof (driver and admin only).
    public string? DisplayPhotoUrl { get; set; }
    public string? DisplayPhotoPath { get; set; }
    public string? ContactPhone { get; set; }
    public string? WhatsAppNumber { get; set; }
    // Admin-only. "v1.<nonce>.<ciphertext+tag>" from IIdentityCipher, never the plain number.
    public required string DrivingLicenceNumberEnc { get; set; }
    public required DateOnly DateOfBirth { get; set; }

    public decimal? Latitude { get; set; }
    public decimal? Longitude { get; set; }
    public Guid? DistrictId { get; set; }
    public Guid? CityId { get; set; }

    public string Status { get; set; } = "Draft";
    // Set on admin approval, never cleared: keeps the role locked after a later reject or delete.
    public bool EverApproved { get; set; }
    public bool IsAvailable { get; set; } = true;
    public string? RejectedReason { get; set; }
    public DateTime? SubmittedAt { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public Guid? ReviewedByAdminId { get; set; }

    // Cheapest route fare, rewritten on every route/fare write.
    public int? MinFare { get; set; }
    // Local sightseeing rate per day; null = not offered on trips. KmPerDay is only set with a rate.
    public int? LocalDayRate { get; set; }
    public int? LocalDayKm { get; set; }
    public string? Slug { get; set; }
    // Copied from the owner's plan; public ordering reads these, never UserPlans.
    public short PriorityRank { get; set; }
    public bool IsFeatured { get; set; }

    public int TripLeadsReceived { get; set; }
    public int TripLeadsAnsweredInApp { get; set; }

    public int RatingSum { get; set; }
    public int RatingCount { get; set; }
    public int RidesCompleted { get; set; }
    // Last device report of a ring-capable build; null = never reported, so not in the dispatch pool.
    public DateTime? RingReadyAt { get; set; }
    public int? RingReadyBuild { get; set; }
    public bool RingNotificationsOn { get; set; }
    // Rings that timed out without a timely shown ack, in a row; at the limit the driver leaves the pool.
    public short RingMissStreak { get; set; }

    // Copied from the owner's plan by PlanSlotService like PriorityRank; the fair queue reads it, never UserPlans.
    public short RingWeight { get; set; } = 1;
    public DateOnly? PlanVisibleSavesDay { get; set; }
    public short PlanVisibleSavesCount { get; set; }
    public bool RemindersOn { get; set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public bool IsDeleted { get; set; } = false;
    public DateTime? DeletedAt { get; set; }

    public User User { get; set; } = null!;
    public TaxiVehicleType? VehicleType { get; set; }
    public District? District { get; set; }
    public City? City { get; set; }
    public ICollection<TaxiRoute> Routes { get; set; } = new List<TaxiRoute>();
    public ICollection<TaxiPhoto> Photos { get; set; } = new List<TaxiPhoto>();
}
