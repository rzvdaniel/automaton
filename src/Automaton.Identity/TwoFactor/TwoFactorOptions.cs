namespace Automaton.Identity.TwoFactor;

public sealed class TwoFactorOptions
{
    public int SkewSteps { get; set; } = 1;
    public TimeSpan ChallengeLifetime { get; set; } = TimeSpan.FromMinutes(5);
    public int MaxAttemptsPerChallenge { get; set; } = 5;
    public int FailuresBeforeDelay { get; set; } = 5;
    public TimeSpan DelayBase { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan DelayMax { get; set; } = TimeSpan.FromMinutes(15);
    public int RecoveryCodeCount { get; set; } = 10;
    public string IssuerName { get; set; } = "Automaton";
}
