using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Automaton.Api.Services.Interfaces;
using Automaton.Api.Application.Commands;
using Automaton.Api.Application.Commands.Handlers;
using Automaton.Api.Data;
using Automaton.Api.Entities;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Automaton.Api.Controllers;
using Automaton.Api.Services;
using Automaton.Api.Security;
namespace Automaton.Api.Tests;

[TestFixture]
public class AccountControllerTurnstileTests
{
    [Test]
    public async Task RegisterUser_WhenPaused_BlocksBeforeVerificationOrPersistence()
    {
        var controller = CreateRegistrationController(null!, false);
        var result = await controller.RegisterUser(new RegisterUserCommand("User", "user@example.com", "Password1!"));
        Assert.That(result, Is.InstanceOf<ObjectResult>());
        Assert.That(((ObjectResult)result).StatusCode, Is.EqualTo(403));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RegistrationStatus_ReflectsConfiguration(bool enabled)
    {
        var controller = CreateRegistrationController(null!, enabled);
        var result = (OkObjectResult)controller.RegistrationStatus();
        var json = System.Text.Json.JsonSerializer.Serialize(result.Value);
        Assert.That(json, Does.Contain(enabled ? "\"enabled\":true" : ConfigurationService.RegistrationPausedMessage));
    }

    [Test]
    public async Task RegisterUser_WhenTurnstileValidationFails_ReturnsBadRequest()
    {
        var controller = CreateRegistrationController(new StubTurnstileService(false));

        var result = await controller.RegisterUser(new RegisterUserCommand("User", "user@example.com", "Password1!", "user", "bad-token"));

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task ForgotUserPassword_WhenTurnstileValidationFails_ReturnsBadRequest()
    {
        var controller = CreateRecoveryController(new StubTurnstileService(false));

        var result = await controller.ForgotUserPassword(new ForgotUserPasswordCommand("user@example.com", "bad-token"), null!, CancellationToken.None);

        Assert.That(result, Is.InstanceOf<BadRequestObjectResult>());
    }

    [Test]
    public async Task ForgotUserPassword_WhenTurnstileValidationSucceeds_CallsTheHandler()
    {
        using var users = new LookedUpUsers();
        var handler = new ForgotUserPasswordHandler(CreateConfiguration(), null!, users, NullLogger<ForgotUserPasswordHandler>.Instance);
        var controller = CreateRecoveryController(new StubTurnstileService(true));

        var result = await controller.ForgotUserPassword(new ForgotUserPasswordCommand("user@example.com", "good-token"), handler, CancellationToken.None);

        Assert.That(result, Is.InstanceOf<NoContentResult>());
        Assert.That(users.LookedUp, Is.EqualTo("user@example.com"));
    }

    private static AccountRegistrationController CreateRegistrationController(ICloudflareTurnstileService turnstileService, bool enabled = true)
    {
        var controller = new AccountRegistrationController(
            CreateConfiguration(enabled),
            null!,
            null!,
            null!,
            null!,
            turnstileService,
            null!,
            NullLogger<AccountRegistrationController>.Instance)
        {
            ControllerContext = CreateControllerContext()
        };

        return controller;
    }

    private static AccountPasswordRecoveryController CreateRecoveryController(
        ICloudflareTurnstileService turnstileService)
    {
        return new AccountPasswordRecoveryController(turnstileService)
        {
            ControllerContext = CreateControllerContext()
        };
    }

    private static ConfigurationService CreateConfiguration(bool enabled = true)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AppConfig:UserSignUp"] = enabled.ToString(),
                ["AppConfig:WebsiteUrl"] = "https://localhost:5173"
            })
            .Build();

        return new ConfigurationService(configuration);
    }

    private static ControllerContext CreateControllerContext(IServiceProvider? requestServices = null)
    {
        return new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                RequestServices = requestServices ?? new ServiceCollection().BuildServiceProvider(),
                Connection =
                {
                    RemoteIpAddress = System.Net.IPAddress.Parse("203.0.113.5")
                }
            }
        };
    }

    private sealed class StubTurnstileService(bool shouldPass) : ICloudflareTurnstileService
    {
        public Task<bool> ValidateAsync(string? token, string? remoteIp, CancellationToken cancellationToken)
        {
            return Task.FromResult(shouldPass);
        }
    }

    private sealed class LookedUpUsers() : UserManager<ApplicationUser>(
        new UserStore<ApplicationUser, ApplicationRole, ApplicationDbContext, Guid>(AppAuthorizationTestData.CreateDbContext()),
        null!, null!, null!, null!, null!, null!, null!, NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        public string? LookedUp { get; private set; }

        public override Task<ApplicationUser?> FindByEmailAsync(string email)
        {
            LookedUp = email;
            return Task.FromResult<ApplicationUser?>(null);
        }
    }
}
