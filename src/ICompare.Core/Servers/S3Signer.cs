using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace ICompare.Core.Servers;

/// <summary>
/// Signs requests with "Signature Version 4", so that the secret key itself never travels. The server calculates the
/// same signature and compares.
/// </summary>
internal sealed class S3Signer(string accessKey, string secretKey)
{
    /// <summary>For contents that are not part of the signature, because the connection is encrypted anyway.</summary>
    public const string Unsigned = "UNSIGNED-PAYLOAD";

    /// <summary>The SHA-256 of nothing.</summary>
    public const string Empty = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    private const string Algorithm = "AWS4-HMAC-SHA256";

    /// <summary>Adds the date and the signature to a request, which must be complete otherwise.</summary>
    /// <param name="contentHash">The SHA-256 of the contents.</param>
    public void Sign(HttpRequestMessage request, string region, string contentHash, DateTime utcNow)
    {
        string time = utcNow.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture), scope = $"{time[..8]}/{region}/s3/aws4_request";
        request.Headers.TryAddWithoutValidation("x-amz-date", time);
        request.Headers.TryAddWithoutValidation("x-amz-content-sha256", contentHash);

        var headers = request.Headers.NonValidated.Where(header => header.Key.StartsWith("x-amz-", StringComparison.OrdinalIgnoreCase))
            .Select(header => (Name: header.Key.ToLowerInvariant(), Value: string.Join(',', header.Value.Select(value => value.Trim()))))
            .Append((Name: "host", Value: request.RequestUri!.Authority))
            .OrderBy(header => header.Name, StringComparer.Ordinal).ToList();
        string names = string.Join(';', headers.Select(header => header.Name));
        string canonical = $"{request.Method.Method}\n{request.RequestUri.AbsolutePath}\n{request.RequestUri.Query.TrimStart('?')}\n{string.Concat(headers.Select(header => $"{header.Name}:{header.Value}\n"))}\n{names}\n{contentHash}";
        string text = $"{Algorithm}\n{time}\n{scope}\n{Hash(Encoding.UTF8.GetBytes(canonical))}";
        byte[] key = scope.Split('/').Aggregate(Encoding.UTF8.GetBytes("AWS4" + secretKey), Hmac);
        request.Headers.Authorization = new AuthenticationHeaderValue(Algorithm, $"Credential={accessKey}/{scope}, SignedHeaders={names}, Signature={Convert.ToHexStringLower(Hmac(key, text))}");
    }

    public static string Hash(ReadOnlySpan<byte> contents) => Convert.ToHexStringLower(SHA256.HashData(contents));

    /// <summary>Puts parameters in the only order and form that gives the right signature.</summary>
    public static string CreateQuery(params (string Name, string Value)[] parameters) => string.Join('&', parameters
        .Select(parameter => (Name: Uri.EscapeDataString(parameter.Name), Value: Uri.EscapeDataString(parameter.Value)))
        .OrderBy(parameter => parameter.Name, StringComparer.Ordinal).Select(parameter => $"{parameter.Name}={parameter.Value}"));

    private static byte[] Hmac(byte[] key, string text) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));
}
