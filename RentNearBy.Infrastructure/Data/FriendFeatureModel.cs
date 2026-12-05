using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Friends;
using RentNearBy.Core.Models.Friends;

namespace RentNearBy.Infrastructure.Data;

// Friends: the request engine and the two-rows-per-pair link table (renamed from the buddy tables; same columns, CHECKs
// and indexes). No DbSet properties: code uses Set<T>() and raw SQL with the FriendSql table constants.
public static class FriendFeatureModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<FriendRequest>(e =>
        {
            e.ToTable(FriendSql.FriendRequestsTable, t =>
            {
                t.HasCheckConstraint("ck_friendrequests_status", $"\"Status\" IN ({FriendRequestStatuses.SqlList})");
                t.HasCheckConstraint("ck_friendrequests_pair", "\"PairLowId\" < \"PairHighId\"");
                t.HasCheckConstraint("ck_friendrequests_not_self", "\"FromUserId\" <> \"ToUserId\"");
                t.HasCheckConstraint("ck_friendrequests_source", $"\"Source\" IN ({FriendRequestSources.SqlList})");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Status).HasMaxLength(20).IsRequired();
            e.Property(x => x.Source).HasMaxLength(10).IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.BlockedSender).HasDefaultValue(false);

            e.HasOne<User>().WithMany().HasForeignKey(x => x.FromUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.ToUserId).OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.PairLowId, x.PairHighId }, "ux_friendrequests_pair_open")
             .IsUnique()
             .HasFilter($"\"Status\" = '{FriendRequestStatuses.Pending}'");
            e.HasIndex(x => new { x.FromUserId, x.ClientRequestId }, "ux_friendrequests_from_client").IsUnique();
            // Received list and the receiver cap (a prefix scan).
            e.HasIndex(x => new { x.ToUserId, x.CreatedAt, x.Id }, "ix_friendrequests_to_pending")
             .IsDescending(false, true, true)
             .HasFilter($"\"Status\" = '{FriendRequestStatuses.Pending}'");
            e.HasIndex(x => x.ToUserId, "ix_friendrequests_to");
            // Sent list and the durable rolling 24 h count.
            e.HasIndex(x => new { x.FromUserId, x.CreatedAt, x.Id }, "ix_friendrequests_from_created")
             .IsDescending(false, true, true);
            e.HasIndex(x => new { x.PairLowId, x.PairHighId, x.CreatedAt }, "ix_friendrequests_pair_created")
             .IsDescending(false, false, true);
            e.HasIndex(x => x.ExpiresAt, "ix_friendrequests_pending_expires")
             .HasFilter($"\"Status\" = '{FriendRequestStatuses.Pending}'");
            e.HasIndex(x => x.EndedAt, "ix_friendrequests_ended")
             .HasFilter("\"EndedAt\" IS NOT NULL");
        });

        modelBuilder.Entity<Friendship>(e =>
        {
            e.ToTable(FriendSql.FriendshipsTable, t => t.HasCheckConstraint("ck_friendships_not_self", "\"UserId\" <> \"FriendUserId\""));
            e.HasKey(x => new { x.UserId, x.FriendUserId });
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");

            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.FriendUserId).OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.UserId, x.CreatedAt, x.FriendUserId }, "ix_friendships_user_created")
             .IsDescending(false, true, false);
            e.HasIndex(x => x.FriendUserId, "ix_friendships_friend");
            e.HasIndex(x => x.UserId, "ix_friendships_user_unseen").HasFilter("\"SeenAt\" IS NULL");
        });

        modelBuilder.Entity<FriendPostSend>(e =>
        {
            e.ToTable("FriendPostSends");
            e.HasKey(x => new { x.RecipientId, x.CreatorId, x.DayIst });
            e.Property(x => x.DayIst).HasColumnType("date");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");

            e.HasOne<User>().WithMany().HasForeignKey(x => x.RecipientId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.CreatorId).OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => x.CreatorId, "ix_friendpostsends_creator");
            e.HasIndex(x => x.DayIst, "ix_friendpostsends_day");
        });
    }
}
