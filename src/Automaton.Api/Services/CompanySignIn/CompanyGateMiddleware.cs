using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyGateMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context, IOptions<CompanySignInOptions> options, IOptionsMonitorCache<OpenIdConnectOptions> cache)
    {
        if (!CompanySignInPaths.IsCompanyPath(context.Request.Path)) return next(context);
        if (!options.Value.Preview)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        }
        cache.TryRemove(CompanySignInPaths.TestScheme);
        return next(context);
    }
}
