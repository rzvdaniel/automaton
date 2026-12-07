using Automaton.Api.Application.Commands;
using Automaton.Api.Controllers;
using Automaton.Api.Services;
using Automaton.Api.Security;
using Automaton.Api.Models;
using Automaton.Identity.TwoFactor;
using SignInResult = Automaton.Identity.TwoFactor.SignInResult;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Automaton.Api.Tests;

[TestFixture]
public class PausedRegistrationLoginTests
{
    [Test]
    public async Task LoginUser_WhenRegistrationPaused_StillIssuesExistingUserToken()
    {
        var controller = CreateController(new StubSignIn(new SignInResult(SignInStatus.SignedIn, new SessionGrant("access", "refresh", DateTime.UtcNow, Guid.NewGuid()))));
        var result = await controller.LoginUser(new SignInUserCommand("existing@example.com", "Password1!"), CancellationToken.None);
        var response = (LoginResponse)((OkObjectResult)result.Result!).Value!;
        Assert.That(response.Status, Is.EqualTo("signedIn"));
        Assert.That(response.AccessToken, Is.EqualTo("access"));
        Assert.That(response.RefreshToken, Is.Null);
        Assert.That(controller.Response.Headers.SetCookie.ToString(), Does.Contain(RefreshTokenCookieService.CookieName));
    }

    [Test]
    public async Task LoginUser_WhenUserHasTwoFactor_ReturnsChallengeAndNoCookie()
    {
        var controller = CreateController(new StubSignIn(new SignInResult(SignInStatus.Challenge, ChallengeToken: "token")));
        var result = await controller.LoginUser(new SignInUserCommand("existing@example.com", "Password1!"), CancellationToken.None);
        var response = (LoginResponse)((OkObjectResult)result.Result!).Value!;
        Assert.That(response.Status, Is.EqualTo("challenge"));
        Assert.That(response.Challenge, Is.EqualTo("token"));
        Assert.That(response.Methods, Is.EqualTo(new[] { "totp", "recoverycode" }));
        Assert.That(response.AccessToken, Is.Null);
        Assert.That(controller.Response.Headers.SetCookie.ToString(), Is.Empty);
    }

    [Test]
    public async Task LoginUser_WhenCredentialsAreWrong_Returns401WithMessage()
    {
        var controller = CreateController(new StubSignIn(new Automaton.Api.Services.InvalidCredentialsException()));
        var result = await controller.LoginUser(new SignInUserCommand("existing@example.com", "wrong"), CancellationToken.None);
        var unauthorized = result.Result as UnauthorizedObjectResult;
        Assert.That(unauthorized, Is.Not.Null);
        Assert.That(unauthorized!.StatusCode, Is.EqualTo(401));
        Assert.That(unauthorized.Value!.ToString(), Does.Contain("Wrong email or password."));
        Assert.That(controller.Response.Headers.SetCookie.ToString(), Is.Empty);
    }

    private static AccountController CreateController(PasswordSignInService signIn)
    {
        var configuration = new ConfigurationService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["AppConfig:UserSignUp"] = "false" }).Build());
        return new AccountController(configuration, null!, null!, null!, signIn)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private sealed class StubSignIn(object outcome) : PasswordSignInService(null!, null!, null!)
    {
        public override Task<SignInResult> SignInAsync(string email, string password, CancellationToken cancellationToken)
            => outcome is Exception failure ? Task.FromException<SignInResult>(failure) : Task.FromResult((SignInResult)outcome);
    }
}
