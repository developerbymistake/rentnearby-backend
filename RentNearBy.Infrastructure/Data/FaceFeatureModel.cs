using Microsoft.EntityFrameworkCore;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Social;

namespace RentNearBy.Infrastructure.Data;

// No raw INSERT may skip a column that has a default.
public static class FaceFeatureModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<UserPhoto>(e =>
        {
            e.ToTable("UserPhotos", t => t.HasCheckConstraint("ck_userphotos_position",
                $"\"Position\" BETWEEN 1 AND {SocialLimits.PhotosMax}"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Position).HasColumnType("smallint");
            e.Property(x => x.PhotoUrl).HasMaxLength(500).IsRequired();
            e.Property(x => x.FilePath).HasMaxLength(300).IsRequired();
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.FaceRecheckDue).HasDefaultValue(false);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.UserId, x.Position }, "ux_userphotos_user_position").IsUnique();
            e.HasIndex(x => x.UserId, "ix_userphotos_recheck").HasFilter("\"FaceRecheckDue\"");
        });

        modelBuilder.Entity<FaceCheck>(e =>
        {
            e.ToTable("FaceChecks", t =>
            {
                t.HasCheckConstraint("ck_facechecks_state", $"\"State\" IN ({FaceCheckStates.SqlList})");
                t.HasCheckConstraint("ck_facechecks_decision", "\"Decision\" IS NULL OR \"Decision\" IN ('Approved','Rejected','Retake')");
                t.HasCheckConstraint("ck_facechecks_rejected_clean",
                    $"\"State\" <> '{FaceCheckStates.AutoRejected}' OR (cardinality(\"FramePaths\") = 0 AND \"Latitude\" IS NULL AND \"Longitude\" IS NULL AND \"Embedding\" IS NULL AND \"MatchScore\" IS NULL AND \"SpoofScore\" IS NULL AND cardinality(\"PhotoIds\") = 0 AND \"Protrusion\" IS NULL)");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.State).HasMaxLength(14).HasDefaultValue(FaceCheckStates.Queued).IsRequired();
            e.Property(x => x.ReasonCode).HasMaxLength(20);
            e.Property(x => x.IdempotencyKey).HasMaxLength(80).IsRequired();
            e.Property(x => x.Challenge).HasMaxLength(40).IsRequired();
            e.Property(x => x.ModelVersion).HasMaxLength(FaceCheckLimits.ModelVersionMax).IsRequired();
            e.Property(x => x.PhotoCount).HasColumnType("smallint");
            e.Property(x => x.FrameCount).HasColumnType("smallint");
            e.Property(x => x.Attempt).HasColumnType("smallint").HasDefaultValue((short)0);
            e.Property(x => x.IntegritySummary).HasMaxLength(FaceCheckLimits.IntegritySummaryMax);
            e.Property(x => x.DeviceHash).HasMaxLength(64);
            e.Property(x => x.IpCity).HasMaxLength(80);
            e.Property(x => x.AccuracyM).HasColumnType("smallint");
            e.Property(x => x.FramePaths).HasColumnType("text[]").IsRequired();
            e.Property(x => x.PhotoIds).HasColumnType("uuid[]").HasDefaultValueSql("'{}'::uuid[]").IsRequired();
            e.Property(x => x.NoFacePhotoIds).HasColumnType("uuid[]").HasDefaultValueSql("'{}'::uuid[]").IsRequired();
            e.Property(x => x.NoMatchPhotoIds).HasColumnType("uuid[]").HasDefaultValueSql("'{}'::uuid[]").IsRequired();
            e.Property(x => x.LandmarkMismatch).HasDefaultValue(false);
            e.Property(x => x.Decision).HasMaxLength(10);
            e.Property(x => x.DecisionReason).HasMaxLength(300);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Admin>().WithMany().HasForeignKey(x => x.DecidedByAdminId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => new { x.UserId, x.CreatedAt }, "ix_facechecks_user_created").IsDescending(false, true);
            e.HasIndex(x => new { x.UserId, x.IdempotencyKey }, "ux_facechecks_user_key").IsUnique();
            e.HasIndex(x => new { x.CreatedAt, x.Id }, "ix_facechecks_queue").HasFilter($"\"State\" = '{FaceCheckStates.Queued}'");
            e.HasIndex(x => new { x.CreatedAt, x.Id }, "ix_facechecks_review").HasFilter($"\"State\" = '{FaceCheckStates.AwaitingAdmin}'");
            e.HasIndex(x => x.StartedAt, "ix_facechecks_running").HasFilter($"\"State\" = '{FaceCheckStates.Running}'");
            e.HasIndex(x => x.FramesExpireAt, "ix_facechecks_frames_expiry").HasFilter("\"FramesExpireAt\" IS NOT NULL");
        });

        modelBuilder.Entity<FaceVerification>(e =>
        {
            e.ToTable("FaceVerifications");
            e.HasKey(x => x.UserId);
            e.Property(x => x.VerifiedAt).HasDefaultValueSql("now()");
            e.Property(x => x.ChallengeResult).HasMaxLength(40).IsRequired();
            e.Property(x => x.IntegritySummary).HasMaxLength(80).IsRequired();
            e.Property(x => x.DeviceHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.AccuracyM).HasColumnType("smallint");
            e.Property(x => x.IpCity).HasMaxLength(80);
            e.Property(x => x.Embedding).HasColumnType("bytea").IsRequired();
            e.Property(x => x.EmbeddingModel).HasMaxLength(96).IsRequired();
            e.Property(x => x.SelfiePath).HasMaxLength(300);
            e.Property(x => x.SelfieModelVersion).HasMaxLength(96).IsRequired();
            e.HasOne<User>().WithOne().HasForeignKey<FaceVerification>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Admin>().WithMany().HasForeignKey(x => x.ApprovedByAdminId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<CloudinaryDeletion>(e =>
        {
            e.ToTable("CloudinaryDeletions", t =>
            {
                t.HasCheckConstraint("ck_cloudinarydeletions_delivery", $"\"DeliveryType\" IN ({CloudinaryDeliveryTypes.SqlList})");
                t.HasCheckConstraint("ck_cloudinarydeletions_account", $"\"Account\" IN ({CloudinaryAccounts.SqlList})");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.Path).HasMaxLength(300).IsRequired();
            e.Property(x => x.DeliveryType).HasMaxLength(14).HasDefaultValue(CloudinaryDeliveryTypes.Upload).IsRequired();
            e.Property(x => x.Account).HasMaxLength(8).HasDefaultValue(CloudinaryAccounts.Main).IsRequired();
            e.Property(x => x.Attempts).HasDefaultValue(0);
            e.Property(x => x.NextAttemptAt).HasDefaultValueSql("now()");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.LastError).HasMaxLength(300);
            e.HasIndex(x => x.NextAttemptAt, "ix_cloudinarydeletions_due").HasFilter("\"DoneAt\" IS NULL");
            e.HasIndex(x => x.DoneAt, "ix_cloudinarydeletions_done").HasFilter("\"DoneAt\" IS NOT NULL");
        });

        modelBuilder.Entity<OfficialChatMessage>(e =>
        {
            e.ToTable("OfficialChatMessages", t => t.HasCheckConstraint("ck_officialchatmessages_body",
                $"char_length(btrim(\"Body\")) BETWEEN 1 AND {SocialLimits.ChatTextMax}"));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Seq).UseIdentityAlwaysColumn();
            e.Property(x => x.Body).HasMaxLength(SocialLimits.ChatTextMax).IsRequired();
            e.Property(x => x.LinkUrl).HasMaxLength(SocialLimits.OfficialChatLinkMax);
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.IsWelcome).HasDefaultValue(false);
            e.Property(x => x.PushSent).HasDefaultValue(false);
            e.Property(x => x.RecipientsAtSend).HasDefaultValue(0);
            e.HasOne<Admin>().WithMany().HasForeignKey(x => x.CreatedByAdminId).IsRequired(false).OnDelete(DeleteBehavior.SetNull);
            e.HasIndex(x => x.Seq, "ux_officialchatmessages_seq").IsUnique();
            e.HasIndex(x => x.Seq, "ix_officialchatmessages_live").HasFilter("\"DeletedAt\" IS NULL");
            e.HasIndex(x => x.CreatedAt, "ix_officialchatmessages_created").HasFilter("NOT \"IsWelcome\" AND \"DeletedAt\" IS NULL");
            e.HasIndex(x => x.Seq, "ix_officialchatmessages_welcomes").HasFilter("\"IsWelcome\"");
            e.HasIndex(x => x.IsWelcome, "ux_officialchatmessages_welcome").IsUnique().HasFilter("\"IsWelcome\" AND \"SupersededAt\" IS NULL");
        });

        modelBuilder.Entity<OfficialChatRead>(e =>
        {
            e.ToTable("OfficialChatReads", t => t.HasCheckConstraint("ck_officialchatreads_seq", "\"LastReadSeq\" >= 0"));
            e.HasKey(x => x.UserId);
            e.Property(x => x.LastReadSeq).HasDefaultValue(0L);
            e.Property(x => x.Muted).HasDefaultValue(false);
            e.HasOne<User>().WithOne().HasForeignKey<OfficialChatRead>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
