using System.Text;
using Automaton.Identity.TwoFactor;
using NUnit.Framework;

namespace Automaton.Api.Tests;

[TestFixture]
public sealed class TotpAlgorithmTests
{
    private static readonly byte[] Rfc6238Secret = Encoding.ASCII.GetBytes("12345678901234567890");

    [TestCase(59L, "94287082")]
    [TestCase(1111111109L, "07081804")]
    [TestCase(1111111111L, "14050471")]
    [TestCase(1234567890L, "89005924")]
    [TestCase(2000000000L, "69279037")]
    [TestCase(20000000000L, "65353130")]
    public void Code_MatchesRfc6238Vectors(long unixSeconds, string expected)
    {
        var step = TotpAlgorithm.TimeStep(DateTimeOffset.FromUnixTimeSeconds(unixSeconds));

        Assert.That(TotpAlgorithm.Code(Rfc6238Secret, step, 8), Is.EqualTo(expected));
    }

    [Test]
    public void Base32_RoundTrips()
    {
        var secret = TotpAlgorithm.NewSecret();

        Assert.That(TotpAlgorithm.Base32Decode(TotpAlgorithm.Base32Encode(secret)), Is.EqualTo(secret));
    }
}
