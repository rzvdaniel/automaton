using Automaton.Api.Controllers;
using Automaton.Api.Enums;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class PublicAppsVisibilityTests
{
    [Test]
    public async Task CreatorApps_ListsMediaPreviewButSuppressesItsRuntimeUrl()
    {
        await using var fixture = await PublicAppsTestFixture.CreateAsync();

        var profile = await fixture.Service.GetPublicProfileAsync("creator");
        var apps = await fixture.Service.GetPublicAppsAsync("creator");

        Assert.Multiple(() =>
        {
            Assert.That(profile!.PublicAppCount, Is.EqualTo(1));
            Assert.That(apps, Has.Count.EqualTo(1));
            Assert.That(apps[0].CanLaunch, Is.False);
            Assert.That(apps[0].PublicUrl, Is.Null);
            Assert.That(apps[0].AppUrl, Is.Empty);
        });
    }

    [TestCase("unlisted")]
    [TestCase("flagged")]
    [TestCase("no apps")]
    public async Task ProfileOfSomeoneWithoutPublicApps_LooksLikeAnUnknownName(string why)
    {
        await using var fixture = await PublicAppsTestFixture.CreateAsync();
        var listed = await fixture.Db.WebApps.SingleAsync(app => app.CatalogVisibility == AppCatalogVisibilities.Listed);
        if (why == "unlisted") listed.CatalogVisibility = AppCatalogVisibilities.Unlisted;
        else if (why == "flagged") listed.ReviewStatus = AppReviewStatuses.Flagged;
        else fixture.Db.WebAppUsers.RemoveRange(fixture.Db.WebAppUsers);
        await fixture.Db.SaveChangesAsync();
        var controller = new PublicAppsController(fixture.Service, NullLogger<PublicAppsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        foreach (var name in new[] { "creator", "nobody" })
        {
            var answers = new[] { (await controller.GetUserProfile(name)).Result, (await controller.GetUserPublicApps(name)).Result };
            foreach (var answer in answers)
            {
                Assert.That(answer, Is.TypeOf<NotFoundObjectResult>(), name);
                Assert.That(((NotFoundObjectResult)answer!).Value!.ToString(), Is.EqualTo("{ message = User not found }"), name);
            }
        }
    }
}
