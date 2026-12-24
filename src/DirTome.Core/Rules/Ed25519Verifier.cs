using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace DirTome.Core.Rules;

/// <summary>RFC 8032 §5.1.7, pure Ed25519. Variable-time arithmetic for public inputs only.</summary>
public static class Ed25519Verifier
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger L = (BigInteger.One << 252) + BigInteger.Parse("27742317777372353535851937790883648493");
    private static readonly BigInteger D = Mod(-121665 * BigInteger.ModPow(121666, P - 2, P));
    private static readonly BigInteger SqrtMinusOne = BigInteger.ModPow(2, (P - 1) / 4, P);
    private static readonly Point Identity = new(0, 1, 1, 0);
    private static readonly Point Base = Affine(
        BigInteger.Parse("15112221349535400772501151409588531511454012693041857206046113283949847762202"),
        BigInteger.Parse("46316835694926478169428394003475163141307993866256225615783033603165251855960"));

    public static bool TryParsePublicKey(string? encoded, out byte[] key) =>
        TryParse(encoded, 32, out key);

    public static bool TryParseSignature(byte[] rawBytes, out byte[] signature)
    {
        if (rawBytes.Length == 64)
        {
            signature = rawBytes;
            return true;
        }
        // Invalid UTF-8 becomes U+FFFD, which neither hex nor Base64 accepts.
        return TryParse(Encoding.UTF8.GetString(rawBytes).TrimStart('\uFEFF'), 64, out signature);
    }

    private static bool TryParse(string? encoded, int length, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(encoded)) return false;
        var text = encoded.Trim();
        try
        {
            var parsed = text.Length == length * 2 && text.All(char.IsAsciiHexDigit)
                ? Convert.FromHexString(text) : Convert.FromBase64String(text);
            if (parsed.Length != length) return false;
            bytes = parsed;
            return true;
        }
        catch (FormatException) { return false; }
    }

    public static bool Verify(ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != 32 || signature.Length != 64) return false;
        var s = new BigInteger(signature[32..], isUnsigned: true);
        if (s >= L || !DecodePublicKey(publicKey, out var a) || !Decode(signature[..32], out var r)) return false;

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
        hash.AppendData(signature[..32]);
        hash.AppendData(publicKey);
        hash.AppendData(message);
        var k = new BigInteger(hash.GetHashAndReset(), isUnsigned: true) % L;
        return Equal(Multiply(Base, s), Add(r, Multiply(a, k)));
    }

    internal static bool IsValidPublicKey(ReadOnlySpan<byte> key) =>
        key.Length == 32 && DecodePublicKey(key, out _);

    // The pinned release key must be a non-identity point in the prime-order subgroup.
    private static bool DecodePublicKey(ReadOnlySpan<byte> key, out Point a) =>
        Decode(key, out a) && !Equal(a, Identity) && Equal(Multiply(a, L), Identity);

    private static bool Decode(ReadOnlySpan<byte> encoded, out Point point)
    {
        point = default;
        var bits = new BigInteger(encoded, isUnsigned: true);
        var odd = (encoded[31] & 0x80) != 0;
        var y = bits & ((BigInteger.One << 255) - 1);
        if (y >= P) return false;
        var yy = y * y % P;
        var u = Mod(yy - 1);
        var v = (D * yy + 1) % P;
        var xx = u * BigInteger.ModPow(v, P - 2, P) % P;
        var x = BigInteger.ModPow(xx, (P + 3) / 8, P);
        if (x * x % P != xx) x = x * SqrtMinusOne % P;
        if (x * x * v % P != u || (x.IsZero && odd)) return false;
        if (x.IsEven == odd) x = P - x;
        point = Affine(x, y);
        return true;
    }

    private static BigInteger Mod(BigInteger value) => (value % P + P) % P;

    // Extended Edwards coordinates (X:Y:Z:T), x=X/Z, y=Y/Z, xy=T/Z.
    private readonly record struct Point(BigInteger X, BigInteger Y, BigInteger Z, BigInteger T);
    private static Point Affine(BigInteger x, BigInteger y) => new(x, y, 1, x * y % P);
    private static bool Equal(Point p, Point q) =>
        (p.X * q.Z - q.X * p.Z) % P == 0 && (p.Y * q.Z - q.Y * p.Z) % P == 0;

    private static Point Add(Point p, Point q)
    {
        var a = (p.Y - p.X) * (q.Y - q.X) % P;
        var b = (p.Y + p.X) * (q.Y + q.X) % P;
        var c = 2 * D * p.T * q.T % P;
        var d = 2 * p.Z * q.Z % P;
        return new((b - a) * (d - c) % P, (d + c) * (b + a) % P,
            (d - c) * (d + c) % P, (b - a) * (b + a) % P);
    }

    private static Point Multiply(Point point, BigInteger scalar)
    {
        var result = Identity;
        while (scalar > 0)
        {
            if (!scalar.IsEven) result = Add(result, point);
            point = Add(point, point);
            scalar >>= 1;
        }
        return result;
    }
}
