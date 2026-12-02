namespace RentNearBy.Infrastructure.Data;

// Table storage parameters set in the model (they land in the generated InitialCreate, never in hand SQL).
public static class StorageParameters
{
    public const string VacuumScaleFactor = "Npgsql:StorageParameter:autovacuum_vacuum_scale_factor";
    public const string FillFactor = "Npgsql:StorageParameter:fillfactor";

    // Tables whose rows are updated in place all day (ChatRoomMembers, UserNotices, OutboxMessages, TripJoinRequests).
    public const double BusyVacuumScaleFactor = 0.02;
}

// Names of the two unique open-ask indexes of TripEnquiries; the handlers map a 23505 on them to their refusal.
public static class TripEnquiryIndexes
{
    public const string OpenStay = "ux_tripenquiries_open_stay";
    public const string OpenTaxi = "ix_tripenquiries_open_taxi_unique";
}
