using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models.Friends;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Data;

// Profiles, join requests, chat and profile views. Trips live in OutingFeatureModel, the friend tables in FriendFeatureModel.
// No DbSet properties: code uses Set<T>() and raw SQL.
public static class SocialFeatureModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserProfile>(e =>
        {
            e.ToTable("UserProfiles", t =>
            {
                t.HasCheckConstraint("ck_userprofiles_gender", $"\"Gender\" IN ({SocialGenders.SqlList})");
                t.HasCheckConstraint("ck_userprofiles_birthmonth", "\"BirthMonth\" BETWEEN 1 AND 12");
                t.HasCheckConstraint("ck_userprofiles_birthyear", $"\"BirthYear\" BETWEEN {SocialLimits.BirthYearMin} AND {SocialLimits.BirthYearMax}");
                t.HasCheckConstraint("ck_userprofiles_messagepolicy", $"\"MessagePolicy\" IN ({MessagePolicies.SqlList})");
                t.HasCheckConstraint("ck_userprofiles_friendcount", $"\"FriendCount\" BETWEEN 0 AND {FriendLimits.MaxFriends}");
            });
            e.HasKey(x => x.UserId);
            e.Property(x => x.Gender).HasMaxLength(6).IsRequired();
            e.Property(x => x.BirthMonth).HasColumnType("smallint");
            e.Property(x => x.BirthYear).HasColumnType("smallint");
            e.Property(x => x.About).HasMaxLength(SocialLimits.AboutMax).IsRequired();
            e.Property(x => x.Interests).HasColumnType("text[]").IsRequired();
            e.Property(x => x.Skills).HasColumnType("text[]").IsRequired();
            e.Property(x => x.Languages).HasColumnType("text[]").IsRequired();
            e.Property(x => x.HomeCityName).HasMaxLength(SocialLimits.HomeCityMax);
            e.Property(x => x.HomeStateName).HasMaxLength(SocialLimits.HomeStateMax);
            e.Property(x => x.IsPrivate).HasDefaultValue(false);
            e.Property(x => x.MessagePolicy).HasMaxLength(10).HasDefaultValue(MessagePolicies.Everyone).IsRequired();
            e.Property(x => x.NotifyMessages).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.NotifyFriends).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.NotifyPlanUpdates).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.NotifyProfileViews).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.NotifyNearbyTrips).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.GuidelinesVersion).HasDefaultValue(0);
            e.Property(x => x.LastActiveDate).HasColumnType("date");
            e.Property(x => x.FriendCount).HasDefaultValue(0);
            e.Property(x => x.ShowPlusBadge).HasDefaultValue(true).HasSentinel(true);
            // The 07:00 IST nearby digest joins travellers by district (id only, never coordinates).
            e.HasIndex(x => new { x.LastDistrictId, x.LastDistrictAt }, "ix_userprofiles_nearby")
             .HasFilter("\"NotifyNearbyTrips\" AND \"LastDistrictId\" IS NOT NULL");
            e.HasIndex(x => new { x.LastDistrictId, x.LastDistrictAt, x.UserId }, "ix_userprofiles_district")
             .IsDescending(false, true, false)
             .HasFilter("\"LastDistrictId\" IS NOT NULL AND NOT \"IsPrivate\" AND \"GenderReviewAt\" IS NULL");
            // Recommended Travellers pools: most recently active discoverable people of a state, and of everywhere.
            const string discoverable = "NOT \"IsPrivate\" AND \"GenderReviewAt\" IS NULL";
            e.HasIndex(x => new { x.HomeStateName, x.LastActiveDate, x.UserId }, "ix_userprofiles_state_active")
             .IsDescending(false, true, false)
             .HasFilter(discoverable);
            e.HasIndex(x => new { x.LastActiveDate, x.UserId }, "ix_userprofiles_active")
             .IsDescending(true, false)
             .HasFilter(discoverable);
            e.Property(x => x.CompletedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            e.HasOne<User>().WithOne().HasForeignKey<UserProfile>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ProfileIdentityAudit>(e =>
        {
            e.ToTable("ProfileIdentityAudit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.OldGender).HasMaxLength(6).IsRequired();
            e.Property(x => x.NewGender).HasMaxLength(6).IsRequired();
            e.Property(x => x.OldBirthMonth).HasColumnType("smallint");
            e.Property(x => x.NewBirthMonth).HasColumnType("smallint");
            e.Property(x => x.OldBirthYear).HasColumnType("smallint");
            e.Property(x => x.NewBirthYear).HasColumnType("smallint");
            e.Property(x => x.OldName).HasMaxLength(SocialLimits.NameMax);
            e.Property(x => x.NewName).HasMaxLength(SocialLimits.NameMax);
            e.Property(x => x.Reason).HasMaxLength(SocialLimits.IdentityReasonMax).IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.CreatedAt }, "ix_profileidentityaudit_user").IsDescending(false, true);
        });

        modelBuilder.Entity<TripJoinRequest>(e =>
        {
            e.ToTable("TripJoinRequests", t =>
            {
                t.HasCheckConstraint("ck_tripjoinrequests_status", $"\"Status\" IN ({JoinRequestStatuses.SqlList})");
                t.HasCheckConstraint("ck_tripjoinrequests_not_self", "\"OwnerUserId\" <> \"RequesterId\"");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Note).HasMaxLength(SocialLimits.JoinNoteMax);
            e.Property(x => x.ViaLink).HasDefaultValue(false);
            e.Property(x => x.Status).HasMaxLength(14).IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            // Status moves in place (Waiting -> ended): vacuum early.
            e.HasAnnotation(StorageParameters.VacuumScaleFactor, StorageParameters.BusyVacuumScaleFactor);
            e.HasOne<Trip>().WithMany().HasForeignKey(x => x.TripId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.RequesterId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.RequesterId, x.ClientRequestId }, "ux_tripjoinrequests_requester_client").IsUnique();
            e.HasIndex(x => new { x.TripId, x.RequesterId }, "ux_tripjoinrequests_live")
             .IsUnique()
             .HasFilter($"\"Status\" = '{JoinRequestStatuses.Waiting}'");
            // The owner's requests sheet of one outing and the 50-waiting cap.
            e.HasIndex(x => new { x.TripId, x.CreatedAt, x.Id }, "ix_tripjoinrequests_trip_waiting")
             .HasFilter($"\"Status\" = '{JoinRequestStatuses.Waiting}'");
            // Requests inbox across all my outings.
            e.HasIndex(x => new { x.OwnerUserId, x.CreatedAt, x.Id }, "ix_tripjoinrequests_owner_waiting")
             .IsDescending(false, true, true)
             .HasFilter($"\"Status\" = '{JoinRequestStatuses.Waiting}'");
            // Open-request quota of the requester.
            e.HasIndex(x => x.RequesterId, "ix_tripjoinrequests_requester_waiting")
             .HasFilter($"\"Status\" = '{JoinRequestStatuses.Waiting}'");
            e.HasIndex(x => new { x.RequesterId, x.CreatedAt }, "ix_tripjoinrequests_requester").IsDescending(false, true);
            e.HasIndex(x => x.EndedAt, "ix_tripjoinrequests_ended").HasFilter("\"EndedAt\" IS NOT NULL");
            e.HasIndex(x => new { x.RequesterId, x.TripId, x.CreatedAt }, "ix_tripjoinrequests_requester_trip")
             .IsDescending(false, false, true)
             .IncludeProperties(x => new { x.Status, x.DecidedAt });
            e.HasIndex(x => x.TripId, "ix_tripjoinrequests_trip");
        });

        modelBuilder.Entity<ChatRoom>(e =>
        {
            e.ToTable("ChatRooms", t =>
            {
                t.HasCheckConstraint("ck_chatrooms_kind", $"\"Kind\" IN ({ChatKinds.SqlList})");
                t.HasCheckConstraint("ck_chatrooms_status", $"\"Status\" IN ({ChatRoomStatuses.SqlList})");
                t.HasCheckConstraint("ck_chatrooms_pair",
                    $"(\"Kind\" = '{ChatKinds.Direct}' AND \"PairLowId\" IS NOT NULL AND \"PairHighId\" IS NOT NULL AND \"PairLowId\" < \"PairHighId\" AND \"TripId\" IS NULL)"
                    + $" OR (\"Kind\" = '{ChatKinds.Trip}' AND \"TripId\" IS NOT NULL AND \"PairLowId\" IS NULL AND \"PairHighId\" IS NULL)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Kind).HasColumnType("char(1)").IsRequired();
            e.Property(x => x.Status).HasMaxLength(10).IsRequired();
            e.Property(x => x.LastSeq).HasDefaultValue(0L);
            e.Property(x => x.FirstLiveSeq).HasDefaultValue(1L).HasSentinel(1L);
            e.Property(x => x.OnlyOwnerSends).HasDefaultValue(false);
            e.Property(x => x.LastPreview).HasMaxLength(SocialLimits.ChatPreviewMax);
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasOne<Trip>().WithMany().HasForeignKey(x => x.TripId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.PairLowId, x.PairHighId }, "ux_chatrooms_pair")
             .IsUnique()
             .HasFilter($"\"Kind\" = '{ChatKinds.Direct}'");
            e.HasIndex(x => x.TripId, "ux_chatrooms_trip")
             .IsUnique()
             .HasFilter($"\"Kind\" = '{ChatKinds.Trip}'");
            e.HasIndex(x => x.TripId, "ix_chatrooms_trip").HasFilter("\"TripId\" IS NOT NULL");
            e.HasIndex(x => x.PairHighId, "ix_chatrooms_pair_high").HasFilter($"\"Kind\" = '{ChatKinds.Direct}'");
            e.HasIndex(x => new { x.RequestedByUserId, x.ChargedAt }, "ix_chatrooms_charged")
             .IsDescending(false, true)
             .HasFilter("\"ChargedAt\" IS NOT NULL");
            e.HasIndex(x => x.LastMessageAt, "ix_chatrooms_lastmessage").HasFilter($"\"Kind\" = '{ChatKinds.Direct}'");
            // The 10-minute preview purge (ChatExpiryPurgeJob.ClearPreviewSql) reads only rooms that still show a preview.
            e.HasIndex(x => x.LastMessageAt, "ix_chatrooms_preview").HasFilter("\"LastPreview\" IS NOT NULL");
        });

        modelBuilder.Entity<ChatRoomMember>(e =>
        {
            e.ToTable("ChatRoomMembers", t =>
            {
                t.HasCheckConstraint("ck_chatmembers_bucket", $"\"ListBucket\" IN ({ChatBuckets.SqlList})");
                t.HasCheckConstraint("ck_chatmembers_unread", "\"UnreadCount\" >= 0");
                t.HasCheckConstraint("ck_chatmembers_sent", "\"SentCount\" >= 0");
            });
            e.HasKey(x => new { x.RoomId, x.UserId });
            e.Property(x => x.LastReadSeq).HasDefaultValue(0L);
            e.Property(x => x.UnreadCount).HasDefaultValue(0);
            e.Property(x => x.ListBucket).HasColumnType("char(1)").IsRequired();
            e.Property(x => x.ClearedUpToSeq).HasDefaultValue(0L);
            e.Property(x => x.JoinedSeq).HasDefaultValue(0L);
            e.Property(x => x.SentCount).HasDefaultValue(0);
            e.Property(x => x.Muted).HasDefaultValue(false);
            // Read marks are updated in place: vacuum early.
            e.HasAnnotation(StorageParameters.VacuumScaleFactor, StorageParameters.BusyVacuumScaleFactor);
            e.Property(x => x.SortAt).HasDefaultValueSql("now()");
            e.HasOne<ChatRoom>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.ListBucket, x.SortAt, x.RoomId }, "ix_chatmembers_list")
             .IsDescending(false, false, true, true);
            e.HasIndex(x => x.UserId, "ix_chatmembers_unread")
             .IncludeProperties(x => new { x.UnreadCount, x.ListBucket })
             .HasFilter("\"UnreadCount\" > 0");
        });

        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.ToTable("ChatMessages", t =>
                t.HasCheckConstraint("ck_chatmessages_system", $"\"SystemKind\" IS NULL OR \"SystemKind\" IN ({ChatSystemKinds.SqlList})"));
            e.HasKey(x => new { x.RoomId, x.Seq });
            e.Property(x => x.Seq).ValueGeneratedNever();
            e.Property(x => x.SystemKind).HasMaxLength(8);
            e.Property(x => x.Body).HasMaxLength(SocialLimits.ChatTextMax).IsRequired();
            e.Property(x => x.Masked).HasDefaultValue(false);
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasOne<ChatRoom>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.RoomId, x.SenderId, x.ClientMessageId }, "ux_chatmessages_client")
             .IsUnique()
             .HasFilter("\"ClientMessageId\" IS NOT NULL");
            e.HasIndex(x => x.ExpiresAt, "ix_chatmessages_expiry");
            e.HasIndex(x => new { x.RoomId, x.Seq }, "ix_chatmessages_live")
             .IncludeProperties(x => new { x.ExpiresAt, x.SenderId })
             .HasFilter("\"SystemKind\" IS NULL");
        });

        modelBuilder.Entity<ChatPushPending>(e =>
        {
            e.ToTable("ChatPushPending");
            e.HasKey(x => new { x.RoomId, x.Seq });
            e.Property(x => x.Seq).ValueGeneratedNever();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            // Rows are inserted and deleted within minutes: vacuum early.
            e.HasAnnotation(StorageParameters.VacuumScaleFactor, StorageParameters.BusyVacuumScaleFactor);
            e.HasOne<ChatRoom>().WithMany().HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CreatedAt, x.RoomId, x.Seq }, "ix_chatpushpending_created");
        });

        modelBuilder.Entity<MessageSnapshot>(e =>
        {
            e.ToTable("MessageSnapshots");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.MessagesJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasOne<ListingReport>().WithMany().HasForeignKey(x => x.ReportId).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.PurgeAt, "ix_messagesnapshots_purge");
            e.HasIndex(x => x.ReportId, "ix_messagesnapshots_report").HasFilter("\"ReportId\" IS NOT NULL");
        });

        modelBuilder.Entity<ListingReport>(e => e.Property(x => x.MessageSeq));

        modelBuilder.Entity<ProfileView>(e =>
        {
            e.ToTable("ProfileViews", t => t.HasCheckConstraint("ck_profileviews_not_self", "\"ViewedUserId\" <> \"ViewerUserId\""));
            e.HasKey(x => new { x.ViewedUserId, x.ViewDate, x.ViewerUserId });
            e.Property(x => x.ViewDate).HasColumnType("date");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ViewedUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ViewerUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.ViewedUserId, x.CreatedAt, x.ViewerUserId }, "ix_profileviews_viewed_created")
             .IsDescending(false, true, true);
            e.HasIndex(x => x.ViewDate, "ix_profileviews_viewdate");
        });

        modelBuilder.Entity<ProfileViewDay>(e =>
        {
            e.ToTable("ProfileViewDays", t => t.HasCheckConstraint("ck_profileviewdays_count", "\"Count\" >= 0"));
            e.HasKey(x => new { x.ViewedUserId, x.Day });
            e.Property(x => x.Day).HasColumnType("date");
            e.Property(x => x.Count).HasDefaultValue(0);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ViewedUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.Day, x.ViewedUserId }, "ix_profileviewdays_day");
        });
    }
}
