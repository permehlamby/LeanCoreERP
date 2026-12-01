using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.Pkcs;
using FinanceCore.Core.Closing;

namespace FinanceCore.Data;

/// <summary>
/// The RFC 3161 client (20, 9): sends the anchor digest to the timestamp authority as a TimeStampReq (SHA-256, nonce, certificates requested) over HTTP and returns the DER
/// of the TimeStampToken. It throws when the authority answers with an error, when the token does not cover the digest (message imprint, nonce) or when it cannot be decoded.
/// The core holds no key: custody is the authority's. A qualified authority is a procurement choice for production, a non-qualified one serves development and test (ADR-215).
/// </summary>
public sealed class Rfc3161TimestampAuthority(HttpClient http, Uri endpoint, string authorityId) : ITimestampAuthority
{
    public async Task<TimestampResponse> StampAsync(byte[] digest, CancellationToken ct)
    {
        if (digest.Length != 32) throw new ArgumentException("A SHA-256 digest is 32 bytes", nameof(digest));
        var request = Rfc3161TimestampRequest.CreateFromHash(digest, HashAlgorithmName.SHA256, requestSignerCertificates: true, nonce: RandomNumberGenerator.GetBytes(8));
        using var content = new ByteArrayContent(request.Encode());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/timestamp-query");
        using HttpResponseMessage response = await http.PostAsync(endpoint, content, ct);
        response.EnsureSuccessStatusCode();
        byte[] body = await response.Content.ReadAsByteArrayAsync(ct);
        Rfc3161TimestampToken token = request.ProcessResponse(body, out _);
        return new TimestampResponse(token.AsSignedCms().Encode(), authorityId);
    }
}
