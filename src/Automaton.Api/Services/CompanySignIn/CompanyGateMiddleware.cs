using Microsoft.Extensions.Options;

namespace Automaton.Api.Services.CompanySignIn;

public sealed class CompanyGateMiddleware(RequestDelegate next)
{
    public Task InvokeAsync(HttpContext context, IOptions<CompanySignInOptions> options)
    {
        if (!CompanySignInPaths.IsCompanyPath(context.Request.Path) || options.Value.Preview) return next(context);
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return Task.CompletedTask;
    }
}
