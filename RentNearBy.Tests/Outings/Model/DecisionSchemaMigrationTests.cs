using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Tests.Outings.Model;

public class DecisionSchemaMigrationTests
{
    private static ApplicationDbContext NewContext() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite())
        .Options);

    private static IReadOnlyList<MigrationOperation> Up(ApplicationDbContext db)
    {
        var assembly = db.GetService<IMigrationsAssembly>();
        var type = Assert.Single(assembly.Migrations).Value;
        return assembly.CreateMigration(type, db.Database.ProviderName!).UpOperations;
    }

    private static ITable SnapshotTable(ApplicationDbContext db, string name)
    {
        // The assembly caches one snapshot whose model finalizes in place: build a fresh one per call.
        var cached = db.GetService<IMigrationsAssembly>().ModelSnapshot!;
        var snapshot = (ModelSnapshot)Activator.CreateInstance(cached.GetType())!;
        IModel model = ((IMutableModel)snapshot.Model).FinalizeModel();
        model = db.GetService<IModelRuntimeInitializer>().Initialize(model, designTime: true, validationLogger: null);
        return model.GetRelationalModel().Tables.Single(t => t.Name == name);
    }

    [Fact]
    public void The_migration_creates_the_own_district_columns_without_index_or_key()
    {
        using var db = NewContext();
        var up = Up(db);
        var table = Assert.Single(up.OfType<CreateTableOperation>(), t => t.Name == "UserProfiles");

        var id = Assert.Single(table.Columns, c => c.Name == "OwnDistrictId");
        Assert.Equal("uuid", id.ColumnType);
        Assert.True(id.IsNullable);
        var at = Assert.Single(table.Columns, c => c.Name == "OwnDistrictSetAt");
        Assert.Equal("timestamp with time zone", at.ColumnType);
        Assert.True(at.IsNullable);

        Assert.DoesNotContain(table.ForeignKeys, k => k.Columns.Contains("OwnDistrictId"));
        Assert.DoesNotContain(up.OfType<CreateIndexOperation>(), i => i.Table == "UserProfiles" && i.Columns.Contains("OwnDistrictId"));
    }

    [Fact]
    public void The_migration_and_the_snapshot_have_no_vehicle_access_or_host_lives_here()
    {
        using var db = NewContext();
        var stays = Assert.Single(Up(db).OfType<CreateTableOperation>(), t => t.Name == "StayListings");
        Assert.DoesNotContain(stays.Columns, c => c.Name is "VehicleAccess" or "HostLivesHere");

        var snapshot = SnapshotTable(db, "StayListings");
        Assert.Null(snapshot.FindColumn("VehicleAccess"));
        Assert.Null(snapshot.FindColumn("HostLivesHere"));
        Assert.NotNull(SnapshotTable(db, "UserProfiles").FindColumn("OwnDistrictId"));
        Assert.NotNull(SnapshotTable(db, "UserProfiles").FindColumn("OwnDistrictSetAt"));
    }

    [Fact]
    public void The_explore_feed_column_and_indexes_survive_the_regeneration()
    {
        using var db = NewContext();
        var up = Up(db);
        var trips = Assert.Single(up.OfType<CreateTableOperation>(), t => t.Name == "Trips");
        var feedAt = Assert.Single(trips.Columns, c => c.Name == "FeedAt");
        Assert.False(feedAt.IsNullable);
        Assert.True(feedAt.IsStored);
        Assert.NotNull(feedAt.ComputedColumnSql);

        var names = up.OfType<CreateIndexOperation>().Select(i => i.Name).ToHashSet();
        string[] kept =
        [
            "ix_trips_feed_at", "ix_trips_feed_city_at", "ix_trips_feed_popular", "ix_trips_feed_district_events", "ix_trips_feed_new",
            "ix_userprofiles_state_active", "ix_userprofiles_active", "IX_Trips_DistrictId",
        ];
        Assert.All(kept, n => Assert.Contains(n, names));
        Assert.DoesNotContain("ix_userprofiles_state", names);
    }
}
