using Automaton.Api.Services;
using Serilog.Core;
using Serilog.Events;

namespace Automaton.Api.Logging;

/// <summary>ASP.NET Core adds the path of a request to every line logged during it.</summary>
public sealed class AppConnectionPathRemover : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        if (logEvent.Properties.TryGetValue("RequestPath", out var value) && value is ScalarValue { Value: string path }
            && path.StartsWith(AppConnectionGateway.PathPrefix.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
            logEvent.RemovePropertyIfPresent("RequestPath");
    }
}
