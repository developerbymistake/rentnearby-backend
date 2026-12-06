using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using RentNearBy.Api.Extensions;
using RentNearBy.Api.Hubs;
using RentNearBy.Infrastructure.Services.Social;

namespace RentNearBy.Tests.Social.Chat;

// The real service registration (AddApplicationServices) built with the strictest container options: a missing dependency or a scoped
// service captured by a singleton hosted service fails here instead of at the first start in production. No connection is opened:
// the container only constructs objects (database and Redis are connected lazily / in the background).
public class ChatHostedServicesContainerTests
{
    // A real host (it supplies the lifetime and environment services the framework needs) that is built but never started.
    private static (IHost Host, IServiceCollection Services) Build(string backplane)
    {
        IServiceCollection captured = null!;
        var host = new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DATABASE_URL"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none",
                ["ConnectionStrings:DefaultConnection"] = "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none",
                ["RABBITMQ_URL"] = "amqp://u:p@127.0.0.1:1/",
                ["Jwt:Key"] = new string('k', 48),
                ["Jwt:Issuer"] = "test",
                ["Jwt:Audience"] = "test",
                [EdgeExtensions.BackplaneConnectionKey] = backplane,
            }))
            .ConfigureServices((context, services) =>
            {
                services.AddLogging();
                services.AddApplicationServices(context.Configuration);
                captured = services;
            })
            .UseDefaultServiceProvider(o => { o.ValidateScopes = true; o.ValidateOnBuild = true; })
            .Build();
        return (host, captured);
    }

    // Building the host IS the missing-registration check (ValidateOnBuild walks every descriptor). The three hosted services are then
    // constructed from the root provider, where ValidateScopes refuses a scoped dependency (a captive one). Other hosted services need
    // real credentials (FCM, RabbitMQ) and are not constructed.
    [Theory]
    [InlineData("")]
    [InlineData("localhost:1")]
    public void The_chat_hosted_services_are_registered_and_constructible_from_the_root_provider(string backplane)
    {
        var (host, services) = Build(backplane);
        using var _ = host;
        var types = new[] { typeof(ChatPushSweepJob), typeof(HubSessionSweeper), typeof(RedisUnreadInvalidationSignal) };

        foreach (var type in types)
        {
            var descriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IHostedService) && (d.ImplementationType == type || d.ImplementationFactory is not null && FactoryMakes(d, host, type)));
            var expected = type != typeof(RedisUnreadInvalidationSignal) || backplane.Length > 0;
            Assert.Equal(expected, descriptor is not null);
        }
        Assert.NotNull(ActivatorUtilities.CreateInstance(host.Services, typeof(ChatPushSweepJob)));
        Assert.NotNull(ActivatorUtilities.CreateInstance(host.Services, typeof(HubSessionSweeper)));
    }

    private static bool FactoryMakes(ServiceDescriptor descriptor, IHost host, Type type) => descriptor.ImplementationFactory!(host.Services)?.GetType() == type;
}
