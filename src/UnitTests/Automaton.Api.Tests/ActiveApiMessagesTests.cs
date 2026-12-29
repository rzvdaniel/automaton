using System.Collections.Concurrent;
using Automaton.Api.Config;
using Automaton.Api.Data;
using Automaton.Api.Messaging;
using Automaton.Api.Services;
using Automaton.Tests.Shared;
using DotNetCore.CAP;
using DotNetCore.CAP.Internal;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ActiveApiMessagesTests
{
    private const string Topic = "active-api.test";
    private static readonly ConcurrentQueue<(string Api, string Message)> Received = new();
    private PostgresTestDatabase database = null!;

    [OneTimeSetUp]
    public async Task CreateDatabase() => database = await PostgresTestDatabase.CreateAsync();

    [OneTimeTearDown]
    public async Task DropDatabase()
    {
        if (database is not null) await database.DisposeAsync();
    }

    [Test]
    public async Task OnlyTheActiveApiReceivesWhileBothSend()
    {
        await using var first = CreateApi("first");
        await using var second = CreateApi("second");
        await first.GetRequiredService<ActiveApiService>().StartAsync(CancellationToken.None);
        await UntilAsync(() => first.GetRequiredService<ActiveApiService>().IsActive);
        await second.GetRequiredService<ActiveApiService>().StartAsync(CancellationToken.None);
        await UntilQueueExistsAsync(first);
        await SendAsync(first, "1");
        await ReceivedAsync("first", "1");
        await SendAsync(second, "2");
        await ReceivedAsync("first", "2");

        await first.GetRequiredService<IConsumerRegister>().ReStartAsync(force: true);
        await Task.Delay(1000);
        first.GetRequiredService<ActiveApiService>().HandOver();
        await UntilAsync(() => second.GetRequiredService<ActiveApiService>().IsActive);
        await SendAsync(first, "3");
        await ReceivedAsync("second", "3");
        await SendAsync(second, "4");
        await ReceivedAsync("second", "4");

        await second.GetRequiredService<ActiveApiService>().StopAsync(CancellationToken.None);
        await UntilAsync(() => first.GetRequiredService<ActiveApiService>().IsActive);
        await SendAsync(first, "5");
        await ReceivedAsync("first", "5");
        await first.GetRequiredService<ActiveApiService>().StopAsync(CancellationToken.None);
        Assert.That(Received.Where(item => item.Message != "queue"),
            Is.EqualTo(new[] { ("first", "1"), ("first", "2"), ("second", "3"), ("second", "4"), ("first", "5") }));
    }

    private static async Task UntilQueueExistsAsync(IServiceProvider api)
    {
        for (var attempt = 0; attempt < 30 && Received.IsEmpty; attempt++)
        {
            await SendAsync(api, "queue");
            await Task.Delay(1000);
        }
    }

    private static Task SendAsync(IServiceProvider api, string message)
        => api.GetRequiredService<ICapPublisher>().PublishAsync(Topic, message);

    private static async Task ReceivedAsync(string api, string message)
    {
        await UntilAsync(() => Received.Any(item => item.Message == message));
        Assert.That(Received.Where(item => item.Message == message), Is.EqualTo(new[] { (api, message) }));
        await Task.Delay(1000);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        for (var attempt = 0; attempt < 300 && !condition(); attempt++) await Task.Delay(100);
        Assert.That(condition(), Is.True);
    }

    private ServiceProvider CreateApi(string name)
    {
        var rabbit = Environment.GetEnvironmentVariable("AUTOMATON_TEST_RABBITMQ_HOST")?.Split(':');
        if (rabbit is null) Assert.Ignore("Set AUTOMATON_TEST_RABBITMQ_HOST to host:port of a RabbitMQ server.");
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Warning).AddConsole());
        services.AddDbContext<ApplicationDbContext>(options => options.UseNpgsql(database.ConnectionString));
        services.AddSingleton<IHostApplicationLifetime, ApplicationLifetime>();
        services.AddSingleton(Options.Create(new DeploymentDispatchOptions()));
        services.AddSingleton<DeploymentOperationDispatcher>();
        services.AddHostedService(provider => provider.GetRequiredService<DeploymentOperationDispatcher>());
        services.AddSingleton(new Subscriber(name));
        services.AddSingleton<ICapSubscribe>(provider => provider.GetRequiredService<Subscriber>());
        services.AddCap(options =>
        {
            CapRegistration.ConfigureStorage(options);
            options.UseRabbitMQ(broker => (broker.HostName, broker.Port) = (rabbit![0], int.Parse(rabbit[1])));
        });
        services.AddActiveApi(database.ConnectionString);
        services.AddSingleton(new ActiveApiTimings(TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(8),
            TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20)));
        return services.BuildServiceProvider();
    }

    private sealed class Subscriber(string api) : ICapSubscribe
    {
        [CapSubscribe(Topic, Group = "active-api.test")]
        public void Receive(string message) => Received.Enqueue((api, message));
    }
}
