using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Core.Entities;
using RentNearBy.Core.Entities.Social;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Buddy;
using RentNearBy.Core.Models.Outings;

namespace RentNearBy.Infrastructure.Data;

public class ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : DbContext(options)
{
    public DbSet<User> Users { get; set; }
    public DbSet<Session> Sessions { get; set; }
    public DbSet<Admin> Admins { get; set; }
    public DbSet<AdminSession> AdminSessions { get; set; }
    public DbSet<District> Districts { get; set; }
    public DbSet<City> Cities { get; set; }
    public DbSet<StayType> StayTypes { get; set; }
    public DbSet<StayRegistrationType> StayRegistrationTypes { get; set; }
    public DbSet<StayListing> StayListings { get; set; }
    public DbSet<StayRoom> StayRooms { get; set; }
    public DbSet<StayPhoto> StayPhotos { get; set; }
    public DbSet<StayJob> StayJobs { get; set; }
    public DbSet<StayQuoteProfile> StayQuoteProfiles { get; set; }
    public DbSet<StayQuoteTermsAcceptance> StayQuoteTermsAcceptances { get; set; }
    public DbSet<StayQuoteCounter> StayQuoteCounters { get; set; }
    public DbSet<StayQuoteIssue> StayQuoteIssues { get; set; }
    public DbSet<TaxiVehicleType> TaxiVehicleTypes { get; set; }
    public DbSet<TaxiListing> TaxiListings { get; set; }
    public DbSet<TaxiRoute> TaxiRoutes { get; set; }
    public DbSet<TaxiPhoto> TaxiPhotos { get; set; }
    public DbSet<JobDepartment> JobDepartments { get; set; }
    public DbSet<JobRole> JobRoles { get; set; }
    public DbSet<JobType> JobTypes { get; set; }
    public DbSet<JobShiftType> JobShiftTypes { get; set; }
    public DbSet<JobSalaryType> JobSalaryTypes { get; set; }
    public DbSet<DeviceToken> DeviceTokens { get; set; }
    public DbSet<NotificationLog> NotificationLogs { get; set; }
    public DbSet<DistrictBanner> DistrictBanners { get; set; }
    public DbSet<BannerDismissal> BannerDismissals { get; set; }
    public DbSet<ReportReason> ReportReasons { get; set; }
    public DbSet<ListingReport> ListingReports { get; set; }
    public DbSet<AdminDeviceToken> AdminDeviceTokens { get; set; }
    public DbSet<Conversation> Conversations { get; set; }
    public DbSet<Message> Messages { get; set; }
    public DbSet<UserBlock> UserBlocks { get; set; }
    public DbSet<AppFeatureFlag> AppFeatureFlags { get; set; }
    public DbSet<AppTab> AppTabs { get; set; }
    public DbSet<PhotoSafetySetting> PhotoSafetySettings { get; set; }
    public DbSet<PhotoSafetyDay> PhotoSafetyDays { get; set; }
    public DbSet<AppVersionConfig> AppVersionConfigs { get; set; }
    public DbSet<Coupon> Coupons { get; set; }
    public DbSet<CouponRedemption> CouponRedemptions { get; set; }
    public DbSet<Plan> Plans { get; set; }
    public DbSet<PlanFeature> PlanFeatures { get; set; }
    public DbSet<PlanPrice> PlanPrices { get; set; }
    public DbSet<UserPlan> UserPlans { get; set; }
    public DbSet<PlanPurchase> PlanPurchases { get; set; }
    public DbSet<PaymentEvent> PaymentEvents { get; set; }
    public DbSet<PlaySubscription> PlaySubscriptions { get; set; }
    public DbSet<NotificationEvent> NotificationEvents { get; set; }
    public DbSet<NotificationRead> NotificationReads { get; set; }
    public DbSet<DeletedAccountRecord> DeletedAccountRecords { get; set; }
    public DbSet<Role> Roles { get; set; }
    public DbSet<RoleChangeRequest> RoleChangeRequests { get; set; }
    public DbSet<Trip> Trips { get; set; }
    public DbSet<TripPlace> TripPlaces { get; set; }
    public DbSet<TripEnquiry> TripEnquiries { get; set; }
    public DbSet<TripOffer> TripOffers { get; set; }
    public DbSet<TripPushLog> TripPushLogs { get; set; }
    public DbSet<TripProblemLog> TripProblemLogs { get; set; }
    public DbSet<TripShortlistItem> TripShortlistItems { get; set; }
    public DbSet<OutboxMessage> OutboxMessages { get; set; }
    public DbSet<TripReminderRun> TripReminderRuns { get; set; }
    public DbSet<FriendPostSend> FriendPostSends { get; set; }
    public DbSet<UserPhoto> UserPhotos { get; set; }
    public DbSet<FaceCheck> FaceChecks { get; set; }
    public DbSet<FaceVerification> FaceVerifications { get; set; }
    public DbSet<CloudinaryDeletion> CloudinaryDeletions { get; set; }
    public DbSet<OfficialChatMessage> OfficialChatMessages { get; set; }
    public DbSet<OfficialChatRead> OfficialChatReads { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<Admin>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(a => a.PhoneNumber).IsUnique();
            e.Property(a => a.FailedLogins).HasDefaultValue(0);
            e.Property(a => a.CreatedAt).HasDefaultValueSql("now()");
            e.Property(a => a.UpdatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<AdminSession>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(s => s.CreatedAt).HasDefaultValueSql("now()");
            e.Property(s => s.IsActive).HasDefaultValue(true);
            e.HasOne(s => s.Admin)
             .WithMany(a => a.Sessions)
             .HasForeignKey(s => s.AdminId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(s => s.AdminId);
            e.HasIndex(s => s.ExpiresAt);
            e.HasIndex(s => s.LoggedOutAt, "ix_adminsessions_loggedout").HasFilter("\"IsActive\" = false");
        });

        modelBuilder.Entity<User>(e =>
        {
            e.HasKey(u => u.Id);
            e.Property(u => u.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(u => u.PhoneNumber).IsUnique();
            e.Property(u => u.CreatedAt).HasDefaultValueSql("now()");
            e.Property(u => u.UpdatedAt).HasDefaultValueSql("now()");
            // Backs AdminHandlers.GetUsers' OrderByDescending(CreatedAt) — an unbounded-growth
            // table with no other index covering this sort.
            e.HasIndex(u => u.CreatedAt);
            e.Property(u => u.RoleId).HasDefaultValue(UserRoles.SeekerId);
            e.Property(u => u.RoleCorrectionUsed).HasDefaultValue(false);
            // A tracked update of a user read before the send must not write the old time back.
            e.Property(u => u.LastFeedbackAt).Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.HasIndex(u => u.RoleId);
            e.Property(u => u.PlayAccountKey).HasMaxLength(64);
            e.HasIndex(u => u.PlayAccountKey, "ix_users_play_account_key")
             .IsUnique()
             .HasFilter("\"PlayAccountKey\" IS NOT NULL");
            // Written on insert and by SetUsernameIfNullAsync only: a whole-row Update of a stale entity must not touch it.
            e.Property(u => u.Username).HasMaxLength(Usernames.MaxLength)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.HasIndex(u => u.Username, Usernames.UniqueIndex)
             .IsUnique()
             .HasFilter("\"Username\" IS NOT NULL");
            e.HasOne(u => u.Role)
             .WithMany()
             .HasForeignKey(u => u.RoleId)
             .OnDelete(DeleteBehavior.Restrict);
            // Lifetime counters: only TripCompletionCounter writes them (atomic +1). Ignored by SaveChanges so a
            // whole-row Update of a stale User can never move them back.
            e.Property(u => u.CompletedTripsCount).HasDefaultValue(0)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(u => u.CompletedBookingsCount).HasDefaultValue(0)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            // Profile picture: only the photo SQL statements write these, never SaveChanges.
            e.Property(u => u.ProfilePhotoUrl).HasMaxLength(500)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(u => u.ProfilePhotoPath).HasMaxLength(300)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(u => u.ProfilePhotoUpdatedAt)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            // Photo check: only the face SQL and the photo-change reset write these.
            e.Property(u => u.FaceStatus).HasMaxLength(10).HasDefaultValue(FaceStatuses.None).IsRequired()
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(u => u.FaceVerifiedAt)
             .Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
            e.Property(u => u.Gender).HasMaxLength(6);
            e.Property(u => u.BirthMonth).HasColumnType("smallint");
            e.Property(u => u.BirthYear).HasColumnType("smallint");
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_users_gender", $"\"Gender\" IN ({RentNearBy.Core.Models.Social.SocialGenders.SqlList})");
                t.HasCheckConstraint("ck_users_birthmonth", "\"BirthMonth\" BETWEEN 1 AND 12");
                t.HasCheckConstraint("ck_users_birthyear", $"\"BirthYear\" BETWEEN {RentNearBy.Core.Models.Social.SocialLimits.BirthYearMin} AND {RentNearBy.Core.Models.Social.SocialLimits.BirthYearMax}");
                t.HasCheckConstraint("ck_users_birthpair", "(\"BirthMonth\" IS NULL) = (\"BirthYear\" IS NULL)");
                t.HasCheckConstraint("ck_users_completedtrips_nonneg", "\"CompletedTripsCount\" >= 0");
                t.HasCheckConstraint("ck_users_completedbookings_nonneg", "\"CompletedBookingsCount\" >= 0");
                t.HasCheckConstraint("ck_users_profilephoto_pair", "(\"ProfilePhotoUrl\" IS NULL) = (\"ProfilePhotoPath\" IS NULL)");
                t.HasCheckConstraint("ck_users_facestatus", $"\"FaceStatus\" IN ({FaceStatuses.SqlList})");
            });
        });

        // HasData, not DataSeeder: rows must exist in the migration before the Users.RoleId FK is added.
        modelBuilder.Entity<Role>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Key).HasMaxLength(16).IsRequired();
            e.HasIndex(r => r.Key).IsUnique();
            e.Property(r => r.Name).IsRequired();
            e.Property(r => r.Description).IsRequired();
            e.HasData(
                new Role { Id = UserRoles.SeekerId, Key = UserRoles.Seeker, Name = "Traveller", Description = "Plan trips, find stays and taxis", SortOrder = 1, IsActive = true },
                new Role { Id = UserRoles.StayOwnerId, Key = UserRoles.StayOwner, Name = "Stay Owner", Description = "List your stay", SortOrder = 4, IsActive = true },
                new Role { Id = UserRoles.TaxiDriverId, Key = UserRoles.TaxiDriver, Name = "Taxi Driver", Description = "List your taxi", SortOrder = 5, IsActive = true });
        });

        modelBuilder.Entity<RoleChangeRequest>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(r => r.Status).HasMaxLength(16).HasDefaultValue(RoleChangeRequestStatuses.Pending);
            e.Property(r => r.RejectionReason).HasMaxLength(300);
            e.Property(r => r.RequestedAt).HasDefaultValueSql("now()");

            e.HasOne(r => r.User)
             .WithMany()
             .HasForeignKey(r => r.UserId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(r => r.FromRole)
             .WithMany()
             .HasForeignKey(r => r.FromRoleId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(r => r.ToRole)
             .WithMany()
             .HasForeignKey(r => r.ToRoleId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(r => r.ReviewedByAdmin)
             .WithMany()
             .HasForeignKey(r => r.ReviewedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(r => new { r.UserId, r.RequestedAt });
            e.HasIndex(r => new { r.Status, r.RequestedAt, r.Id }).IsDescending(false, true, true);
            e.HasIndex(r => r.UserId, "ix_rolechangerequests_user_pending")
             .IsUnique()
             .HasFilter("\"Status\" = 'PENDING'");
        });

        modelBuilder.Entity<Session>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(s => s.CreatedAt).HasDefaultValueSql("now()");
            e.Property(s => s.IsActive).HasDefaultValue(true);
            e.Property(s => s.RevokeReason).HasMaxLength(SessionRevokeReasons.MaxLength);
            e.HasIndex(s => s.UserId);
            e.HasIndex(s => s.ExpiresAt);
            e.HasIndex(s => s.LoggedOutAt, "ix_sessions_loggedout").HasFilter("\"IsActive\" = false");
            e.HasOne(s => s.User)
             .WithMany()
             .HasForeignKey(s => s.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<District>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(d => new { d.StateName, d.Name }).IsUnique(); // district name unique per state (same name can exist in different states)
            e.Property(d => d.CreatedAt).HasDefaultValueSql("now()");
            e.Property(d => d.StateName).IsRequired();
            e.Property(d => d.IsActive).HasDefaultValue(false);
            e.HasIndex(d => d.IsActive);
            e.Property(d => d.BusinessOnboardingEnabled).HasDefaultValue(false);
            e.Property(d => d.Boundary).HasColumnType("geometry(Geometry, 4326)");
            // Partial spatial index — only active districts in the GiST tree.
            // GetContext does: WHERE IsActive = true AND ST_Contains(Boundary, point)
            // Smaller index (active-only) means faster R-tree traversal than indexing all 700.
            e.HasIndex(d => d.Boundary)
             .HasMethod("gist")
             .HasDatabaseName("ix_districts_boundary_active_gist")
             .HasFilter("\"IsActive\" = true");
        });

        modelBuilder.Entity<City>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(c => c.CreatedAt).HasDefaultValueSql("now()");
            // Stored, indexed lower(Name) — mirrors the Location computed-column pattern used by
            // StayListing below. Makes city-name uniqueness genuinely case-insensitive at
            // the DB level (a plain unique index on Name lets "Rishikesh" and "rishikesh" both insert
            // as separate rows under concurrent requests) and turns case-insensitive lookups into an
            // index seek instead of a per-row lower() scan.
            e.Property<string>("NameLower")
             .HasComputedColumnSql("lower(\"Name\")", stored: true);
            // Seed rows are identified by CityKey, so same-name villages of one district are all kept;
            // name uniqueness only guards rows created at runtime (CityKey null).
            e.HasIndex(new[] { "DistrictId", "NameLower" }, "ix_cities_district_namelower_unique")
             .IsUnique()
             .HasFilter("\"CityKey\" IS NULL");
            e.HasIndex(new[] { "DistrictId", "NameLower" }, "ix_cities_district_namelower");
            e.Property(c => c.CityKey);
            e.HasIndex(c => c.CityKey)
             .IsUnique()
             .HasFilter("\"CityKey\" IS NOT NULL")
             .HasDatabaseName("ix_cities_citykey_unique");
            e.HasOne(c => c.District)
             .WithMany(d => d.Cities)
             .HasForeignKey(c => c.DistrictId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StayType>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(t => t.Name).IsUnique();
            e.Property(t => t.CreatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<StayRegistrationType>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(t => t.Code).HasMaxLength(StayRegistrationRules.CodeMax).IsRequired();
            e.Property(t => t.Name).HasMaxLength(StayRegistrationRules.TypeNameMax).IsRequired();
            e.Property(t => t.HelpText).HasMaxLength(StayRegistrationRules.HelpTextMax);
            e.Property(t => t.RequiresOtherName).HasDefaultValue(false);
            // Sentinel true, so an explicit false is still sent on insert.
            e.Property(t => t.IsActive).HasDefaultValue(true).HasSentinel(true);
            e.Property(t => t.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(t => t.Code).IsUnique().HasDatabaseName("ix_stayregistrationtypes_code");
            e.HasIndex(t => t.Name).IsUnique().HasDatabaseName("ix_stayregistrationtypes_name");
        });

        modelBuilder.Entity<ReportReason>(e =>
        {
            e.ToTable(t => t.HasCheckConstraint("ck_reportreasons_scope", $"\"Scope\" IN ({ReportScopes.SqlList})"));
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(r => r.Scope).HasMaxLength(10).IsRequired().HasDefaultValue(ReportScopes.Listing);
            e.HasIndex(r => new { r.Scope, r.Name }, "ix_reportreasons_scope_name").IsUnique();
            e.Property(r => r.CreatedAt).HasDefaultValueSql("now()");
        });

        modelBuilder.Entity<ListingReport>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(r => r.CreatedAt).HasDefaultValueSql("now()");
            e.Property(r => r.Status).HasDefaultValue("Pending");

            e.HasOne(r => r.Reason)
             .WithMany(rr => rr.Reports)
             .HasForeignKey(r => r.ReasonId)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(r => r.ResolvedByAdmin)
             .WithMany()
             .HasForeignKey(r => r.ResolvedByAdminId)
             .OnDelete(DeleteBehavior.SetNull);

            // Used by the auto-resolve hook and the first-pending-report check
            e.HasIndex(r => new { r.ListingId, r.ListingType, r.Status });
            // Used by the admin tab filter (?status=Pending|Reviewed|All)
            e.HasIndex(r => new { r.Status, r.CreatedAt, r.Id }).IsDescending(false, true, true);

            // Stops the same user filing >1 simultaneous Pending report on the same listing.
            // Partial unique index — race-safe under concurrent submits, unlike an app-level
            // check-then-insert which has a TOCTOU window.
            e.HasIndex(r => new { r.ReporterUserId, r.ListingId })
             .IsUnique()
             .HasDatabaseName("ix_listingreports_reporter_listing_pending")
             .HasFilter("\"Status\" = 'Pending'");
            e.HasIndex(r => new { r.ReporterUserId, r.CreatedAt, r.Id })
             .IsDescending(false, true, true)
             .HasDatabaseName("ix_listingreports_reporter_created");
            // Keyset page of the reports on one stay or taxi.
            e.HasIndex(r => new { r.ListingId, r.ListingType, r.CreatedAt, r.Id }, "ix_listingreports_listing_created")
             .IsDescending(false, false, true, true);
            e.Property(r => r.ReportedUsername).HasMaxLength(Usernames.MaxLength);
            e.Property(r => r.Context).HasMaxLength(10);
            // Person reports (buddy feature): reports of one person in 30 days, admin queue.
            e.HasIndex(r => new { r.ReportedUserId, r.CreatedAt }, "ix_listingreports_user_reported")
             .IsDescending(false, true)
             .HasFilter($"\"ListingType\" = '{ReportScopes.User}'");

            e.HasOne<TripEnquiry>()
             .WithMany()
             .HasForeignKey(r => r.TripEnquiryId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<Conversation>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(c => c.CreatedAt).HasDefaultValueSql("now()");
            e.Property(c => c.Status).HasDefaultValue("Active");
            e.Property(c => c.UnreadCountForRenter).HasDefaultValue(0);
            e.Property(c => c.UnreadCountForOwner).HasDefaultValue(0);

            // Powers the Chats-list query for both sides of a conversation.
            e.HasIndex(c => new { c.RenterId, c.LastMessageAt, c.Id }).IsDescending(false, true, true);
            e.HasIndex(c => new { c.OwnerId, c.LastMessageAt, c.Id }).IsDescending(false, true, true);

            // Race-safe under concurrent create attempts (double-tap, retry-on-timeout) —
            // the find-or-create check in CreateConversation is check-then-act at the app
            // level, so the DB constraint is what actually prevents a duplicate thread.
            e.HasIndex(c => new { c.RenterId, c.OwnerId, c.ListingType, c.ListingId })
             .IsUnique()
             .HasDatabaseName("ix_conversations_renter_owner_listing");
            // Retention (chat) walks the oldest threads.
            e.HasIndex(c => c.LastMessageAt, "ix_conversations_last_message");
        });

        modelBuilder.Entity<Message>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(m => m.CreatedAt).HasDefaultValueSql("now()");
            e.Property(m => m.PayloadJson).HasColumnType("jsonb");

            e.HasOne(m => m.Conversation)
             .WithMany(c => c.Messages)
             .HasForeignKey(m => m.ConversationId)
             .OnDelete(DeleteBehavior.Cascade);

            // Powers cursor-based history pagination.
            e.HasIndex(m => new { m.ConversationId, m.CreatedAt, m.Id });

            // Powers MarkReadBulkAsync's WHERE ConversationId=@id AND SenderId!=@me AND
            // ReadAt IS NULL — previously only benefited from the (ConversationId, CreatedAt)
            // index's leading column, then scanned the rest. Fires on every conversation-open
            // and every incoming message, so it's a hot path.
            e.HasIndex(m => new { m.ConversationId, m.SenderId, m.ReadAt });

            // Self-referencing: an answer points back at the question message it answers.
            e.HasOne<Message>()
             .WithMany()
             .HasForeignKey(m => m.RespondsToMessageId)
             .OnDelete(DeleteBehavior.Restrict);

            // At most one answer per question, enforced at the DB level (partial so it
            // never applies to the vast majority of messages that don't answer anything).
            e.HasIndex(m => m.RespondsToMessageId)
             .IsUnique()
             .HasDatabaseName("ix_messages_responds_to_unique")
             .HasFilter("\"RespondsToMessageId\" IS NOT NULL");

            // Same partial-unique shape as RespondsToMessageId above, for fresh (non-answer)
            // sends — a genuinely-concurrent double-invocation of the same compose attempt
            // (same sender, same conversation, same client-generated id) collapses to one row
            // instead of creating a real duplicate message both parties would see.
            e.HasIndex(m => new { m.ConversationId, m.SenderId, m.ClientMessageId })
             .IsUnique()
             .HasDatabaseName("ix_messages_client_message_id_unique")
             .HasFilter("\"ClientMessageId\" IS NOT NULL");
        });

        modelBuilder.Entity<UserBlock>(e =>
        {
            e.HasKey(b => b.Id);
            e.Property(b => b.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(b => b.CreatedAt).HasDefaultValueSql("now()");

            e.HasIndex(b => new { b.BlockerId, b.BlockedId }).IsUnique();
            e.HasIndex(b => new { b.BlockerId, b.CreatedAt, b.Id }, "ix_userblocks_blocker_created").IsDescending(false, true, true);
            e.HasIndex(b => b.BlockedId, "ix_userblocks_blocked");
            e.ToTable(t => t.HasCheckConstraint("ck_userblocks_not_self", "\"BlockerId\" <> \"BlockedId\""));
        });

        modelBuilder.Entity<AppFeatureFlag>(e =>
        {
            e.HasKey(f => f.Id);
            e.Property(f => f.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(f => f.FeatureKey).IsUnique();
            e.Property(f => f.PaymentProvider).HasMaxLength(16).IsRequired().HasDefaultValue(PaymentProviders.Play);

            e.HasOne(f => f.UpdatedByAdmin)
             .WithMany()
             .HasForeignKey(f => f.UpdatedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<PhotoSafetySetting>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).ValueGeneratedNever();
            e.Property(s => s.Reason).HasMaxLength(PhotoSafetyRules.ReasonMaxLength);
            e.HasOne(s => s.UpdatedByAdmin)
             .WithMany()
             .HasForeignKey(s => s.UpdatedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_photosafetysettings_single", FormattableString.Invariant($"\"Id\" = {PhotoSafetySetting.SingletonId}"));
                t.HasCheckConstraint("ck_photosafetysettings_threshold", FormattableString.Invariant(
                    $"\"Threshold\" >= {PhotoSafetyRules.MinThreshold} AND \"Threshold\" <= {PhotoSafetyRules.MaxThreshold}"));
            });
        });

        modelBuilder.Entity<PhotoSafetyDay>(e =>
        {
            e.HasKey(d => d.Day);
            e.Property(d => d.Day).ValueGeneratedNever();
        });

        modelBuilder.Entity<AppTab>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(t => t.TabKey).IsUnique();

            e.HasOne(t => t.UpdatedByAdmin)
             .WithMany()
             .HasForeignKey(t => t.UpdatedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<AppVersionConfig>(e =>
        {
            e.HasKey(v => v.Id);
            e.Property(v => v.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(v => v.Platform).IsUnique();
            e.Property(v => v.Platform).HasMaxLength(16);
            e.Property(v => v.MinVersionName).HasMaxLength(AppVersionRules.MaxVersionNameLength);
            e.Property(v => v.LatestVersionName).HasMaxLength(AppVersionRules.MaxVersionNameLength);
            e.Property(v => v.StoreUrl).HasMaxLength(AppVersionRules.MaxStoreUrlLength);
            e.Property(v => v.Message).HasMaxLength(AppVersionRules.MaxMessageLength);
            e.Property(v => v.Reason).HasMaxLength(AppVersionRules.MaxReasonLength);

            e.HasOne(v => v.UpdatedByAdmin)
             .WithMany()
             .HasForeignKey(v => v.UpdatedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
        });

        // ---- Plans (catalog, entitlement, purchases, coupons) ----

        modelBuilder.Entity<Plan>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(p => p.FeatureKey).HasMaxLength(16).IsRequired();
            e.Property(p => p.Code).HasMaxLength(32).IsRequired();
            e.Property(p => p.Name).HasMaxLength(40).IsRequired();
            e.Property(p => p.Tagline).HasMaxLength(120);
            e.Property(p => p.TrialDays).HasDefaultValue(0);
            e.Property(p => p.CreatedAt).HasDefaultValueSql("now()");
            e.Property(p => p.UpdatedAt).HasDefaultValueSql("now()");
            e.HasIndex(p => new { p.FeatureKey, p.Code }).IsUnique();
            // Exactly one default (free) plan per feature.
            e.HasIndex(p => p.FeatureKey, "ix_plans_default_per_feature")
             .IsUnique()
             .HasFilter("\"IsDefault\"");
            e.Property(p => p.PlayProductId).HasMaxLength(40);
            e.HasIndex(p => p.PlayProductId, "ix_plans_play_product")
             .IsUnique()
             .HasFilter("\"PlayProductId\" IS NOT NULL");
            e.ToTable(t => t.HasCheckConstraint("ck_plans_trial_days", "\"TrialDays\" BETWEEN 0 AND 30"));
        });

        modelBuilder.Entity<PlanFeature>(e =>
        {
            e.HasKey(f => f.Id);
            e.Property(f => f.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(f => f.Key).HasMaxLength(32).IsRequired();
            e.HasOne<Plan>()
             .WithMany(p => p.Features)
             .HasForeignKey(f => f.PlanId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(f => new { f.PlanId, f.Key }).IsUnique();
            e.ToTable(t => t.HasCheckConstraint("ck_planfeatures_value", "\"Value\" >= 0"));
        });

        modelBuilder.Entity<PlanPrice>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(p => p.RazorpayPlanId).HasMaxLength(64);
            e.Property(p => p.PlayBasePlanId).HasMaxLength(40);
            e.Property(p => p.PlayTrialOfferId).HasMaxLength(40);
            e.HasOne<Plan>()
             .WithMany(p => p.Prices)
             .HasForeignKey(p => p.PlanId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.PlanId, p.CycleMonths }).IsUnique();
            e.HasIndex(p => new { p.PlanId, p.PlayBasePlanId }, "ix_planprices_play_baseplan")
             .IsUnique()
             .HasFilter("\"PlayBasePlanId\" IS NOT NULL");
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_planprices_cycle", "\"CycleMonths\" = 1");
                t.HasCheckConstraint("ck_planprices_price", "\"PriceInr\" >= 1");
                t.HasCheckConstraint("ck_planprices_trial_offer", "\"PlayTrialOfferId\" IS NULL OR \"PlayBasePlanId\" IS NOT NULL");
            });
        });

        modelBuilder.Entity<UserPlan>(e =>
        {
            e.HasKey(u => u.Id);
            e.Property(u => u.Id).HasDefaultValueSql("gen_random_uuid()");
            // Postgres system column, no migration needed — a shadow uint property configured as a
            // row-version is what this Npgsql EF Core version's NpgsqlPostgresModelFinalizingConvention
            // maps to the xmin system column automatically (the older .UseXminAsConcurrencyToken()
            // helper doesn't exist in this package version). Two concurrent writers of the same row
            // can no longer both silently win: the loser gets a DbUpdateConcurrencyException.
            e.Property<uint>("xmin").IsRowVersion();
            e.Property(u => u.FeatureKey).HasMaxLength(16).IsRequired();
            e.Property(u => u.Source).HasMaxLength(16).IsRequired();
            e.Property(u => u.Status).HasMaxLength(16).IsRequired();
            e.Property(u => u.Note).HasMaxLength(300);
            e.Property(u => u.TotalPaidInr).HasDefaultValue(0);
            e.Property(u => u.TotalDays).HasDefaultValue(0);
            e.Property(u => u.PlayState).HasMaxLength(40);
            e.Property(u => u.CarryOverDays).HasDefaultValue(0);
            e.Property(u => u.CreatedAt).HasDefaultValueSql("now()");
            e.Property(u => u.UpdatedAt).HasDefaultValueSql("now()");
            // The lock drift sweep reads plan rows that changed in the last hours.
            e.HasIndex(u => u.UpdatedAt, "ix_userplans_updated");

            e.HasOne<User>()
             .WithMany()
             .HasForeignKey(u => u.UserId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<PlaySubscription>()
             .WithMany()
             .HasForeignKey(u => u.PlaySubscriptionId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Plan>()
             .WithMany()
             .HasForeignKey(u => u.PlayScheduledPlanId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne(u => u.Plan)
             .WithMany()
             .HasForeignKey(u => u.PlanId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Admin>()
             .WithMany()
             .HasForeignKey(u => u.GrantedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            // Race guards, not lookup helpers: one Active row per (user, feature), one trial ever per (user, feature).
            e.HasIndex(u => new { u.UserId, u.FeatureKey }, "ix_userplans_active_per_feature")
             .IsUnique()
             .HasFilter("\"Status\" = 'Active'");
            e.HasIndex(u => new { u.UserId, u.FeatureKey }, "ix_userplans_trial_once")
             .IsUnique()
             .HasFilter("\"Source\" = 'Trial'");
            // Expiry claim and reminder scans.
            e.HasIndex(u => new { u.Status, u.EndsAt }, "ix_userplans_status_endsat");
            // Admin history / trial eligibility.
            e.HasIndex(u => new { u.UserId, u.FeatureKey, u.CreatedAt }, "ix_userplans_user_feature_created")
             .IsDescending(false, false, true);
            e.HasIndex(u => u.PlanId);
            e.HasIndex(u => u.PlaySubscriptionId, "ix_userplans_play_subscription");
            e.HasIndex(u => u.PlayScheduledPlanId);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_userplans_window", "\"EndsAt\" > \"StartsAt\"");
                t.HasCheckConstraint("ck_userplans_carryover", "\"CarryOverDays\" >= 0");
            });
        });

        modelBuilder.Entity<PlanPurchase>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(p => p.FeatureKey).HasMaxLength(16).IsRequired();
            e.Property(p => p.PlanNameSnapshot).HasMaxLength(40).IsRequired();
            e.Property(p => p.Intent).HasMaxLength(16).IsRequired();
            e.Property(p => p.Provider).HasMaxLength(16).IsRequired();
            e.Property(p => p.Currency).HasMaxLength(3).HasDefaultValue("INR");
            e.Property(p => p.CouponCodeSnapshot).HasMaxLength(32);
            e.Property(p => p.Status).HasMaxLength(16).IsRequired();
            e.Property(p => p.RazorpayOrderId).HasMaxLength(64);
            e.Property(p => p.RazorpayPaymentId).HasMaxLength(64);
            e.Property(p => p.RazorpayRefundId).HasMaxLength(64);
            e.Property(p => p.GrantBlockedReason).HasMaxLength(32);
            e.Property(p => p.FailureReason).HasMaxLength(300);
            e.Property(p => p.FailedPaymentId).HasMaxLength(64);
            e.Property(p => p.ClientIdempotencyKey).HasMaxLength(64);
            e.Property(p => p.PlayOrderId).HasMaxLength(64);
            e.Property(p => p.PlayProductId).HasMaxLength(40);
            e.Property(p => p.PlayBasePlanId).HasMaxLength(40);
            e.Property(p => p.PlayOfferId).HasMaxLength(40);
            e.Property(p => p.PlayPurchaseSource).HasMaxLength(16);
            e.Property(p => p.CreatedAt).HasDefaultValueSql("now()");

            // SetNull, not Cascade: purchase rows are financial records kept (anonymised) after account deletion.
            e.HasOne<User>()
             .WithMany()
             .HasForeignKey(p => p.UserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Plan>()
             .WithMany()
             .HasForeignKey(p => p.PlanId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Coupon>()
             .WithMany()
             .HasForeignKey(p => p.CouponId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<UserPlan>()
             .WithMany()
             .HasForeignKey(p => p.GrantedUserPlanId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Admin>()
             .WithMany()
             .HasForeignKey(p => p.GrantedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<PlaySubscription>()
             .WithMany()
             .HasForeignKey(p => p.PlaySubscriptionId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(p => p.RazorpayOrderId, "ix_planpurchases_order")
             .IsUnique()
             .HasFilter("\"RazorpayOrderId\" IS NOT NULL");
            e.HasIndex(p => p.RazorpayPaymentId, "ix_planpurchases_payment")
             .IsUnique()
             .HasFilter("\"RazorpayPaymentId\" IS NOT NULL");
            e.HasIndex(p => p.RazorpayRefundId, "ix_planpurchases_refund")
             .IsUnique()
             .HasFilter("\"RazorpayRefundId\" IS NOT NULL");
            e.HasIndex(p => p.ClientIdempotencyKey, "ix_planpurchases_idempotency")
             .IsUnique()
             .HasFilter("\"ClientIdempotencyKey\" IS NOT NULL");
            // One open order per (user, feature): closes the concurrent create-order race.
            e.HasIndex(p => new { p.UserId, p.FeatureKey }, "ix_planpurchases_one_open")
             .IsUnique()
             .HasFilter("\"Status\" IN ('Created', 'Pending')");
            e.HasIndex(p => new { p.Status, p.CreatedAt }, "ix_planpurchases_status_created");
            // Two indexes lead with UserId (above and here) — both named explicitly, because an unnamed
            // HasIndex() on an identical property list silently resolves to the same index object
            // (last writer wins), the exact collision the old credit-pack purchase config warned about.
            e.HasIndex(p => new { p.UserId, p.CreatedAt, p.Id }, "ix_planpurchases_user_created")
             .IsDescending(false, true, true);
            e.HasIndex(p => new { p.CreatedAt, p.Id }, "ix_planpurchases_created_keyset")
             .IsDescending(true, true);
            e.HasIndex(p => p.PlanId);
            e.HasIndex(p => p.CouponId);
            e.HasIndex(p => p.GrantedUserPlanId);
            // One charge row per Google order (initial + every renewal).
            e.HasIndex(p => p.PlayOrderId, "ix_planpurchases_play_order")
             .IsUnique()
             .HasFilter("\"PlayOrderId\" IS NOT NULL");
            e.HasIndex(p => p.PlaySubscriptionId, "ix_planpurchases_play_subscription");
        });

        modelBuilder.Entity<PlaySubscription>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(s => s.FeatureKey).HasMaxLength(16);
            e.Property(s => s.PurchaseToken).HasMaxLength(1024).IsRequired();
            e.Property(s => s.ProductId).HasMaxLength(40).IsRequired();
            e.Property(s => s.PurchasedProductId).HasMaxLength(40).IsRequired();
            e.Property(s => s.DetachedReason).HasMaxLength(40);
            e.Property(s => s.BasePlanId).HasMaxLength(40);
            e.Property(s => s.OfferId).HasMaxLength(40);
            e.Property(s => s.LinkedPurchaseToken).HasMaxLength(1024);
            e.Property(s => s.ExpiredPurchaseToken).HasMaxLength(1024);
            e.Property(s => s.MappingStatus).HasMaxLength(16).IsRequired();
            e.Property(s => s.State).HasMaxLength(40).IsRequired();
            e.Property(s => s.AutoRenewEnabled).HasDefaultValue(false);
            e.Property(s => s.LatestOrderId).HasMaxLength(64);
            e.Property(s => s.AcknowledgementState).HasMaxLength(40).IsRequired();
            e.Property(s => s.AckAttempts).HasDefaultValue(0);
            e.Property(s => s.RegionCode).HasMaxLength(8);
            e.Property(s => s.ObfuscatedAccountId).HasMaxLength(64);
            e.Property(s => s.CancelReason).HasMaxLength(40);
            e.Property(s => s.DeferredProductId).HasMaxLength(40);
            e.Property(s => s.RecurringPriceCurrency).HasMaxLength(3);
            e.Property(s => s.PriceChangeState).HasMaxLength(40);
            e.Property(s => s.PriceChangeMode).HasMaxLength(40);
            e.Property(s => s.LastSyncError).HasMaxLength(300);
            e.Property(s => s.PendingServerAction).HasMaxLength(16);
            e.Property(s => s.PendingActionReason).HasMaxLength(300);
            e.Property(s => s.PendingActionAttempts).HasDefaultValue(0);
            e.Property(s => s.CreatedAt).HasDefaultValueSql("now()");
            e.Property(s => s.UpdatedAt).HasDefaultValueSql("now()");

            // SetNull, not Cascade: subscriptions are financial records kept (anonymised) after account deletion.
            e.HasOne<User>()
             .WithMany()
             .HasForeignKey(s => s.UserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Plan>()
             .WithMany()
             .HasForeignKey(s => s.PlanId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne<PlanPrice>()
             .WithMany()
             .HasForeignKey(s => s.PlanPriceId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(s => s.PurchaseToken, "ix_playsubscriptions_token").IsUnique();
            e.HasIndex(s => new { s.UserId, s.FeatureKey }, "ix_playsubscriptions_user_feature");
            e.HasIndex(s => new { s.State, s.ExpiryTime }, "ix_playsubscriptions_state_expiry");
            e.HasIndex(s => s.MappingStatus, "ix_playsubscriptions_mapping");
            e.HasIndex(s => s.PendingServerAction, "ix_playsubscriptions_pending_action")
             .HasFilter("\"PendingServerAction\" IS NOT NULL");
            e.HasIndex(s => s.LinkedPurchaseToken, "ix_playsubscriptions_linked_token");
            e.HasIndex(s => s.LastSyncedAt, "ix_playsubscriptions_last_synced");
            e.HasIndex(s => s.PlanId);
            e.HasIndex(s => s.PlanPriceId);
        });

        modelBuilder.Entity<PaymentEvent>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(p => p.EventId).HasMaxLength(128).IsRequired();
            e.Property(p => p.EventType).HasMaxLength(64).IsRequired();
            e.Property(p => p.RazorpayOrderId).HasMaxLength(64);
            e.Property(p => p.RazorpayPaymentId).HasMaxLength(64);
            e.Property(p => p.Provider).HasMaxLength(16).IsRequired().HasDefaultValue(PaymentProviders.Razorpay);
            e.Property(p => p.PlayPurchaseToken).HasMaxLength(1024);
            e.Property(p => p.PlayOrderId).HasMaxLength(64);
            e.Property(p => p.Outcome).HasMaxLength(32);
            e.Property(p => p.ReceivedAt).HasDefaultValueSql("now()");
            e.HasIndex(p => p.EventId).IsUnique();
            e.HasIndex(p => p.ReceivedAt);
            e.HasIndex(p => p.RazorpayOrderId);
            e.HasIndex(p => p.PlayPurchaseToken, "ix_paymentevents_play_token");
            e.HasIndex(p => p.PlayOrderId, "ix_paymentevents_play_order");
        });

        modelBuilder.Entity<Coupon>(e =>
        {
            e.HasKey(c => c.Id);
            e.Property(c => c.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(c => c.Code).HasMaxLength(32).IsRequired();
            e.Property(c => c.Kind).HasMaxLength(16).IsRequired();
            e.Property(c => c.FeatureKey).HasMaxLength(16);
            e.Property(c => c.AllowedPlanIds).HasColumnType("uuid[]");
            e.Property(c => c.PerUserLimit).HasDefaultValue(1);
            e.Property(c => c.RedemptionCount).HasDefaultValue(0);
            e.Property(c => c.Status).HasMaxLength(16).IsRequired();
            e.Property(c => c.CampaignLabel).HasMaxLength(80);
            e.Property(c => c.CreatedAt).HasDefaultValueSql("now()");
            e.Property(c => c.UpdatedAt).HasDefaultValueSql("now()");
            e.HasOne<Admin>()
             .WithMany()
             .HasForeignKey(c => c.CreatedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasIndex(c => c.Code).IsUnique();
            e.HasIndex(c => c.Status);
            // At most one auto-apply coupon per feature.
            e.HasIndex(c => c.FeatureKey, "ix_coupons_autoapply_per_feature")
             .IsUnique()
             .HasFilter("\"AutoApply\" AND \"Status\" = 'Active'");
            e.ToTable(t => t.HasCheckConstraint("ck_coupons_value",
                "(\"Kind\" = 'Percent' AND \"Value\" BETWEEN 1 AND 100) OR (\"Kind\" <> 'Percent' AND \"Value\" >= 0)"));
        });

        modelBuilder.Entity<CouponRedemption>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(r => r.Status).HasMaxLength(16).IsRequired();
            e.Property(r => r.CreatedAt).HasDefaultValueSql("now()");
            e.Property(r => r.UpdatedAt).HasDefaultValueSql("now()");

            e.HasOne(r => r.Coupon)
             .WithMany()
             .HasForeignKey(r => r.CouponId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>()
             .WithMany()
             .HasForeignKey(r => r.UserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<PlanPurchase>()
             .WithMany()
             .HasForeignKey(r => r.PurchaseId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(r => r.PurchaseId).IsUnique();
            // Closes the last-slot / double-use race for the same user.
            e.HasIndex(r => new { r.CouponId, r.UserId }, "ix_couponredemptions_coupon_user_active")
             .IsUnique()
             .HasFilter("\"Status\" IN ('Reserved', 'Consumed')");
            e.HasIndex(r => r.UserId);
        });

        modelBuilder.Entity<StayListing>(e =>
        {
            e.HasKey(s => s.Id);
            e.Property(s => s.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property<uint>("xmin").IsRowVersion(); // see the matching comment on UserPlan above
            e.Property(s => s.CreatedAt).HasDefaultValueSql("now()");
            e.Property(s => s.UpdatedAt).HasDefaultValueSql("now()");

            e.Property(s => s.Name).HasMaxLength(80);
            e.Property(s => s.Facilities).HasColumnType("text[]").HasDefaultValueSql("'{}'::text[]");
            e.Property(s => s.Description).HasMaxLength(300);
            e.Property(s => s.RegistrationTypeId).IsRequired();
            e.Property(s => s.RegistrationTypeName).IsRequired().HasMaxLength(StayRegistrationRules.TypeNameMax);
            e.Property(s => s.RegistrationOtherName).HasMaxLength(StayRegistrationRules.OtherNameMax);
            e.Property(s => s.RegistrationNumber).IsRequired().HasMaxLength(StayRegistrationRules.RegistrationMax);
            e.Property(s => s.Gstin).HasMaxLength(StayRegistrationRules.GstinLength);
            e.Property(s => s.Address).HasMaxLength(500);
            e.Property(s => s.Landmark).HasMaxLength(120);
            e.Property(s => s.CancellationPolicy).HasMaxLength(16);
            e.Property(s => s.Status).HasMaxLength(16).HasDefaultValue(StayStatuses.Draft);
            e.Property(s => s.EverApproved).HasDefaultValue(false);
            e.Property(s => s.AcceptingGuests).HasDefaultValue(true);
            e.Property(s => s.RejectedReason).HasMaxLength(300);
            e.Property(s => s.PriorityRank).HasDefaultValue((short)0);
            e.Property(s => s.IsFeatured).HasDefaultValue(false);
            e.Property(s => s.UpiId).HasMaxLength(60);
            e.Property(s => s.WhatsAppNumber).HasMaxLength(10);
            e.Property(s => s.TripEnquiriesReceived).HasDefaultValue(0);
            e.Property(s => s.TripEnquiriesAnsweredIn24h).HasDefaultValue(0);

            e.HasOne(s => s.User)
             .WithMany()
             .HasForeignKey(s => s.UserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(s => s.StayType)
             .WithMany(t => t.StayListings)
             .HasForeignKey(s => s.StayTypeId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(s => s.RegistrationType)
             .WithMany(t => t.StayListings)
             .HasForeignKey(s => s.RegistrationTypeId)
             .IsRequired()
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(s => s.District)
             .WithMany()
             .HasForeignKey(s => s.DistrictId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(s => s.City)
             .WithMany()
             .HasForeignKey(s => s.CityId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasOne<Admin>()
             .WithMany()
             .HasForeignKey(s => s.ReviewedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            // One stay per account while not deleted; also serves as the UserId FK index.
            e.HasIndex(s => s.UserId, "ix_staylistings_user_live")
             .IsUnique()
             .HasFilter("\"IsDeleted\" = false");
            e.HasIndex(s => s.DistrictId);
            e.HasIndex(s => s.CityId);
            e.HasIndex(s => s.StayTypeId);
            e.HasIndex(s => s.RegistrationTypeId);
            e.HasIndex(s => s.Slug).IsUnique();
            e.HasIndex(s => new { s.UserId, s.IsDeleted });
            // Admin review queue.
            e.HasIndex(s => new { s.Status, s.SubmittedAt });

            // NULL while lat/lng are unset; the GiST index and nearby SQL skip those rows.
            e.Property<NetTopologySuite.Geometries.Point?>("Location")
             .HasColumnType("geography(Point, 4326)")
             .HasComputedColumnSql(
                 "ST_SetSRID(ST_MakePoint(\"Longitude\"::float8, \"Latitude\"::float8), 4326)::geography",
                 stored: true);
            e.HasIndex("Location")
             .HasMethod("gist")
             .HasDatabaseName("ix_staylistings_location_gist");

            // Partial: Stays browse keyset pagination, live = Approved + accepting.
            e.HasIndex(s => new { s.DistrictId, s.PriorityRank, s.CreatedAt })
             .IsDescending(false, true, true)
             .HasDatabaseName("ix_staylistings_browse_district_created")
             .HasFilter("\"Status\" = 'Approved' AND \"AcceptingGuests\" = true AND \"IsDeleted\" = false");
            e.HasIndex(s => new { s.DistrictId, s.CityId, s.PriorityRank, s.CreatedAt })
             .IsDescending(false, false, true, true)
             .HasDatabaseName("ix_staylistings_browse_district_city_created")
             .HasFilter("\"Status\" = 'Approved' AND \"AcceptingGuests\" = true AND \"IsDeleted\" = false");
            e.HasIndex(s => new { s.DistrictId, s.PriorityRank, s.MinPricePerNight })
             .IsDescending(false, true, false)
             .HasDatabaseName("ix_staylistings_browse_district_price")
             .HasFilter("\"Status\" = 'Approved' AND \"AcceptingGuests\" = true AND \"IsDeleted\" = false");
            // Partial: Home "Recently added" stays (district-free, paid rank first, then newest).
            e.HasIndex(s => new { s.PriorityRank, s.CreatedAt }, "ix_staylistings_recent_active")
             .IsDescending(true, true)
             .HasFilter("\"Status\" = 'Approved' AND \"AcceptingGuests\" = true AND \"IsDeleted\" = false");

            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_staylistings_min_price_range", "\"MinPricePerNight\" IS NULL OR (\"MinPricePerNight\" >= 100 AND \"MinPricePerNight\" <= 9900000)");
                t.HasCheckConstraint("ck_staylistings_status", "\"Status\" IN ('Draft', 'PendingReview', 'Approved', 'Rejected')");
            });
        });

        modelBuilder.Entity<StayRoom>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(r => r.CreatedAt).HasDefaultValueSql("now()");
            e.Property(r => r.UpdatedAt).HasDefaultValueSql("now()");
            e.Property(r => r.RoomName).HasMaxLength(StayRoomNames.MaxLength).IsRequired();
            e.Property(r => r.Meals).HasMaxLength(12).IsRequired();
            e.HasOne<StayListing>()
             .WithMany(s => s.Rooms)
             .HasForeignKey(r => r.StayListingId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => new { r.StayListingId, r.RoomIndex }).IsUnique();
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_stayrooms_price_range", "\"PricePerNight\" >= 100 AND \"PricePerNight\" <= 9900000");
                t.HasCheckConstraint("ck_stayrooms_max_guests", "\"MaxGuests\" >= 1 AND \"MaxGuests\" <= 4");
                t.HasCheckConstraint("ck_stayrooms_room_name", "\"RoomName\" IN ('Standard', 'Deluxe', 'Premium', 'Suite', 'Family Room', 'Executive', 'Dormitory')");
            });
        });

        modelBuilder.Entity<StayPhoto>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(p => p.UploadedAt).HasDefaultValueSql("now()");
            e.HasOne<StayListing>()
             .WithMany(s => s.Photos)
             .HasForeignKey(p => p.StayListingId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => p.StayListingId);
        });

        modelBuilder.Entity<TaxiPhoto>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(p => p.UploadedAt).HasDefaultValueSql("now()");
            e.Property(p => p.PhotoUrl).IsRequired().HasMaxLength(500);
            e.Property(p => p.FilePath).IsRequired().HasMaxLength(500);
            e.HasOne<TaxiListing>()
             .WithMany(t => t.Photos)
             .HasForeignKey(p => p.TaxiListingId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(p => new { p.TaxiListingId, p.PhotoOrder }, "ix_taxiphotos_listing_order");
        });

        // ---- Stay Jobs ----

        ConfigureJobLookup<JobDepartment>(modelBuilder, uniqueName: true);
        ConfigureJobLookup<JobType>(modelBuilder, uniqueName: true);
        ConfigureJobLookup<JobShiftType>(modelBuilder, uniqueName: true);
        ConfigureJobLookup<JobSalaryType>(modelBuilder, uniqueName: true);
        ConfigureJobLookup<JobRole>(modelBuilder, uniqueName: false);

        modelBuilder.Entity<JobRole>(e =>
        {
            e.HasOne(r => r.Department)
             .WithMany()
             .HasForeignKey(r => r.JobDepartmentId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(r => new { r.JobDepartmentId, r.Name }).IsUnique();
        });

        // StayListingId and UserId carry no FK, so the Jobs module can be dropped on its own.
        modelBuilder.Entity<StayJob>(e =>
        {
            e.HasKey(j => j.Id);
            e.Property(j => j.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(j => j.CreatedAt).HasDefaultValueSql("now()");
            e.Property(j => j.UpdatedAt).HasDefaultValueSql("now()");
            e.Property(j => j.Title).HasMaxLength(StayJobRules.TitleMax).IsRequired();
            e.Property(j => j.Description).HasMaxLength(StayJobRules.DescriptionMax).IsRequired();
            e.Property(j => j.Status).HasMaxLength(16).HasDefaultValue(StayJobStatuses.Active);
            e.Property(j => j.ContactPhone).HasMaxLength(StayJobRules.PhoneLength).IsRequired();
            e.Property(j => j.WhatsAppNumber).HasMaxLength(StayJobRules.PhoneLength).IsRequired();

            e.HasOne(j => j.Department)
             .WithMany()
             .HasForeignKey(j => j.JobDepartmentId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(j => j.Role)
             .WithMany()
             .HasForeignKey(j => j.JobRoleId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(j => j.JobType)
             .WithMany()
             .HasForeignKey(j => j.JobTypeId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(j => j.ShiftType)
             .WithMany()
             .HasForeignKey(j => j.JobShiftTypeId)
             .OnDelete(DeleteBehavior.Restrict);
            e.HasOne(j => j.SalaryType)
             .WithMany()
             .HasForeignKey(j => j.JobSalaryTypeId)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasIndex(j => j.StayListingId);
            e.HasIndex(j => new { j.UserId, j.Status, j.CreatedAt, j.Id }, "ix_stayjobs_owner_list")
             .IsDescending(false, false, true, true);
            e.HasIndex(j => new { j.Status, j.CreatedAt })
             .IsDescending(false, true)
             .HasDatabaseName("ix_stayjobs_status_created");
            e.HasIndex(j => j.ClosedAt, "ix_stayjobs_closed").HasFilter("\"Status\" = 'Closed'");
            e.HasIndex(j => j.StayListingId, "ix_stayjobs_active_stay").HasFilter("\"Status\" = 'Active'");

            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_stayjobs_status", "\"Status\" IN ('Active', 'Inactive', 'Closed')");
                t.HasCheckConstraint("ck_stayjobs_salary", "\"MinSalary\" >= 100 AND \"MaxSalary\" >= \"MinSalary\" AND \"MaxSalary\" <= 9900000");
                t.HasCheckConstraint("ck_stayjobs_min_exp", "\"MinimumExperienceYears\" BETWEEN 0 AND 20");
            });
        });

        // ---- Taxi ----

        modelBuilder.Entity<TaxiVehicleType>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(t => t.Name).HasMaxLength(TaxiLimits.VehicleTypeNameMax).IsRequired();
            e.Property(t => t.Category).HasMaxLength(20).IsRequired();
            // Sentinel true, so an explicit false is still sent on insert.
            e.Property(t => t.IsActive).HasDefaultValue(true).HasSentinel(true);
            e.Property(t => t.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(t => t.Name).IsUnique().HasDatabaseName("ix_taxivehicletypes_name");
            e.ToTable(t => t.HasCheckConstraint("ck_taxivehicletypes_category",
                "\"Category\" IN ('Hatchback', 'Sedan', 'SUV', 'MUV', 'TempoTraveller', 'Bus')"));
        });

        modelBuilder.Entity<TaxiListing>(e =>
        {
            e.HasKey(t => t.Id);
            e.Property(t => t.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property<uint>("xmin").IsRowVersion(); // see the matching comment on UserPlan above
            e.Property(t => t.CreatedAt).HasDefaultValueSql("now()");
            e.Property(t => t.UpdatedAt).HasDefaultValueSql("now()");

            e.Property(t => t.NumberPlate).HasMaxLength(TaxiPlate.MaxLength);
            e.Property(t => t.PlatePhotoUrl).HasMaxLength(500);
            e.Property(t => t.PlatePhotoPath).HasMaxLength(500);
            e.Property(t => t.DisplayPhotoUrl).HasMaxLength(500);
            e.Property(t => t.DisplayPhotoPath).HasMaxLength(500);
            e.Property(t => t.ContactPhone).HasMaxLength(TaxiLimits.PhoneLength);
            e.Property(t => t.WhatsAppNumber).HasMaxLength(TaxiLimits.PhoneLength);
            e.Property(t => t.DrivingLicenceNumberEnc).IsRequired().HasMaxLength(TaxiIdentityRules.DlEncMaxLength);
            e.Property(t => t.DateOfBirth).IsRequired().HasColumnType("date");
            e.Property(t => t.Latitude).HasColumnType("numeric(9,6)");
            e.Property(t => t.Longitude).HasColumnType("numeric(9,6)");
            e.Property(t => t.Status).HasMaxLength(16).HasDefaultValue(TaxiStatuses.Draft);
            e.Property(t => t.EverApproved).HasDefaultValue(false);
            // Sentinel true, so an explicit false is still sent on insert.
            e.Property(t => t.IsAvailable).HasDefaultValue(true).HasSentinel(true);
            e.Property(t => t.RejectedReason).HasMaxLength(300);
            e.Property(t => t.PriorityRank).HasDefaultValue((short)0);
            e.Property(t => t.IsFeatured).HasDefaultValue(false);
            e.Property(t => t.TripLeadsReceived).HasDefaultValue(0);
            e.Property(t => t.TripLeadsAnsweredInApp).HasDefaultValue(0);
            e.Property(t => t.RatingSum).HasDefaultValue(0);
            e.Property(t => t.RatingCount).HasDefaultValue(0);
            e.Property(t => t.RidesCompleted).HasDefaultValue(0);
            e.Property(t => t.RingNotificationsOn).HasDefaultValue(false);
            e.Property(t => t.RingMissStreak).HasDefaultValue((short)0);

            e.HasOne(t => t.User)
             .WithMany()
             .HasForeignKey(t => t.UserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(t => t.VehicleType)
             .WithMany(v => v.TaxiListings)
             .HasForeignKey(t => t.VehicleTypeId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(t => t.District)
             .WithMany()
             .HasForeignKey(t => t.DistrictId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Restrict);

            e.HasOne(t => t.City)
             .WithMany()
             .HasForeignKey(t => t.CityId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            e.HasOne<Admin>()
             .WithMany()
             .HasForeignKey(t => t.ReviewedByAdminId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            // One taxi per account while not deleted; also serves as the UserId FK index.
            e.HasIndex(t => t.UserId, "ix_taxilistings_user_live")
             .IsUnique()
             .HasFilter("\"IsDeleted\" = false");
            // One live taxi per plate; closes the check-then-insert race in UpsertBasic.
            e.HasIndex(t => t.NumberPlate, "ix_taxilistings_plate_live")
             .IsUnique()
             .HasFilter("\"IsDeleted\" = false AND \"NumberPlate\" IS NOT NULL");
            e.HasIndex(t => t.VehicleTypeId);
            e.HasIndex(t => t.DistrictId);
            e.HasIndex(t => t.CityId);
            e.HasIndex(t => t.Slug).IsUnique();
            e.HasIndex(t => new { t.UserId, t.IsDeleted });
            // Admin review queue.
            e.HasIndex(t => new { t.Status, t.SubmittedAt });

            // NULL while lat/lng are unset.
            e.Property<NetTopologySuite.Geometries.Point?>("Location")
             .HasColumnType("geography(Point, 4326)")
             .HasComputedColumnSql(
                 "ST_SetSRID(ST_MakePoint(\"Longitude\"::float8, \"Latitude\"::float8), 4326)::geography",
                 stored: true);
            e.HasIndex("Location")
             .HasMethod("gist")
             .HasDatabaseName("ix_taxilistings_location_gist");

            // Base pin on a 2 km grid (lat 0.018 deg, lng widened by cos(lat)); the taxi feed measures from this, never the exact pin.
            e.Property<NetTopologySuite.Geometries.Point?>("LocationCoarse")
             .HasColumnType("geography(Point, 4326)")
             .HasComputedColumnSql(
                 "ST_SetSRID(ST_MakePoint(" +
                 "round(\"Longitude\"::float8 / (0.018 / greatest(cos(radians(round(\"Latitude\"::float8 / 0.018) * 0.018)), 0.01)))" +
                 " * (0.018 / greatest(cos(radians(round(\"Latitude\"::float8 / 0.018) * 0.018)), 0.01)), " +
                 "round(\"Latitude\"::float8 / 0.018) * 0.018), 4326)::geography",
                 stored: true);
            e.HasIndex("LocationCoarse")
             .HasMethod("gist")
             .HasDatabaseName("ix_taxilistings_location_coarse_gist");

            // Partial: local view (paid rank first, then cheapest) and the route-search join; public = Approved + available.
            e.HasIndex(t => new { t.DistrictId, t.PriorityRank, t.MinFare }, "ix_taxilistings_browse_district_fare")
             .IsDescending(false, true, false)
             .HasFilter("\"Status\" = 'Approved' AND \"IsAvailable\" = true AND \"IsDeleted\" = false");
            e.HasIndex(t => new { t.DistrictId, t.CityId, t.PriorityRank, t.MinFare }, "ix_taxilistings_browse_district_city_fare")
             .IsDescending(false, false, true, false)
             .HasFilter("\"Status\" = 'Approved' AND \"IsAvailable\" = true AND \"IsDeleted\" = false");
            e.HasIndex(t => t.Id, "ix_taxilistings_public_id")
             .HasFilter("\"Status\" = 'Approved' AND \"IsAvailable\" = true AND \"IsDeleted\" = false");
            // Trip Taxi page: rate-set drivers of a district, paid rank first then cheapest day rate.
            e.HasIndex(t => new { t.DistrictId, t.PriorityRank, t.LocalDayRate }, "ix_taxilistings_trip_browse")
             .IsDescending(false, true, false)
             .HasFilter("\"Status\" = 'Approved' AND \"IsAvailable\" = true AND \"IsDeleted\" = false AND \"LocalDayRate\" IS NOT NULL");

            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_taxilistings_local_day_rate_range", "\"LocalDayRate\" IS NULL OR (\"LocalDayRate\" >= 100 AND \"LocalDayRate\" <= 9900000)");
                t.HasCheckConstraint("ck_taxilistings_local_day_km_range", "\"LocalDayKm\" IS NULL OR (\"LocalDayKm\" >= 0 AND \"LocalDayKm\" <= 1000)");
                t.HasCheckConstraint("ck_taxilistings_status", "\"Status\" IN ('Draft', 'PendingReview', 'Approved', 'Rejected')");
                t.HasCheckConstraint("ck_taxilistings_seats", "\"Seats\" IS NULL OR \"Seats\" IN (4, 6, 7, 12)");
                t.HasCheckConstraint("ck_taxilistings_plate",
                    "\"NumberPlate\" IS NULL OR \"NumberPlate\" ~ '^([A-Z]{2}[0-9]{1,2}[A-Z]{1,3}[0-9]{4}|[0-9]{2}BH[0-9]{4}[A-Z]{1,2})$'");
                t.HasCheckConstraint("ck_taxilistings_min_fare_range", "\"MinFare\" IS NULL OR (\"MinFare\" >= 100 AND \"MinFare\" <= 9900000)");
                t.HasCheckConstraint("ck_taxilistings_ringmiss", "\"RingMissStreak\" >= 0");
            });
        });

        modelBuilder.Entity<TaxiRoute>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(r => r.CreatedAt).HasDefaultValueSql("now()");
            e.Property(r => r.UpdatedAt).HasDefaultValueSql("now()");
            e.Property(r => r.FromName).HasMaxLength(TaxiLimits.PlaceNameMax).IsRequired();
            e.Property(r => r.FromLabel).HasMaxLength(TaxiLimits.PlaceLabelMax);
            e.Property(r => r.ToName).HasMaxLength(TaxiLimits.PlaceNameMax).IsRequired();
            e.Property(r => r.ToLabel).HasMaxLength(TaxiLimits.PlaceLabelMax);
            e.Property(r => r.FromLatitude).HasColumnType("numeric(9,6)");
            e.Property(r => r.FromLongitude).HasColumnType("numeric(9,6)");
            e.Property(r => r.ToLatitude).HasColumnType("numeric(9,6)");
            e.Property(r => r.ToLongitude).HasColumnType("numeric(9,6)");
            e.Property(r => r.TripType).HasMaxLength(12).IsRequired();
            e.Property(r => r.CityKeysChosen).HasDefaultValue(false);

            e.HasOne<TaxiListing>()
             .WithMany(t => t.Routes)
             .HasForeignKey(r => r.TaxiListingId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(r => new { r.TaxiListingId, r.RouteIndex }).IsUnique();
            // Taxi request matcher and pickup list: routes by resolved city keys.
            e.HasIndex(r => new { r.ToCityKey, r.FromCityKey }, "ix_taxiroutes_to_from_city")
             .IncludeProperties(r => r.TaxiListingId)
             .HasFilter("\"ToCityKey\" IS NOT NULL AND \"FromCityKey\" IS NOT NULL AND NOT \"HiddenByPlan\"");

            // Both ends as geography for the route search (TaxiListingRepository.SearchByRoutePagedAsync).
            e.Property<NetTopologySuite.Geometries.Point?>("FromPoint")
             .HasColumnType("geography(Point, 4326)")
             .HasComputedColumnSql(
                 "ST_SetSRID(ST_MakePoint(\"FromLongitude\"::float8, \"FromLatitude\"::float8), 4326)::geography",
                 stored: true);
            e.Property<NetTopologySuite.Geometries.Point?>("ToPoint")
             .HasColumnType("geography(Point, 4326)")
             .HasComputedColumnSql(
                 "ST_SetSRID(ST_MakePoint(\"ToLongitude\"::float8, \"ToLatitude\"::float8), 4326)::geography",
                 stored: true);
            e.HasIndex("FromPoint")
             .HasMethod("gist")
             .HasDatabaseName("ix_taxiroutes_from_gist");
            e.HasIndex("ToPoint")
             .HasMethod("gist")
             .HasDatabaseName("ix_taxiroutes_to_gist");

            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_taxiroutes_fare_range", "\"Fare\" >= 100 AND \"Fare\" <= 9900000");
                t.HasCheckConstraint("ck_taxiroutes_trip_type", "\"TripType\" IN ('OneWay', 'RoundTrip')");
            });
        });

        modelBuilder.Entity<DeviceToken>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(d => d.CreatedAt).HasDefaultValueSql("now()");
            e.Property(d => d.UpdatedAt).HasDefaultValueSql("now()");
            e.HasOne(d => d.User)
             .WithMany()
             .HasForeignKey(d => d.UserId)
             .OnDelete(DeleteBehavior.Cascade);
            // FB-62: (UserId, IsValid) also serves the UserId lookups and the FK.
            e.HasIndex(d => new { d.UserId, d.IsValid });
            e.HasIndex(d => d.UpdatedAt, "ix_devicetokens_updated");
            e.HasIndex(d => d.Token);
        });

        modelBuilder.Entity<AdminDeviceToken>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(d => d.CreatedAt).HasDefaultValueSql("now()");
            e.Property(d => d.UpdatedAt).HasDefaultValueSql("now()");
            e.HasOne(d => d.Admin)
             .WithMany()
             .HasForeignKey(d => d.AdminId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(d => new { d.AdminId, d.IsValid });
            e.HasIndex(d => d.UpdatedAt, "ix_admindevicetokens_updated");
            e.HasIndex(d => d.Token);
        });

        modelBuilder.Entity<NotificationLog>(e =>
        {
            e.HasKey(n => n.Id);
            e.Property(n => n.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(n => n.SentAt).HasDefaultValueSql("now()");
            e.HasOne(n => n.User)
             .WithMany()
             .HasForeignKey(n => n.UserId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(n => new { n.UserId, n.Type, n.SentAt });
            e.HasIndex(n => n.SentAt, "ix_notificationlogs_sent");
        });

        modelBuilder.Entity<DistrictBanner>(e =>
        {
            e.HasKey(b => b.Id);
            e.Property(b => b.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(b => b.CreatedAt).HasDefaultValueSql("now()");
            e.HasIndex(b => b.DistrictId).IsUnique();
            e.HasOne(b => b.District)
             .WithMany()
             .HasForeignKey(b => b.DistrictId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TripEnquiry>(e =>
        {
            const string open = "\"Status\" IN " + TripEnquiryStatuses.OpenSqlList;
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property<uint>("xmin").IsRowVersion(); // see the matching comment on UserPlan above
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");

            e.Property(x => x.Kind).HasMaxLength(8).IsRequired();
            e.Property(x => x.ListingName).HasMaxLength(120).IsRequired();
            e.Property(x => x.DaysJson).HasColumnType("jsonb");
            e.Property(x => x.CheckIn).HasColumnType("date");
            e.Property(x => x.CheckOut).HasColumnType("date");
            e.Property(x => x.ContextJson).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb");
            e.Property(x => x.Status).HasMaxLength(24).IsRequired();
            e.Property(x => x.FailReason).HasMaxLength(24);
            e.Property(x => x.IsUrgent).HasDefaultValue(false);
            e.Property(x => x.DriverFareEditCount).HasDefaultValue((short)0);
            e.Property(x => x.DriverNote).HasMaxLength(300);
            e.Property(x => x.TollExtra).HasDefaultValue(false);
            e.Property(x => x.PickupTime).HasMaxLength(5);
            e.Property(x => x.PickupPlace).HasMaxLength(80);
            e.Property(x => x.CancelReason).HasMaxLength(300);
            e.Property(x => x.CityLeg).HasColumnType("smallint");
            e.Property(x => x.StepKey).HasMaxLength(24);
            e.Property(x => x.RemindedOn).HasColumnType("date");
            // Hot rows are updated in place (status, reminder date): leave room on the page so the updates stay HOT.
            e.HasAnnotation("Npgsql:StorageParameter:fillfactor", 85);

            e.HasOne<Trip>()
             .WithMany()
             .HasForeignKey(x => x.TripId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<User>()
             .WithMany()
             .HasForeignKey(x => x.TravellerUserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<User>()
             .WithMany()
             .HasForeignKey(x => x.OwnerUserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Conversation>()
             .WithMany()
             .HasForeignKey(x => x.ConversationId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.SetNull);

            // One open stay ask per (trip, stay): stay rows are keyed by check-in / check-out dates and never write Day.
            e.HasIndex(x => new { x.TripId, x.ListingId }, TripEnquiryIndexes.OpenStay)
             .IsUnique()
             .HasFilter(open + $" AND \"Kind\" = '{TripEnquiryKinds.Stay}'");
            // One open local row per (trip, driver, city leg); every local lead writes CityLeg (NULL is distinct in Postgres).
            e.HasIndex(x => new { x.TripId, x.Kind, x.ListingId, x.CityLeg }, TripEnquiryIndexes.OpenTaxi)
             .IsUnique()
             .HasFilter(open + $" AND \"Kind\" = '{TripEnquiryKinds.Taxi}' AND \"Day\" IS NULL");
            e.HasIndex(x => new { x.OwnerUserId, x.Status, x.CreatedAt }, "ix_tripenquiries_owner_status")
             .IsDescending(false, false, true);
            e.HasIndex(x => new { x.TravellerUserId, x.CreatedAt }, "ix_tripenquiries_traveller")
             .IsDescending(false, true);
            e.HasIndex(x => x.TripId, "ix_tripenquiries_trip");
            e.HasIndex(x => x.ExpiresAt, "ix_tripenquiries_expires").HasFilter("\"Status\" IN ('Asked','Offered','Countered')");
            // Idempotent bulk send: one row per (traveller, request key, listing).
            e.HasIndex(x => new { x.TravellerUserId, x.ClientRequestId, x.ListingId }, "ux_tripenquiries_client_request")
             .IsUnique()
             .HasFilter("\"ClientRequestId\" IS NOT NULL");
            // Morning host reminder: unanswered rows of one host.
            e.HasIndex(x => x.OwnerUserId, "ix_tripenquiries_hostreminder")
             .IncludeProperties(x => new { x.RemindedOn, x.ExpiresAt })
             .HasFilter("\"Status\" IN ('Asked','Countered')");
            // Final no-reply push: expired rows not yet announced to the traveller (a row without a StepKey gets the generic line).
            e.HasIndex(x => x.TravellerUserId, "ix_tripenquiries_final")
             .HasFilter("\"Status\" = 'Expired' AND \"FinalPushedAt\" IS NULL");
            // Reminder run: "step already settled" probe per shortlist or enquiry row; without it the planner hashes a full scan of the table per chunk.
            e.HasIndex(x => new { x.TripId, x.StepKey }, "ix_tripenquiries_settled")
             .HasFilter("\"Status\" IN ('ConfirmedByBoth','BookedByTraveller')");
            e.HasIndex(x => x.ContextJson, "ix_tripenquiries_context_journey")
             .HasMethod("gin")
             .HasOperators("jsonb_path_ops")
             .HasFilter($"\"Kind\" = '{TripEnquiryKinds.Taxi}' AND \"TripId\" IS NOT NULL AND \"Day\" IS NOT NULL");
            e.HasIndex(x => x.ConversationId, "ix_tripenquiries_conversation")
             .HasFilter("\"ConversationId\" IS NOT NULL");
            e.HasIndex(x => new { x.TravellerUserId, x.Kind, x.ListingId }, "ix_tripenquiries_traveller_listing")
             .HasFilter(open);
            e.HasIndex(x => x.UpdatedAt, "ix_tripenquiries_orphan").HasFilter("\"TripId\" IS NULL");
            e.HasIndex(x => x.UpdatedAt, "ix_tripenquiries_closed_updated").HasFilter(RetentionSql.ClosedEnquiry);
            // Timer predicates (TripTimerService passes 2, 3, 8), each matched exactly by a partial index.
            e.HasIndex(x => x.CheckIn, "ix_tripenquiries_urgent")
             .HasFilter("NOT \"IsUrgent\" AND \"CheckIn\" IS NOT NULL AND " + open);
            e.HasIndex(x => x.CheckIn, "ix_tripenquiries_checkin_unconfirmed")
             .HasFilter("\"CheckIn\" IS NOT NULL AND \"Status\" IN ('Asked','Offered','Countered')");
            e.HasIndex(x => x.CreatedAt, "ix_tripenquiries_asked")
             .HasFilter("\"Status\" = 'Asked'");
            e.HasIndex(x => x.BookedByTravellerAt, "ix_tripenquiries_booked_silence")
             .HasFilter("\"Status\" = 'BookedByTraveller'");
            e.HasIndex(x => x.ExpiresAt, "ix_tripenquiries_faresent_expires")
             .HasFilter("\"Status\" = 'FareSent'");
            e.HasIndex(x => new { x.ListingId, x.Status }, "ix_tripenquiries_listing_status");

            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_tripenquiries_kind", "\"Kind\" IN ('Stay','Taxi')");
                t.HasCheckConstraint("ck_tripenquiries_status", "\"Status\" IN " + TripEnquiryStatuses.AllSqlList);
                t.HasCheckConstraint("ck_tripenquiries_amounts",
                    "(\"AgreedTotal\" IS NULL OR \"AgreedTotal\" >= 0)"
                    + " AND (\"DriverFare\" IS NULL OR \"DriverFare\" >= 0) AND (\"AgreedFare\" IS NULL OR \"AgreedFare\" >= 0)"
                    + " AND (\"ListedRateSnapshot\" IS NULL OR \"ListedRateSnapshot\" >= 0)");
            });
        });

        modelBuilder.Entity<TripShortlistItem>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.StepKey).HasMaxLength(24).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(8).IsRequired();
            e.Property(x => x.ListingName).HasMaxLength(120).IsRequired();
            e.Property(x => x.LegIndex).HasColumnType("smallint");
            e.Property(x => x.State).HasMaxLength(10).IsRequired();
            e.Property(x => x.ClosedReason).HasMaxLength(12);
            e.Property(x => x.RemindedOn).HasColumnType("date");
            e.HasAnnotation("Npgsql:StorageParameter:fillfactor", 85);

            e.HasOne<Trip>()
             .WithMany()
             .HasForeignKey(x => x.TripId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.TripId, x.StepKey, x.ListingId }, "ux_shortlist_active_listing")
             .IsUnique()
             .HasFilter("\"State\" = 'Active'");
            e.HasIndex(x => x.ClosedAt, "ix_shortlist_closed_at").HasFilter("\"State\" IN ('Closed','Booked')");
            e.HasIndex(x => x.TravellerUserId, "ix_shortlist_active_user")
             .IncludeProperties(x => new { x.RemindedOn, x.ClosesAt, x.TripId })
             .HasFilter("\"State\" = 'Active'");
            e.HasIndex(x => x.ClosesAt, "ix_shortlist_closes").HasFilter("\"State\" IN ('Active','Sent')");
            e.HasIndex(x => new { x.TripId, x.StepKey }, "ix_shortlist_trip_step");
            e.HasIndex(x => new { x.ListingId, x.State }, "ix_shortlist_listing");
            e.HasIndex(x => x.TravellerUserId, "ix_shortlist_final")
             .HasFilter("\"State\" = 'Closed' AND \"ClosedReason\" = 'NoReply' AND \"FinalPushedAt\" IS NULL");

            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_shortlist_kind", "\"Kind\" IN ('Stay','Taxi','Car')");
                t.HasCheckConstraint("ck_shortlist_state", "\"State\" IN ('Active','Sent','Closed','Booked')");
            });
        });

        modelBuilder.Entity<OutboxMessage>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.Key).HasMaxLength(120).IsRequired();
            e.Property(x => x.Exchange).HasMaxLength(40).IsRequired();
            e.Property(x => x.RoutingKey).HasMaxLength(40).IsRequired();
            e.Property(x => x.Payload).HasColumnType("text").IsRequired();
            e.Property(x => x.LastError).HasMaxLength(300);
            e.Property(x => x.Attempts).HasDefaultValue((short)0);
            // Rows are claimed and stamped in place: vacuum early.
            e.HasAnnotation(StorageParameters.VacuumScaleFactor, StorageParameters.BusyVacuumScaleFactor);
            e.HasIndex(x => x.Key, "ux_outbox_key").IsUnique();
            e.HasIndex(x => new { x.NextAttemptAt, x.Id }, "ix_outbox_due").HasFilter("\"PublishedAt\" IS NULL");
            e.HasIndex(x => x.PublishedAt, "ix_outbox_published").HasFilter("\"PublishedAt\" IS NOT NULL");
        });

        modelBuilder.Entity<TripReminderRun>(e =>
        {
            e.HasKey(x => x.RunDate);
            e.Property(x => x.RunDate).HasColumnType("date").ValueGeneratedNever();
        });

        modelBuilder.Entity<TripOffer>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property<uint>("xmin").IsRowVersion(); // see the matching comment on UserPlan above
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.Kind).HasMaxLength(16).IsRequired();
            e.Property(x => x.CheckIn).HasColumnType("date");
            e.Property(x => x.CheckOut).HasColumnType("date");
            e.Property(x => x.LinesJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.Inclusions).HasMaxLength(200);
            e.Property(x => x.BalanceNote).HasMaxLength(120);
            e.Property(x => x.CancellationText).HasMaxLength(300);
            e.Property(x => x.Note).HasMaxLength(300);
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.Adults);
            e.Property(x => x.Kids);

            e.HasOne(x => x.Enquiry)
             .WithMany()
             .HasForeignKey(x => x.TripEnquiryId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(x => new { x.TripEnquiryId, x.CreatedAt }, "ix_tripoffers_enquiry")
             .IsDescending(false, true);
            e.HasIndex(x => x.ValidUntil, "ix_tripoffers_valid").HasFilter("\"Status\" = 'Pending'");
            e.HasIndex(x => x.CreatedAt, "ix_tripoffers_closed").HasFilter("\"Status\" IN ('Expired','Declined','Superseded')");
        });

        // Configured after both entities exist: an enquiry points at its accepted offer.
        modelBuilder.Entity<TripEnquiry>()
            .HasOne<TripOffer>()
            .WithMany()
            .HasForeignKey(x => x.AcceptedOfferId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);

        modelBuilder.Entity<TripPushLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.SentAt).HasDefaultValueSql("now()");
            e.Property(x => x.DedupeKey).HasMaxLength(80).IsRequired();
            e.Property(x => x.Kind).HasMaxLength(40).IsRequired();
            e.HasIndex(x => x.DedupeKey, "ix_trippushlogs_key").IsUnique();
            e.HasIndex(x => x.SentAt, "ix_trippushlogs_sent");
            e.HasOne<Trip>()
             .WithMany()
             .HasForeignKey(x => x.TripId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TripProblemLog>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.Kind).HasMaxLength(24).IsRequired();
            e.Property(x => x.Note).HasMaxLength(300);
            e.HasIndex(x => x.TripId, "ix_tripproblemlogs_trip");
            e.HasIndex(x => x.TripEnquiryId, "ix_tripproblemlogs_enquiry").HasFilter("\"TripEnquiryId\" IS NOT NULL");
            e.HasOne<Trip>()
             .WithMany()
             .HasForeignKey(x => x.TripId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<BannerDismissal>(e =>
        {
            e.HasKey(d => new { d.UserId, d.BannerId });
            e.HasIndex(d => d.DismissedAt);
            e.Property(d => d.DismissedAt).HasDefaultValueSql("now()");
            e.HasOne(d => d.Banner)
             .WithMany(b => b.Dismissals)
             .HasForeignKey(d => d.BannerId)
             .OnDelete(DeleteBehavior.Cascade);
            e.HasOne(d => d.User)
             .WithMany()
             .HasForeignKey(d => d.UserId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<NotificationEvent>(e =>
        {
            e.HasKey(n => n.Id);
            e.Property(n => n.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(n => n.CreatedAt).HasDefaultValueSql("now()");
            e.Property(n => n.ActionArgumentsJson).HasColumnType("jsonb");

            // A notification with no owner is meaningless — Cascade, not SetNull, deliberately:
            // SetNull would silently turn a deleted user's personal notification into what looks
            // like a broadcast-to-everyone (TargetUserId == null already means "broadcast").
            e.HasOne(n => n.TargetUser)
             .WithMany()
             .HasForeignKey(n => n.TargetUserId)
             .IsRequired(false)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasIndex(n => new { n.TargetUserId, n.CreatedAt, n.Id }).IsDescending(false, true, true);
            // Retention (RetentionRunner) walks the oldest rows.
            e.HasIndex(n => n.CreatedAt, "ix_notificationevents_created");
        });

        // Read watermark: "mark all read" moves it; unread counts only rows after it (NotificationInbox).
        modelBuilder.Entity<User>().Property<DateTime?>(NotificationInbox.ReadUpToProperty);

        modelBuilder.Entity<NotificationRead>(e =>
        {
            e.HasKey(r => new { r.UserId, r.NotificationId });
            e.Property(r => r.ReadAt).HasDefaultValueSql("now()");

            e.HasOne(r => r.User)
             .WithMany()
             .HasForeignKey(r => r.UserId)
             .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(r => r.Notification)
             .WithMany()
             .HasForeignKey(r => r.NotificationId)
             .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeletedAccountRecord>(e =>
        {
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasDefaultValueSql("gen_random_uuid()");
            e.HasIndex(r => r.PhoneNumber);
            e.HasIndex(r => r.DeletedAt); // powers the purge job's cutoff scan
            e.Property(r => r.Role).HasMaxLength(20).IsRequired().HasDefaultValue(UserRoles.Seeker);
            e.Property(r => r.DrivingLicenceNumberEnc).HasMaxLength(TaxiIdentityRules.DlEncMaxLength);
            e.Property(r => r.DateOfBirth).HasColumnType("date");
            e.Property(r => r.StayRegistrationTypeName).HasMaxLength(StayRegistrationRules.TypeNameMax);
            e.Property(r => r.StayRegistrationOtherName).HasMaxLength(StayRegistrationRules.OtherNameMax);
            e.Property(r => r.StayRegistrationNumber).HasMaxLength(StayRegistrationRules.RegistrationMax);
            e.Property(r => r.StayGstin).HasMaxLength(StayRegistrationRules.GstinLength);
            e.Property(r => r.Username).HasMaxLength(Usernames.MaxLength);
            e.HasIndex(r => r.Username, "ix_deletedaccountrecords_username").HasFilter("\"Username\" IS NOT NULL");
            // Seeker carry-over for a returning phone (IReturningAccount).
            e.Property(r => r.Gender).HasMaxLength(6);
            e.Property(r => r.BirthMonth).HasColumnType("smallint");
            e.Property(r => r.BirthYear).HasColumnType("smallint");
            e.Property(r => r.BlockedByUserIds).HasColumnType("uuid[]").HasDefaultValueSql("'{}'::uuid[]").IsRequired();
            e.Property(r => r.BannedTripIds).HasColumnType("uuid[]").HasDefaultValueSql("'{}'::uuid[]").IsRequired();
            e.Property(r => r.CreatesLast24h).HasColumnType("smallint").HasDefaultValue((short)0);
            e.ToTable(t => t.HasCheckConstraint("ck_deletedaccountrecords_blockers",
                $"cardinality(\"BlockedByUserIds\") <= {OutingLimits.DeletedAccountBlockersMax}"));
        });

        TaxiWaysModel.Configure(modelBuilder);
        TaxiRequestModel.Configure(modelBuilder);
        OutingFeatureModel.Configure(modelBuilder);
        FriendFeatureModel.Configure(modelBuilder);
        BuddyFeatureModel.Configure(modelBuilder);
        SocialFeatureModel.Configure(modelBuilder);
        FaceFeatureModel.Configure(modelBuilder);
        modelBuilder.Entity<PopularRoute>(e =>
        {
            e.ToTable("PopularRoutes", t => t.HasCheckConstraint("ck_popularroutes_pair", "\"FromCityKey\" <> \"ToCityKey\""));
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.FromCityName).HasMaxLength(PopularRouteLimits.CityNameMax).IsRequired();
            e.Property(x => x.ToCityName).HasMaxLength(PopularRouteLimits.CityNameMax).IsRequired();
            e.Property(x => x.IsActive).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            // The ordered pair is unique: a duplicate is refused by the database (race safe).
            e.HasIndex(x => new { x.FromCityKey, x.ToCityKey }, "ux_popularroutes_pair").IsUnique();
            e.HasIndex(x => new { x.SortOrder, x.Id }, "ix_popularroutes_order");
        });

        OwnerFeatureModel.Configure(modelBuilder);
        StayQuoteFeatureModel.Configure(modelBuilder);

    }

    private static void ConfigureJobLookup<T>(ModelBuilder modelBuilder, bool uniqueName) where T : JobLookupBase
    {
        modelBuilder.Entity<T>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasDefaultValueSql("gen_random_uuid()");
            e.Property(x => x.Name).HasMaxLength(StayJobRules.LookupNameMax).IsRequired();
            // Sentinel true, so an explicit false is still sent on insert.
            e.Property(x => x.IsActive).HasDefaultValue(true).HasSentinel(true);
            e.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
            e.Property(x => x.UpdatedAt).HasDefaultValueSql("now()");
            if (uniqueName) e.HasIndex(x => x.Name).IsUnique();
        });
    }
}
