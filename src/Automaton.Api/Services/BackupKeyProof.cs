using System.Numerics;

namespace Automaton.Api.Services;

public static class BackupKeyProof
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const string PrivateKeyPrefix = "age-secret-key-";
    private static readonly BigInteger Prime = BigInteger.Pow(2, 255) - 19;
    private static readonly BigInteger A24 = 121665;

    public static bool Matches(string? pastedKey, string? recipient)
    {
        if (string.IsNullOrWhiteSpace(pastedKey) || string.IsNullOrWhiteSpace(recipient)) return false;
        var derived = RecipientOf(KeyLine(pastedKey));
        return derived is not null && string.Equals(derived, recipient.Trim(), StringComparison.Ordinal);
    }

    // age-keygen files carry "# created" and "# public key" comment lines above the secret line.
    private static string KeyLine(string text)
        => text.Split('\n').Select(l => l.Trim())
            .FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#')) ?? "";

    public static string? RecipientOf(string privateKey)
    {
        var scalar = DecodePrivateKey(privateKey);
        if (scalar is null) return null;
        var publicKey = ScalarBaseMult(scalar);
        return Encode("age", ConvertBits(publicKey, 8, 5, pad: true)!);
    }

    private static byte[]? DecodePrivateKey(string text)
    {
        if (text != text.ToUpperInvariant() && text != text.ToLowerInvariant()) return null;
        text = text.ToLowerInvariant();
        var separator = text.LastIndexOf('1');
        if (separator != PrivateKeyPrefix.Length || text[..separator] != PrivateKeyPrefix || text.Length < separator + 7) return null;
        var values = new List<byte>();
        foreach (var character in text[(separator + 1)..])
        {
            var index = Charset.IndexOf(character);
            if (index < 0) return null;
            values.Add((byte)index);
        }
        if (Polymod(HrpExpand(PrivateKeyPrefix).Concat(values)) != 1) return null;
        var bytes = ConvertBits(values.Take(values.Count - 6).ToArray(), 5, 8, pad: false);
        return bytes is { Length: 32 } ? bytes : null;
    }

    private static string Encode(string hrp, byte[] values)
    {
        var checksum = Polymod(HrpExpand(hrp).Concat(values).Concat(new byte[6])) ^ 1;
        var all = values.Concat(Enumerable.Range(0, 6).Select(i => (byte)((checksum >> (5 * (5 - i))) & 31)));
        return hrp + "1" + new string(all.Select(v => Charset[v]).ToArray());
    }

    private static IEnumerable<byte> HrpExpand(string hrp)
        => hrp.Select(c => (byte)(c >> 5)).Concat(new byte[] { 0 }).Concat(hrp.Select(c => (byte)(c & 31)));

    private static uint Polymod(IEnumerable<byte> values)
    {
        uint[] generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];
        uint checksum = 1;
        foreach (var value in values)
        {
            var top = checksum >> 25;
            checksum = ((checksum & 0x1ffffff) << 5) ^ value;
            for (var i = 0; i < 5; i++)
                if (((top >> i) & 1) != 0) checksum ^= generator[i];
        }
        return checksum;
    }

    private static byte[]? ConvertBits(byte[] data, int from, int to, bool pad)
    {
        var accumulator = 0;
        var bits = 0;
        var result = new List<byte>();
        var maximum = (1 << to) - 1;
        foreach (var value in data)
        {
            accumulator = (accumulator << from) | value;
            bits += from;
            while (bits >= to)
            {
                bits -= to;
                result.Add((byte)((accumulator >> bits) & maximum));
            }
            accumulator &= (1 << bits) - 1;
        }
        if (pad && bits > 0) result.Add((byte)((accumulator << (to - bits)) & maximum));
        else if (!pad && (bits >= from || accumulator != 0)) return null;
        return [.. result];
    }

    private static byte[] ScalarBaseMult(byte[] privateKey)
    {
        var k = (byte[])privateKey.Clone();
        k[0] &= 248;
        k[31] &= 127;
        k[31] |= 64;
        var scalar = new BigInteger(k, isUnsigned: true, isBigEndian: false);

        BigInteger x1 = 9, x2 = 1, z2 = 0, x3 = 9, z3 = 1;
        var swap = false;
        for (var t = 254; t >= 0; t--)
        {
            var bit = !((scalar >> t) & 1).IsZero;
            if (swap != bit) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
            swap = bit;
            var a = (x2 + z2) % Prime;
            var aa = a * a % Prime;
            var b = (x2 - z2 + Prime) % Prime;
            var bb = b * b % Prime;
            var e = (aa - bb + Prime) % Prime;
            var c = (x3 + z3) % Prime;
            var d = (x3 - z3 + Prime) % Prime;
            var da = d * a % Prime;
            var cb = c * b % Prime;
            var sum = (da + cb) % Prime;
            var difference = (da - cb + Prime) % Prime;
            x3 = sum * sum % Prime;
            z3 = x1 * (difference * difference % Prime) % Prime;
            x2 = aa * bb % Prime;
            z2 = e * ((aa + A24 * e) % Prime) % Prime;
        }
        if (swap) { (x2, x3) = (x3, x2); (z2, z3) = (z3, z2); }
        var result = x2 * BigInteger.ModPow(z2, Prime - 2, Prime) % Prime;
        var bytes = new byte[32];
        result.TryWriteBytes(bytes, out _, isUnsigned: true, isBigEndian: false);
        return bytes;
    }
}
