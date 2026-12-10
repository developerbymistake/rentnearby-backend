using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Models.Outings;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Data;

// Simple plans, events and bike rides: Trips (Kind P / E / R), TripPlaces, AdminAuditLog, UserFeedback. Every CHECK interpolates from
// OutingLimits / OutingStates. Transitions are conditional updates; Trips carries no xmin (owner edits use EditVersion).
public static class OutingFeatureModel
{
    private const string P = OutingKinds.Plan;
    private const string E = OutingKinds.Event;
    private const string Rd = OutingKinds.Ride;
    private const string X = OutingDateModes.Exact;
    private const string R = OutingDateModes.Rough;
    private const string A = OutingStates.Active;
    private const string C = OutingStates.Completed;
    private const string D = OutingStates.Deleted;
    private const string Pub = OutingVisibilities.Public;

    // Trips.FeedAt: the event instant, else 00:00 IST of the start day, else 00:00 IST of the rough window end.
    public const string FeedAtSql =
        "COALESCE(\"EventAt\", timezone('Asia/Kolkata', \"StartDate\"::timestamp), timezone('Asia/Kolkata', \"WindowUntil\"::timestamp))";

    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Trip>(e =>
        {
            e.ToTable("Trips", t =>
            {
                t.HasCheckConstraint("ck_trips_kind", $"\"Kind\" IN ({OutingKinds.SqlList})");
                t.HasCheckConstraint("ck_trips_state", $"\"State\" IN ({OutingStates.SqlList})");
                t.HasCheckConstraint("ck_trips_visibility", $"\"Visibility\" IN ({OutingVisibilities.SqlList})");
                t.HasCheckConstraint("ck_trips_joingender", $"\"JoinGender\" IN ({JoinGenders.SqlList})");
                t.HasCheckConstraint("ck_trips_citykey_positive", "\"CityKey\" > 0");
                t.HasCheckConstraint("ck_trips_title", $"char_length(btrim(\"Title\")) BETWEEN {OutingLimits.TitleMin} AND {OutingLimits.TitleMax}");
                t.HasCheckConstraint("ck_trips_seats", $"\"Seats\" BETWEEN {OutingLimits.SeatsMin} AND {OutingLimits.SeatsMax}");
                t.HasCheckConstraint("ck_trips_members", "\"MemberCount\" >= 0 AND \"MemberCount\" <= \"Seats\"");
                t.HasCheckConstraint("ck_trips_invite_uses", "\"InviteLinkUses\" >= 0 AND \"InviteLinkUses\" <= \"Seats\"");
                t.HasCheckConstraint("ck_trips_party",
                    "(\"Adults\" IS NULL AND \"Children\" IS NULL) OR "
                    + $"(\"Adults\" >= {OutingLimits.AdultsMin} AND \"Children\" BETWEEN 0 AND {OutingLimits.ChildrenMax}"
                    + $" AND \"Adults\" + \"Children\" <= {OutingLimits.PartyMax})");
                t.HasCheckConstraint("ck_trips_plan_dates",
                    $"\"Kind\" <> '{P}' OR (\"EventAt\" IS NULL AND ((\"PlaceName\" IS NULL AND \"PlaceLatitude\" IS NULL AND \"PlaceLongitude\" IS NULL)"
                    + $" OR (\"PlaceName\" IS NOT NULL AND \"PlaceLatitude\" IS NOT NULL AND \"PlaceLongitude\" IS NOT NULL"
                    + $" AND \"PlaceRef\" IS NOT NULL AND starts_with(\"PlaceRef\", '{OutingFields.SpotRefPrefix}'))) AND ("
                    + $"(\"DateMode\" = '{X}' AND \"StartDate\" IS NOT NULL AND \"EndDate\" IS NOT NULL"
                    + $" AND \"EndDate\" - \"StartDate\" BETWEEN 0 AND {OutingLimits.MaxNights} AND \"WindowMonths\" IS NULL AND \"WindowUntil\" IS NULL)"
                    + $" OR (\"DateMode\" = '{R}' AND \"StartDate\" IS NULL AND \"EndDate\" IS NULL"
                    + $" AND \"WindowMonths\" BETWEEN {OutingLimits.WindowMonthsMin} AND {OutingLimits.WindowMonthsMax} AND \"WindowUntil\" IS NOT NULL)))");
                t.HasCheckConstraint("ck_trips_event",
                    $"\"Kind\" <> '{E}' OR (\"EventAt\" IS NOT NULL AND \"PlaceName\" IS NOT NULL AND \"PlaceLatitude\" IS NOT NULL AND \"PlaceLongitude\" IS NOT NULL"
                    + " AND \"DateMode\" IS NULL AND \"StartDate\" IS NOT NULL AND \"EndDate\" = \"StartDate\" AND \"WindowMonths\" IS NULL AND \"WindowUntil\" IS NULL"
                    + " AND \"MeetName\" IS NOT NULL AND \"MeetLandmark\" IS NOT NULL AND \"MeetLatitude\" IS NOT NULL AND \"MeetLongitude\" IS NOT NULL)");
                t.HasCheckConstraint("ck_trips_ride",
                    $"\"Kind\" <> '{Rd}' OR (\"EventAt\" IS NOT NULL AND \"DateMode\" IS NULL AND \"StartDate\" IS NOT NULL AND \"EndDate\" = \"StartDate\""
                    + " AND \"WindowMonths\" IS NULL AND \"WindowUntil\" IS NULL"
                    + " AND \"MeetName\" IS NOT NULL AND \"MeetLandmark\" IS NOT NULL AND \"MeetLatitude\" IS NOT NULL AND \"MeetLongitude\" IS NOT NULL"
                    + " AND ((\"PlaceName\" IS NULL AND \"PlaceLatitude\" IS NULL AND \"PlaceLongitude\" IS NULL)"
                    + " OR (\"PlaceName\" IS NOT NULL AND \"PlaceLatitude\" IS NOT NULL AND \"PlaceLongitude\" IS NOT NULL"
                    + $" AND \"PlaceRef\" IS NOT NULL AND starts_with(\"PlaceRef\", '{OutingFields.SpotRefPrefix}'))))");
                t.HasCheckConstraint("ck_trips_meet",
                    $"\"Kind\" IN ('{E}', '{Rd}') OR (\"MeetName\" IS NULL AND \"MeetDetail\" IS NULL AND \"MeetLandmark\" IS NULL AND \"MeetLatitude\" IS NULL AND \"MeetLongitude\" IS NULL)");
                t.HasCheckConstraint("ck_trips_coords",
                    "\"CityLatitude\" BETWEEN -90 AND 90 AND \"CityLongitude\" BETWEEN -180 AND 180"
                    + " AND (\"PlaceLatitude\" IS NULL OR \"PlaceLatitude\" BETWEEN -90 AND 90)"
                    + " AND (\"PlaceLongitude\" IS NULL OR \"PlaceLongitude\" BETWEEN -180 AND 180)"
                    + " AND (\"MeetLatitude\" IS NULL OR \"MeetLatitude\" BETWEEN -90 AND 90)"
                    + " AND (\"MeetLongitude\" IS NULL OR \"MeetLongitude\" BETWEEN -180 AND 180)");
                t.HasCheckConstraint("ck_trips_state_times",
                    $"(\"State\" <> '{D}' OR \"DeletedAt\" IS NOT NULL) AND (\"State\" <> '{C}' OR \"CompletedAt\" IS NOT NULL)");
                t.HasCheckConstraint("ck_trips_delete_alone", $"\"State\" <> '{D}' OR \"MemberCount\" = 0");
                t.HasCheckConstraint("ck_trips_owner", $"\"OwnerUserId\" IS NOT NULL OR \"State\" = '{D}'");
            });
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(t => t.Kind).HasColumnType("char(1)").IsRequired();
            e.Property(t => t.State).HasColumnType("char(1)").HasDefaultValue(A).IsRequired();
            e.Property(t => t.Visibility).HasColumnType("char(1)").IsRequired();
            e.Property(t => t.JoinGender).HasColumnType("char(1)").HasDefaultValue(JoinGenders.Anyone).IsRequired();
            e.Property(t => t.Title).HasMaxLength(OutingLimits.TitleMax).IsRequired();
            e.Property(t => t.About).HasMaxLength(OutingLimits.AboutMax).HasDefaultValue(string.Empty).IsRequired();
            e.Property(t => t.CityKey).IsRequired();
            e.Property(t => t.CityName).HasMaxLength(OutingLimits.CityNameMax).IsRequired();
            e.Property(t => t.StateName).HasMaxLength(OutingLimits.StateNameMax);
            e.Property(t => t.DateMode).HasColumnType("char(1)");
            e.Property(t => t.StartDate).HasColumnType("date");
            e.Property(t => t.EndDate).HasColumnType("date");
            e.Property(t => t.WindowMonths).HasColumnType("smallint");
            e.Property(t => t.WindowUntil).HasColumnType("date");
            e.Property(t => t.PlaceName).HasMaxLength(OutingLimits.PlaceNameMax);
            e.Property(t => t.PlaceDetail).HasMaxLength(OutingLimits.PlaceDetailMax);
            e.Property(t => t.PlaceRef).HasMaxLength(OutingLimits.PlaceRefMax);
            e.Property(t => t.MeetName).HasMaxLength(OutingLimits.MeetNameMax);
            e.Property(t => t.MeetDetail).HasMaxLength(OutingLimits.MeetDetailMax);
            e.Property(t => t.MeetLandmark).HasMaxLength(OutingLimits.MeetLandmarkMax);
            e.Property(t => t.Seats).HasColumnType("smallint");
            e.Property(t => t.MemberCount).HasColumnType("smallint").HasDefaultValue((short)0);
            e.Property(t => t.Adults).HasColumnType("smallint");
            e.Property(t => t.Children).HasColumnType("smallint");
            e.Property(t => t.InviteCode).HasDefaultValueSql("gen_random_uuid()");
            e.Property(t => t.InviteLinkUses).HasColumnType("smallint").HasDefaultValue((short)0);
            e.Property(t => t.EditVersion).HasDefaultValue(1).HasSentinel(1);
            e.Property(t => t.PlacesVersion).HasDefaultValue(0);
            e.Property(t => t.SummaryJson).HasColumnType("jsonb");
            e.Property(t => t.FeedAt).HasComputedColumnSql(FeedAtSql, stored: true);
            e.Property(t => t.CompletionCountedAt).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(t => t.CreatedAt).HasDefaultValueSql("now()");
            e.Property(t => t.UpdatedAt).HasDefaultValueSql("now()");
            // Counters and flags are updated in place: leave room on the page so those updates stay HOT.
            e.HasAnnotation("Npgsql:StorageParameter:fillfactor", 90);

            // A deleted account leaves a tombstone (State D, owner null) that the 30-day purge removes.
            e.HasOne(t => t.User)
             .WithMany()
             .HasForeignKey(t => t.OwnerUserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<District>()
             .WithMany()
             .HasForeignKey(t => t.DistrictId)
             .OnDelete(DeleteBehavior.Restrict);

            // Feed set: every residual predicate is answered from the index (INCLUDE), no heap visit per row.
            var feed = OutingSql.FeedIndexFilter;
            e.HasIndex(t => new { t.CityKey, t.CreatedAt, t.Id }, "ix_trips_feed_city_plans")
             .IsDescending(false, true, true)
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{P}' AND {feed}");
            e.HasIndex(t => new { t.CreatedAt, t.Id }, "ix_trips_feed_plans")
             .IsDescending(true, true)
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{P}' AND {feed}");
            // Explore home "Latest Events": events from anywhere, newest created first.
            e.HasIndex(t => new { t.CreatedAt, t.Id }, "ix_trips_feed_new_events")
             .IsDescending(true, true)
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{E}' AND {feed}");
            // Join a Trip "All": plans and rides from anywhere, newest created first (events come from ix_trips_feed_district_new_events).
            e.HasIndex(t => new { t.CreatedAt, t.Id }, "ix_trips_feed_new_outings")
             .IsDescending(true, true)
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" <> '{E}' AND {feed}");
            e.HasIndex(t => new { t.CityKey, t.EventAt, t.Id }, "ix_trips_feed_city_events")
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{E}' AND {feed}");
            e.HasIndex(t => new { t.CreatedAt, t.Id }, "ix_trips_feed_women")
             .IsDescending(true, true)
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{P}' AND \"JoinGender\" = '{JoinGenders.Women}' AND {feed}");

            // Upcoming without a city (plans and rides), the same index-only rule: a key column is never repeated in INCLUDE.
            e.HasIndex(t => new { t.FeedAt, t.Id }, "ix_trips_feed_at")
             .IncludeProperties(t => new
             {
                 t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats, t.Kind, t.CityKey, t.DateMode, t.StartDate, t.EndDate, t.WindowUntil, t.DistrictId,
             })
             .HasFilter($"\"Kind\" <> '{E}' AND {feed}");
            // City lists (plans and events by FeedAt).
            e.HasIndex(t => new { t.CityKey, t.FeedAt, t.Id }, "ix_trips_feed_city_at")
             .IncludeProperties(t => new
             {
                 t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats, t.Kind, t.DateMode, t.StartDate, t.EndDate, t.WindowUntil, t.DistrictId,
             })
             .HasFilter(feed);
            e.HasIndex(t => new { t.MemberCount, t.FeedAt, t.Id }, "ix_trips_feed_popular")
             .IsDescending(true, false, false)
             .IncludeProperties(t => new
             {
                 t.EndsAt, t.JoinGender, t.OwnerUserId, t.Seats, t.Kind, t.CityKey, t.DateMode, t.StartDate, t.EndDate, t.WindowUntil, t.DistrictId,
             })
             .HasFilter($"\"Kind\" = '{P}' AND {feed} AND \"MemberCount\" > 0");
            // The second part of the most-members list: outings nobody joined yet, newest first.
            e.HasIndex(t => new { t.CreatedAt, t.Id }, "ix_trips_feed_new")
             .IsDescending(true, true)
             .IncludeProperties(t => new
             {
                 t.EndsAt, t.JoinGender, t.OwnerUserId, t.Seats, t.Kind, t.CityKey, t.DateMode, t.StartDate, t.EndDate, t.WindowUntil, t.DistrictId,
             })
             .HasFilter($"\"Kind\" = '{P}' AND {feed} AND \"MemberCount\" = 0");
            e.HasIndex(t => new { t.DistrictId, t.EventAt, t.Id }, "ix_trips_feed_district_events")
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{E}' AND \"DistrictId\" IS NOT NULL AND {feed}");
            // Bike rides from anywhere, soonest start first.
            e.HasIndex(t => new { t.EventAt, t.Id }, "ix_trips_feed_rides")
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{Rd}' AND {feed}");
            // Home "Ride Squads Near You": rides that meet in one district, soonest start first.
            e.HasIndex(t => new { t.DistrictId, t.EventAt, t.Id }, "ix_trips_feed_district_rides")
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{Rd}' AND \"DistrictId\" IS NOT NULL AND {feed}");
            // Home "Latest Events" of one district, newest created first.
            e.HasIndex(t => new { t.DistrictId, t.CreatedAt, t.Id }, "ix_trips_feed_district_new_events")
             .IsDescending(false, true, true)
             .IncludeProperties(t => new { t.EndsAt, t.JoinGender, t.OwnerUserId, t.MemberCount, t.Seats })
             .HasFilter($"\"Kind\" = '{E}' AND {feed}");
            // The friends branch of the per-viewer candidate read: one owner's non-public open rows.
            e.HasIndex(t => t.OwnerUserId, "ix_trips_friends_open")
             .IncludeProperties(t => new
             {
                 t.Kind, t.Visibility, t.FeedAt, t.CreatedAt, t.EventAt, t.CityKey, t.DistrictId, t.MemberCount, t.JoinGender, t.EndsAt, t.DateMode,
             })
             .HasFilter($"\"State\" = '{A}' AND \"Visibility\" <> '{Pub}' AND \"LockedAt\" IS NULL AND \"HiddenByAdminAt\" IS NULL");
            // The FK index of DistrictId stays plain: the filtered events index above does not serve the Restrict check.
            e.HasIndex(t => t.DistrictId, "IX_Trips_DistrictId");

            // Owner set: limit count, lock reconcile, My Trips, past list, drift sweep.
            e.HasIndex(t => new { t.OwnerUserId, t.Kind, t.CreatedAt, t.Id }, "ix_trips_owner_active")
             .IsDescending(false, false, true, true)
             .IncludeProperties(t => new { t.EndsAt, t.LockedAt, t.JoinGender })
             .HasFilter($"\"State\" = '{A}'");
            e.HasIndex(t => new { t.OwnerUserId, t.CreatedAt, t.Id }, "ix_trips_owner_list")
             .IsDescending(false, true, true)
             .HasFilter($"\"State\" = '{A}'");
            e.HasIndex(t => new { t.OwnerUserId, t.CompletedAt, t.Id }, "ix_trips_owner_past")
             .IsDescending(false, true, true)
             .HasFilter($"\"State\" = '{C}'");
            e.HasIndex(t => t.OwnerUserId, "ix_trips_locked_owner").HasFilter("\"LockedAt\" IS NOT NULL");
            // Not partial: the durable create cap (tombstones count), account deletion and the owner FK SET NULL read every row of an owner.
            e.HasIndex(t => new { t.OwnerUserId, t.CreatedAt }, "ix_trips_owner_created");

            // Jobs: completion sweep, compaction, tombstone purge, reminders, nearby digest.
            e.HasIndex(t => t.EndsAt, "ix_trips_active_ends").HasFilter($"\"State\" = '{A}'");
            e.HasIndex(t => new { t.EndsAt, t.Id }, "ix_trips_compaction").HasFilter($"\"State\" = '{C}' AND \"ArchivedAt\" IS NULL");
            e.HasIndex(t => t.DeletedAt, "ix_trips_deleted").HasFilter($"\"State\" = '{D}'");
            e.HasIndex(t => t.StartDate, "ix_trips_startdate").HasFilter($"\"StartDate\" IS NOT NULL AND \"State\" = '{A}'");
            e.HasIndex(t => t.CreatedAt, "ix_trips_nearby_pending")
             .HasFilter($"\"Visibility\" = '{Pub}' AND \"State\" = '{A}' AND \"NearbyNotifiedAt\" IS NULL");
            e.HasIndex(t => t.CreatedAt, "ix_trips_friend_notify_pending")
             .HasFilter($"\"FriendsNotifiedAt\" IS NULL AND \"Visibility\" IN ('{Pub}','{OutingVisibilities.Friends}')");

            e.HasIndex(t => t.InviteCode, "ux_trips_invite_code").IsUnique();
            // Idempotent create: a retry with the same client id finds this row instead of inserting a second one.
            e.HasIndex(t => new { t.OwnerUserId, t.ClientTripId }, "ix_trips_owner_client")
             .IsUnique()
             .HasFilter("\"ClientTripId\" IS NOT NULL");
        });

