using Automaton.Api.Constants;
using Automaton.Api.Controllers;
using Microsoft.AspNetCore.RateLimiting;
using System.Reflection;

namespace Automaton.Api.Tests;

[TestFixture]
public class RateLimitedEndpointsTests
{
    [TestCase(typeof(OrganizationsController), "AcceptInvitation", RateLimitPolicyNames.InvitationAccept)]
    [TestCase(typeof(CliAuthorizationController), "Approve", RateLimitPolicyNames.CliApproval)]
    [TestCase(typeof(AccountController), "UpdateUserPassword", RateLimitPolicyNames.AuthTwoFactor)]
    [TestCase(typeof(TwoFactorController), "Status", RateLimitPolicyNames.AuthStateRead)]
    [TestCase(typeof(TwoFactorController), "Verify", null)]
    [TestCase(typeof(CompanySignInController), "PublicInfo", RateLimitPolicyNames.AuthStateRead)]
    [TestCase(typeof(CompanySignInController), "LinkStatus", RateLimitPolicyNames.AuthStateRead)]
    [TestCase(typeof(CompanySignInController), "Start", null)]
    public void Endpoint_IsLimitedPerAddressByItsPolicy(Type controller, string action, string? policy)
    {
        var method = controller.GetMethod(action, BindingFlags.Public | BindingFlags.Instance);

        Assert.That(method, Is.Not.Null);
        Assert.That(method!.GetCustomAttribute<EnableRateLimitingAttribute>()?.PolicyName, Is.EqualTo(policy));
    }
}
