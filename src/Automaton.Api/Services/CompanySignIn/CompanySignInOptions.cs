namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanySignInOptions
{
    public const string SectionName = "CompanySignIn";

    public bool Preview { get; set; }

    public int OutageHours { get; set; } = 24;

    public string MicrosoftAuthority { get; set; } = "https://login.microsoftonline.com/{tenant}/v2.0";

    public string GoogleAuthority { get; set; } = "https://accounts.google.com";
}
