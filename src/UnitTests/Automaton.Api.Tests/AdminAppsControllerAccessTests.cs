using Automaton.Api.Controllers.Admin;
using Automaton.Api.Enums;
using Microsoft.AspNetCore.Authorization;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public class AdminAppsControllerAccessTests
{
    private static string? RolesOf(string method) =>
        typeof(AdminAppsController).GetMethod(method)!.GetCustomAttributes(typeof(AuthorizeAttribute), true)
            .Cast<AuthorizeAttribute>().SingleOrDefault()?.Roles;

    [Test]
    public void Controller_admits_administrators_only()
    {
        var policy = typeof(AdminAppsController).GetCustomAttributes(typeof(AuthorizeAttribute), true).Cast<AuthorizeAttribute>().Single();
        Assert.That(policy.Policy, Is.EqualTo("Administrators"));
    }

    [TestCase("List")]
    [TestCase("Get")]
    [TestCase("Unpublish")]
    [TestCase("UpdateModeration")]
    public void Listing_details_and_moderation_need_no_extra_role(string method) => Assert.That(RolesOf(method), Is.Null);

    [TestCase("GetRootFiles")]
    [TestCase("ReadRootFile")]
    public void Other_users_files_need_a_system_administrator(string method) =>
        Assert.That(RolesOf(method), Is.EqualTo(UserRole.SystemAdministrator));
}
