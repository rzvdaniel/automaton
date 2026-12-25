namespace Automaton.Api.Services.CompanySignIn;

public static class CompanySignInPaths
{
    public const string TestScheme = "CompanySignIn.Test";
    public const string LoginScheme = "CompanySignIn.Login";
    public const string AdminRoute = "api/admin/company-sign-in";
    public const string TestStart = "/api/Account/company/test/start";
    public const string TestCallback = "/api/Account/company/test/callback";
    public const string TestReturn = "/settings/company-sign-in";
    public const string Provider = "/api/Account/company/provider";
    public const string Start = "/api/Account/company/start";
    public const string LinkRequest = "/api/Account/company/link";
    public const string LinkStart = "/api/Account/company/link/start";
    public const string Callback = "/api/Account/company/callback";
    public const string Exchange = "/api/Account/company/exchange";
    public const string SignInReturn = "/signin";
    public const string AccountReturn = "/account";
    public const string LinkBindingCookie = "automaton_company_link";
    public const string TicketCookie = "automaton_company_ticket";

    public static bool IsCompanyPath(PathString path) =>
        path.StartsWithSegments("/api/Account/company") || path.StartsWithSegments("/api/admin/company-sign-in");
}