        modelBuilder.Entity<TripPlace>(e =>
        {
            e.ToTable("TripPlaces", t =>
            {
                t.HasCheckConstraint("ck_tripplaces_position", $"\"Position\" BETWEEN 1 AND {OutingLimits.MaxPlaces}");
                t.HasCheckConstraint("ck_tripplaces_day", $"\"DayNumber\" IS NULL OR \"DayNumber\" BETWEEN 1 AND {OutingLimits.MaxDayNumber}");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.SpotId).HasMaxLength(OutingLimits.SpotIdMax).IsRequired();
            e.Property(x => x.Name).HasMaxLength(OutingLimits.PlaceNameMax).IsRequired();
            e.Property(x => x.Category).HasMaxLength(OutingLimits.PlaceCategoryMax).IsRequired();
            e.Property(x => x.ImageUrl).HasMaxLength(OutingLimits.PlaceImageUrlMax);
            e.Property(x => x.Position).HasColumnType("smallint");
            e.Property(x => x.DayNumber).HasColumnType("smallint");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");

            e.HasOne<Trip>().WithMany().HasForeignKey(x => x.TripId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.AddedByUserId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(x => new { x.TripId, x.SpotId }, "ux_tripplaces_trip_spot").IsUnique();
            e.HasIndex(x => new { x.TripId, x.Position, x.Id }, "ix_tripplaces_trip_order");
        });

        modelBuilder.Entity<AdminAuditLog>(e =>
        {
            e.ToTable("AdminAuditLog", t => t.HasCheckConstraint("ck_adminauditlog_reason",
                $"\"Action\" NOT IN ({AdminAuditActions.ReasonRequiredSqlList}) OR char_length(btrim(\"Reason\")) >= {AdminAuditActions.ReasonMin}"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.Action).HasMaxLength(AdminAuditActions.ActionMax).IsRequired();
            e.Property(x => x.TargetType).HasMaxLength(AdminAuditActions.TargetTypeMax).IsRequired();
            e.Property(x => x.Reason).HasMaxLength(AdminAuditActions.ReasonMax).HasDefaultValue(string.Empty).IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");

            e.HasOne<Admin>().WithMany().HasForeignKey(x => x.AdminId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<UserFeedback>(e =>
        {
            e.ToTable("UserFeedback", t => t.HasCheckConstraint("ck_userfeedback_text", $"char_length(\"Text\") >= {OutingLimits.FeedbackMin}"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Text).HasMaxLength(OutingLimits.FeedbackMax).IsRequired();
            e.Property(x => x.AppVersion).HasMaxLength(OutingLimits.AppVersionMax);
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");

            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.CreatedAt, x.Id }, "ix_userfeedback_created").IsDescending(true, true);
        });
    }
}
