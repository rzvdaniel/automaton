namespace Automaton.Api.Services.CompanySignIn;

public static class CompanySignInPaths
{
    public const string TestScheme = "CompanySignIn.Test";
    public const string AdminRoute = "api/admin/company-sign-in";
    public const string TestStart = "/api/Account/company/test/start";
    public const string TestCallback = "/api/Account/company/test/callback";
    public const string TestReturn = "/settings/company-sign-in";

    public static bool IsCompanyPath(PathString path) =>
        path.StartsWithSegments("/api/Account/company") || path.StartsWithSegments("/api/admin/company-sign-in");
}
