using Serilog.Core;

namespace Automaton.Api.Logging;

public class RequestUserIdEnricher : ILogEventEnricher
{
    readonly IHttpContextAccessor _httpContextAccessor;

    public RequestUserIdEnricher(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void Enrich(Serilog.Events.LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var userId = _httpContextAccessor.HttpContext?.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!string.IsNullOrEmpty(userId))
        {
            logEvent.AddPropertyIfAbsent(propertyFactory.CreateProperty("RequestUserId", userId));
        }
    }
}
