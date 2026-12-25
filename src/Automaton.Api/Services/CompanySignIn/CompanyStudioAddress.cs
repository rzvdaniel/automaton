namespace Automaton.Api.Services.CompanySignIn;

public static class CompanyStudioAddress
{
    public static string Url(HttpContext http, string pathAndQuery)
    {
        var website = http.RequestServices.GetRequiredService<ConfigurationService>().WebsiteUrl.TrimEnd('/');
        return website + pathAndQuery;
    }

    public static string SignInRedirectUrl(HttpRequest request) => Own(request, CompanySignInPaths.Callback);

    public static string TestRedirectUrl(HttpRequest request) => Own(request, CompanySignInPaths.TestCallback);

    private static string Own(HttpRequest request, string path) => $"{request.Scheme}://{request.Host}{request.PathBase}{path}";

    public static bool ProviderUnreachable(Exception? failure)
    {
        for (var error = failure; error is not null; error = error.InnerException)
            if (error is HttpRequestException or TimeoutException or TaskCanceledException
                || error.Message.Contains("IDX20803", StringComparison.Ordinal)
                || error.Message.Contains("Status Code: 5", StringComparison.Ordinal))
                return true;
        return false;
    }
}
