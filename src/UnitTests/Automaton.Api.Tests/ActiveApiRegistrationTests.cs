using System.Security.Cryptography;
using Automaton.Api.Application.Queries.Handlers;
using Automaton.Api.Controllers;
using Automaton.Api.Extensions;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class ActiveApiRegistrationTests
{
    [Test]
    public void EveryBackgroundServiceWaitsForTheLockExceptTheOnesEachApiNeeds()
    {
        var builder = RegisterApi();

        var direct = builder.Services.Where(item => item.ServiceType == typeof(IHostedService)).ToList();
        Assert.That(direct.Select(item => item.ImplementationType?.Name ?? "factory"),
            Is.SubsetOf(new[] { "LogForwardingService", "DataProtectionHostedService", "HealthCheckPublisherHostedService", "GenericWebHostService", "factory" }));
        Assert.That(direct.Count(item => item.ImplementationType is null), Is.EqualTo(1), "Only the active API service itself.");
        Assert.That(builder.Services.Count(item => item.ServiceType == typeof(ActiveApiJob)), Is.EqualTo(15));
    }

    [Test]
    public void EveryServiceAControllerActionAsksForIsRegistered()
    {
        var registered = RegisterApi().Services.Select(item => item.ServiceType).ToHashSet();
        var asked = typeof(TokenController).Assembly.GetTypes()
            .Where(type => type.IsAssignableTo(typeof(ControllerBase)))
            .SelectMany(type => type.GetMethods())
            .SelectMany(method => method.GetParameters())
            .Where(parameter => parameter.IsDefined(typeof(FromServicesAttribute), false))
            .Select(parameter => parameter.ParameterType)
            .Distinct()
            .ToList();

        Assert.That(asked, Does.Contain(typeof(RefreshAccessTokenQueryHandler)));
        Assert.That(asked.Where(type => !registered.Contains(type) && !(type.IsGenericType && registered.Contains(type.GetGenericTypeDefinition()))), Is.Empty);
    }

    private static WebApplicationBuilder RegisterApi()
    {
        using var rsa = RSA.Create(2048);
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PostgreSqlConnection"] = "Host=localhost;Database=none;Username=none",
            ["AuthenticationSettings:RsaSettings:IsIssuer"] = "true",
            ["AuthenticationSettings:RsaSettings:RsaPrivateKey"] = rsa.ToXmlString(true),
            ["RabbitMq:Host"] = "localhost", ["RabbitMq:Username"] = "none", ["RabbitMq:Password"] = "none"
        });
        builder.Services.AddAutomatonApiServices(builder, null);
        return builder;
    }
}
