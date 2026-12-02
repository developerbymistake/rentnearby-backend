using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Tests.Support.Outings;

// The design-time EF model (no database) and the repo paths the model, guard and contract sample tests read.
public static class OutingModel
{
    private static readonly Lazy<IModel> Built = new(() =>
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=design_only", o => o.UseNetTopologySuite())
            .Options);
        return db.GetService<IDesignTimeModel>().Model;
    });

    public static IModel Model => Built.Value;

    public static IEntityType Entity<T>() => Model.FindEntityType(typeof(T))!;

    public static IIndex Index<T>(string name)
    {
        var matches = Entity<T>().GetIndexes().Where(i => i.GetDatabaseName() == name).ToList();
        Assert.Single(matches);
        return matches[0];
    }

    public static string[] Columns(IIndex index) => index.Properties.Select(p => p.Name).ToArray();

    public static string[] Include(IIndex index) => (index.GetIncludeProperties() ?? []).ToArray();

    // true per column = DESC. An index with no direction set is all ascending.
    public static bool[] Descending(IIndex index)
    {
        var d = index.IsDescending;
        if (d is null) return new bool[index.Properties.Count];
        return d.Count == 0 ? Enumerable.Repeat(true, index.Properties.Count).ToArray() : d.ToArray();
    }

    public static string Check<T>(string name)
    {
        var matches = Entity<T>().GetCheckConstraints().Where(c => c.ModelName == name).ToList();
        Assert.Single(matches);
        return matches[0].Sql;
    }

    public static string[] CheckNames<T>() => Entity<T>().GetCheckConstraints().Select(c => c.ModelName).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    public static string[] IndexNames<T>() => Entity<T>().GetIndexes().Select(i => i.GetDatabaseName()!).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    public static string[] ColumnNames<T>() => Entity<T>().GetProperties().Select(p => p.Name).ToArray();

    public static string[] TableNames() => Model.GetEntityTypes().Select(e => e.GetTableName()).Where(n => n != null).Select(n => n!).Distinct().ToArray();

    public static object? StorageParameter<T>(string annotation) => Entity<T>().FindAnnotation(annotation)?.Value;

    // F:/.../Backend (the folder that holds RentNearBy.Api, RentNearBy.Core, RentNearBy.Infrastructure, RentNearBy.Tests).
    public static string Root => RepoRoot();

    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "..", ".."));

    public static string SamplesDir => Path.Combine(Root, "RentNearBy.Tests", "Outings", "Model", "Samples");

    // Every .cs file under a folder of the repo; an absent folder (a lane not built yet) reads as no files.
    public static IReadOnlyList<(string Path, string Text)> Sources(params string[] folder)
    {
        var dir = Path.Combine([Root, .. folder]);
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(f => (f, File.ReadAllText(f)))
            .ToList();
    }

    public static string SampleText(string file) => File.ReadAllText(Path.Combine(SamplesDir, file));

    public static JsonNode Sample(string file) => JsonNode.Parse(SampleText(file))!;

    // The wire options of the API (camelCase) with unknown members refused for every type, so a sample member that no DTO
    // property carries fails the test.
    public static readonly JsonSerializerOptions Strict = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
}
