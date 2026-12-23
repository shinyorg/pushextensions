using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Shiny.Extensions.Push.Location;


/// <summary>
/// Signed, expiring reply URLs: <c>{baseUri}?q={queryId}&amp;exp={unixSeconds}&amp;sig={base64url(HMACSHA256(key, utf8(queryId + "." + exp)))}</c>.
/// The device treats the URL as opaque, so it needs no stored credentials to reply.
/// </summary>
public static class LocationQuerySigner
{
    /// <summary>The smallest signing key accepted (HMAC-SHA256's block-strength recommendation).</summary>
    public const int MinimumKeyLength = 32;


    /// <summary>Builds the signed reply URL for <paramref name="queryId"/>, valid until <paramref name="expires"/>.</summary>
    public static Uri CreateReplyUri(Uri baseUri, string queryId, DateTimeOffset expires, ReadOnlySpan<byte> key)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        ArgumentException.ThrowIfNullOrWhiteSpace(queryId);
        if (!baseUri.IsAbsoluteUri)
            throw new ArgumentException("The reply base URI must be absolute", nameof(baseUri));

        var exp = expires.ToUnixTimeSeconds();
        var sig = Sign(queryId, exp, key);
        var separator = String.IsNullOrEmpty(baseUri.Query) ? "?" : "&";

        return new Uri(
            baseUri.AbsoluteUri
            + separator
            + "q=" + Uri.EscapeDataString(queryId)
            + "&exp=" + exp.ToString(CultureInfo.InvariantCulture)
            + "&sig=" + sig
        );
    }


    /// <summary>The base64url (no padding) HMAC-SHA256 of <c>queryId + "." + exp</c>.</summary>
    public static string Sign(string queryId, long exp, ReadOnlySpan<byte> key)
    {
        AssertKey(key);
        Span<byte> mac = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, Message(queryId, exp), mac);
        return Base64Url.EncodeToString(mac);
    }


    /// <summary>
    /// Checks a reply URL's <c>q</c> / <c>exp</c> / <c>sig</c> values: the signature first (constant-time), then the
    /// expiry. Returns <see cref="LocationReplyStatus.Accepted"/> when both hold.
    /// </summary>
    public static LocationReplyStatus Verify(string? queryId, string? exp, string? signature, ReadOnlySpan<byte> key, DateTimeOffset now)
    {
        AssertKey(key);
        if (String.IsNullOrWhiteSpace(queryId) || String.IsNullOrWhiteSpace(signature))
            return LocationReplyStatus.Malformed;

        if (!Int64.TryParse(exp, NumberStyles.None, CultureInfo.InvariantCulture, out var expSeconds))
            return LocationReplyStatus.Malformed;

        Span<byte> provided = stackalloc byte[HMACSHA256.HashSizeInBytes + 8];
        // IsValid first - TryDecodeFromChars throws (rather than returning false) on a non-base64url character
        if (!Base64Url.IsValid(signature) || !Base64Url.TryDecodeFromChars(signature, provided, out var written) || written != HMACSHA256.HashSizeInBytes)
            return LocationReplyStatus.InvalidSignature;

        Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, Message(queryId, expSeconds), expected);

        if (!CryptographicOperations.FixedTimeEquals(expected, provided[..written]))
            return LocationReplyStatus.InvalidSignature;

        return now.ToUnixTimeSeconds() > expSeconds
            ? LocationReplyStatus.Expired
            : LocationReplyStatus.Accepted;
    }


    static byte[] Message(string queryId, long exp)
        => Encoding.UTF8.GetBytes(queryId + "." + exp.ToString(CultureInfo.InvariantCulture));


    static void AssertKey(ReadOnlySpan<byte> key)
    {
        if (key.Length < MinimumKeyLength)
            throw new ArgumentException($"The location query signing key must be at least {MinimumKeyLength} bytes", nameof(key));
    }
}
