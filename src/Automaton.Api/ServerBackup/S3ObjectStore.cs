using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Automaton.Core.Models;

namespace Automaton.Api.ServerBackup;

public interface IBackupObjectStore
{
    Task PutFileAsync(BackupStorageAccess storage, string key, string path, CancellationToken token);
    Task<IReadOnlyList<string>> ListAsync(BackupStorageAccess storage, string prefix, CancellationToken token);
    Task DeleteAsync(BackupStorageAccess storage, string key, CancellationToken token);
}

/// <summary>The storage refused the key itself, so every other request with it will fail too.</summary>
public sealed class BackupStorageRefusedException(string message) : InvalidOperationException(message);

/// <summary>S3-compatible storage (R2, S3, Hetzner Object Storage) over path-style HTTPS with Signature V4.</summary>
public sealed class S3ObjectStore(IHttpClientFactory clients) : IBackupObjectStore
{
    public const string ClientName = "backup-storage";
    private const string Unsigned = "UNSIGNED-PAYLOAD";

    public async Task PutFileAsync(BackupStorageAccess storage, string key, string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        using var request = Signed(HttpMethod.Put, storage, key, "", Unsigned);
        request.Content = new StreamContent(stream);
        await SendAsync(request, token);
    }

    public async Task<IReadOnlyList<string>> ListAsync(BackupStorageAccess storage, string prefix, CancellationToken token)
    {
        var keys = new List<string>();
        string? continuation = null;
        do
        {
            var query = "list-type=2&prefix=" + Uri.EscapeDataString(prefix);
            if (continuation is not null) query = "continuation-token=" + Uri.EscapeDataString(continuation) + "&" + query;
            using var request = Signed(HttpMethod.Get, storage, "", query, Hash(""));
            using var response = await SendAsync(request, token);
            var document = XDocument.Parse(await response.Content.ReadAsStringAsync(token));
            keys.AddRange(document.Descendants().Where(item => item.Name.LocalName == "Key").Select(item => item.Value));
            continuation = document.Descendants().FirstOrDefault(item => item.Name.LocalName == "NextContinuationToken")?.Value;
        } while (continuation is not null);
        return keys;
    }

    public async Task DeleteAsync(BackupStorageAccess storage, string key, CancellationToken token)
    {
        using var request = Signed(HttpMethod.Delete, storage, key, "", Hash(""));
        await SendAsync(request, token);
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        var response = await clients.CreateClient(ClientName).SendAsync(request, token);
        if (response.IsSuccessStatusCode) return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        var message = $"The backup storage answered {status}.";
        throw status is 401 or 403 ? new BackupStorageRefusedException(message) : new InvalidOperationException(message);
    }

    private static HttpRequestMessage Signed(HttpMethod method, BackupStorageAccess storage, string key, string query, string payloadHash)
    {
        var uri = new Uri(storage.Endpoint.TrimEnd('/'));
        var path = "/" + Uri.EscapeDataString(storage.Bucket) + (key.Length == 0 ? "" : "/" + string.Join('/', key.Split('/').Select(Uri.EscapeDataString)));
        var now = DateTime.UtcNow;
        var stamp = now.ToString("yyyyMMdd'T'HHmmss'Z'");
        var day = now.ToString("yyyyMMdd");
        var host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
        var headers = $"host:{host}\nx-amz-content-sha256:{payloadHash}\nx-amz-date:{stamp}\n";
        const string signedHeaders = "host;x-amz-content-sha256;x-amz-date";
        var canonical = $"{method.Method}\n{path}\n{query}\n{headers}\n{signedHeaders}\n{payloadHash}";
        var scope = $"{day}/{storage.Region}/s3/aws4_request";
        var toSign = $"AWS4-HMAC-SHA256\n{stamp}\n{scope}\n{Hash(canonical)}";
        var signingKey = Mac(Mac(Mac(Mac(Encoding.UTF8.GetBytes("AWS4" + storage.SecretKey), day), storage.Region), "s3"), "aws4_request");
        var signature = Convert.ToHexStringLower(Mac(signingKey, toSign));
        var request = new HttpRequestMessage(method, $"{uri.GetLeftPart(UriPartial.Authority)}{path}" + (query.Length == 0 ? "" : "?" + query));
        request.Headers.TryAddWithoutValidation("x-amz-date", stamp);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", payloadHash);
        request.Headers.TryAddWithoutValidation("Authorization",
            $"AWS4-HMAC-SHA256 Credential={storage.AccessKey}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}");
        return request;
    }

    private static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    private static byte[] Mac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
}
