using Microsoft.EntityFrameworkCore;
using Npgsql;
using RentNearBy.Infrastructure.Data;

namespace RentNearBy.Infrastructure.Services;

// The job pool: a second Npgsql pool (its own connection string, so its own pool) for hosted services, start-up work
// and PgAdvisoryLock, so a slow job can never take a connection out of the request pool.
public interface IJobDb
{
    string ConnectionString { get; }

    // A new context on the job pool; the caller disposes it.
    ApplicationDbContext Create();
}

public sealed class JobDb(string connectionString, DbContextOptions<ApplicationDbContext> options) : IJobDb
{
    public const string ApplicationName = "rnb-jobs";
    public const int MaxPoolSize = 20;
    public const int CommandTimeoutSeconds = 120;

    public string ConnectionString { get; } = connectionString;

    public ApplicationDbContext Create() => new(options);

    // The request connection string with the job pool's name, cap and its own command timeout (a job statement may run
    // longer than a request one); every other setting (host, connect timeout) is kept.
    public static string ConnectionStringFor(string requestConnectionString)
        => new NpgsqlConnectionStringBuilder(requestConnectionString)
        {
            ApplicationName = ApplicationName,
            MaxPoolSize = MaxPoolSize,
            MinPoolSize = 0,
            CommandTimeout = CommandTimeoutSeconds,
        }.ConnectionString;
}

// Which pool a scoped ApplicationDbContext comes from. A request (HTTP or hub) marks its own async flow; everything
// outside a request flow (hosted services, start-up) is a job. The mark never leaves the request's flow.
public static class DbFlow
{
    private static readonly AsyncLocal<bool> Request = new();

    public static bool IsRequest => Request.Value;

    public static void MarkRequest() => Request.Value = true;
}
