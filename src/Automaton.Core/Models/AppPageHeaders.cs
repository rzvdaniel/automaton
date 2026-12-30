namespace Automaton.Core.Models;

/// <summary>Who may frame an app's page that sets no policy itself. The API and the Runner's gateway both use it.</summary>
public static class AppPageHeaders
{
    public const string FrameAncestorsHeader = "X-Automaton-Frame-Ancestors";
    public const string AuthFailureHeader = "X-Automaton-Auth-Failure";
    public const string CallingAppHeader = "X-Automaton-App";

    public static string FrameAncestors(IEnumerable<string> origins)
        => string.Join(' ', origins.Select(origin => Uri.TryCreate(origin, UriKind.Absolute, out var uri) ? uri : null)
            .Where(uri => uri?.Scheme == Uri.UriSchemeHttps || uri?.Scheme == Uri.UriSchemeHttp)
            .Select(uri => uri!.GetLeftPart(UriPartial.Authority)).Prepend("'self'"));
}
