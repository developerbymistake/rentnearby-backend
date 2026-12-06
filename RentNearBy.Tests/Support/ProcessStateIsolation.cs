using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using RentNearBy.Api.Extensions;
using RentNearBy.Core.Models;

namespace RentNearBy.Tests.Support;

// Tests that read or replace process-wide state (ChatUnreadCache.Signal / Reset, the shared RentNearBy.Outings meter) run in this
// one collection; it is not parallelised, so xunit runs it alone after every parallel collection has finished.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ChatProcessStateCollection
{
    public const string Name = "ChatProcessState";
}

// KeysetCursor signs with one static key. AddApplicationServices (called by many tests with this same Jwt:Key) replaces the
// per-process random key with the derived one; a cursor signed before the first call then failed its read. The key is set
// to the derived one before any test runs, so every later call sets the identical key.
internal static class CursorKeyAtStartup
{
    public const string TestJwtKey = "unit-test-signing-key-unit-test-signing-key";

    [ModuleInitializer]
    internal static void Pin()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Jwt:Key"] = TestJwtKey }).Build();
        KeysetCursor.UseKey(OutingOpsExtensions.CursorKey(configuration));
    }
}
