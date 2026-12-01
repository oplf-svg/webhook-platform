using System.Security.Cryptography;

namespace Platform.Core;

/// <summary>
/// What GitHub's two headers say: the id of the delivery, and "sha256=" with the HMAC-SHA256 of the body in hex. Nothing in it
/// is proven until the signature is. GitHub signs the body only, not the id and not a time, so a body that somebody recorded
/// stays signed for ever: the effect of an old body must therefore change nothing (see db/run.sql).
/// </summary>
public sealed record Delivery(string Id, byte[] Signature)
{
    const string Prefix = "sha256=";

    /// <summary>Takes the headers only if each is there once and has the form it must have.</summary>
    public static Delivery? Read(IReadOnlyList<string?> id, IReadOnlyList<string?> signature)
    {
        if (id is not [{ } theId] || signature is not [{ } theSignature])
            return null;
        // GitHub's ids are GUIDs. Anything else did not come from GitHub, and is not even looked at.
        if (theId.Length != 36 || !Guid.TryParseExact(theId, "D", out _) || theId.Any(char.IsAsciiLetterUpper))
            return null;
        if (theSignature.Length != Prefix.Length + 64 || !theSignature.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var hex = theSignature[Prefix.Length..];
        // Only lower case, as GitHub writes it, so that one signature has one way of being written.
        if (!hex.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f'))
            return null;
        return new Delivery(theId, Convert.FromHexString(hex));
    }

    /// <summary>The signature as GitHub makes it.</summary>
    public static byte[] Of(byte[] secret, ReadOnlySpan<byte> body) => HMACSHA256.HashData(secret, body);

    /// <summary>True when the signature was made with one of the secrets. Every secret is tried, whatever the first one says.</summary>
    public bool IsSignedBy(IReadOnlyList<byte[]> secrets, ReadOnlySpan<byte> body)
    {
        var right = false;
        foreach (var secret in secrets)
            right |= CryptographicOperations.FixedTimeEquals(Of(secret, body), Signature);
        return right;
    }
}
