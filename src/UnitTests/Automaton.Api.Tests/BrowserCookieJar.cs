namespace Automaton.Api.Tests;

internal sealed class BrowserCookieJar(HttpClient client)
{
    private readonly List<(string Host, string Path, string Name, string Value)> cookies = [];

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, Uri url, Action<HttpRequestMessage>? configure = null)
    {
        var request = new HttpRequestMessage(method, url);
        var matching = cookies.Where(c => c.Host == url.Host && url.AbsolutePath.StartsWith(c.Path, StringComparison.Ordinal)).ToList();
        if (matching.Count > 0) request.Headers.Add("Cookie", string.Join("; ", matching.Select(c => $"{c.Name}={c.Value}")));
        configure?.Invoke(request);
        var response = await client.SendAsync(request);
        if (response.Headers.TryGetValues("Set-Cookie", out var set)) foreach (var header in set) Store(url.Host, header);
        return response;
    }

    public bool Holds(string host, string name) => cookies.Any(c => c.Host == host && c.Name == name);

    private void Store(string host, string header)
    {
        var parts = header.Split(';').Select(p => p.Trim()).ToList();
        var pair = parts[0].Split('=', 2);
        var path = parts.Skip(1).Select(p => p.Split('=', 2)).FirstOrDefault(p => p[0].Equals("path", StringComparison.OrdinalIgnoreCase))?[1] ?? "/";
        cookies.RemoveAll(c => c.Host == host && c.Name == pair[0] && c.Path == path);
        var expired = pair[1].Length == 0 || parts.Any(p => p.Equals("max-age=0", StringComparison.OrdinalIgnoreCase));
        if (!expired) cookies.Add((host, path, pair[0], pair[1]));
    }
}
