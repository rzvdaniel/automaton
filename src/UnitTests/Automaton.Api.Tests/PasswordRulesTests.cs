using Automaton.Api.Entities;
using Automaton.Api.Security;
using Automaton.Api.Services;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class PasswordRulesTests
{
    private static readonly ApplicationUser Person = new() { PublicUsername = "ana", Name = "Ana Popescu", Email = "ana.popescu@example.com" };

    [TestCase("Password123!")]
    [TestCase("123Password!")]
    [TestCase("P4ssw0rd2026!")]
    [TestCase("Welcome12345!")]
    [TestCase("Automaton2026!")]
    [TestCase("AnaPopescu123!")]
    [TestCase("Aa1!Aa1!Aa1!")]
    public async Task RefusesGuessablePasswords(string password)
        => Assert.That((await new GuessablePasswordValidator().ValidateAsync(null!, Person, password)).Succeeded, Is.False);

    [TestCase("Correct-Horse-9-Battery")]
    [TestCase("My-Password-Lives-In-7-Boxes")]
    [TestCase("x7$Kq2!mZp9L")]
    public async Task AcceptsOthers(string password)
        => Assert.That((await new GuessablePasswordValidator().ValidateAsync(null!, Person, password)).Succeeded, Is.True);

    [Test]
    public async Task AcceptsEveryGeneratedPassword()
    {
        for (var i = 0; i < 200; i++)
            Assert.That((await new GuessablePasswordValidator().ValidateAsync(null!, Person, AdminUserProvisioningService.GeneratePassword())).Succeeded, Is.True);
    }

    [Test]
    public void AServerWithoutItsOwnRuleUsesTheRuleOfTheInstaller()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "docker", "install", "configure.py"))) root = root.Parent;
        var rule = new ConfigurationBuilder().AddJsonFile(Path.Combine(root.FullName, "src", "Automaton.Api", "appsettings.json")).Build()
            .GetSection("UserPasswordConfig").Get<PasswordOptions>()!;

        Assert.That((rule.RequiredLength, rule.RequireDigit, rule.RequireUppercase, rule.RequireLowercase, rule.RequireNonAlphanumeric),
            Is.EqualTo((12, true, true, true, true)));
    }
}
