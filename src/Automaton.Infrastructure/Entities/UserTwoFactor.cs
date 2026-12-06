namespace Automaton.Api.Entities;

public enum UserTwoFactorState
{
    Pending = 0,
    Enabled = 1
}

public class UserTwoFactor
{
    public Guid UserId { get; set; }
    public UserTwoFactorState State { get; set; }
    public string ProtectedSecret { get; set; } = string.Empty;
    public long? LastAcceptedTimeStep { get; set; }
    public int FailedAttempts { get; set; }
    public DateTime? DelayUntil { get; set; }
}
