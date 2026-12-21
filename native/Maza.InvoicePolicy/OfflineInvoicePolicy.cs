using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Maza.InvoicePolicy;

// Synthetic, normalized evidence only. This is not raw node data or permission to settle.
public sealed record FixtureOutput(string TxId, uint Index, string Address, long Units,
    long? Height, string? BlockHash, string Kind = "regular");

public sealed record EvidenceReview(long ConfirmedUnits, long PendingUnits, bool ThresholdMet)
{
    public string Settlement => "manual-review-only";
}

public sealed class OfflineInvoicePolicy
{
    // MazaCoin is a Bitcoin fork with 8 decimals (COIN = 100,000,000).
    public const long Scale = 100_000_000;
    // 5000 MAZA per block, 950,000-block halving interval: the emission is ~9.5e9 MAZA.
    public const long MaxUnits = 10_000_000_000L * Scale;
    public const string Base58 = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    public const int P2PKH_VERSION = 50;
    public const int P2SH_VERSION = 9;
    public const string BECH32_HRP = "maza";
    private const string Bech32Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const int Bech32Const = 1;
    private static readonly int[] Bech32Generator = { 0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3 };

    private static readonly Regex AmountPattern = new(@"\A([0-9]{1,11})(?:\.([0-9]{1,8}))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex HashPattern = new(@"\A[0-9a-f]{64}\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public long ParseAmount(string? text)
    {
        var match = text is null ? Match.Empty : AmountPattern.Match(text);
        if (!match.Success)
            throw new ArgumentException("Invalid decimal amount", nameof(text));
        var units = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * Scale
                  + long.Parse(match.Groups[2].Value.PadRight(8, '0'), CultureInfo.InvariantCulture);
        if (units <= 0 || units > MaxUnits)
            throw new ArgumentOutOfRangeException(nameof(text), "Amount outside range");
        return units;
    }

    public bool IsValidMainnetAddress(string? address) => TryGetScriptPubKey(address, out _);

    /// <summary>
    /// Decodes a MAZA mainnet address into its canonical scriptPubKey:
    /// Base58Check P2PKH (version 50) / P2SH (version 9), or Bech32 v0 witness (hrp "maza").
    /// </summary>
    public static bool TryGetScriptPubKey(string? address, out byte[] script)
    {
        script = Array.Empty<byte>();
        if (string.IsNullOrEmpty(address)) return false;
        // Addresses are ASCII; reject look-alike characters before any case folding.
        foreach (var ch in address)
        {
            if (ch > 0x7f) return false;
        }
        if (address.StartsWith(BECH32_HRP + "1", StringComparison.OrdinalIgnoreCase))
        {
            return TryBech32Script(address, out script) || TryBase58Script(address, out script);
        }
        return TryBase58Script(address, out script);
    }

    private static bool TryBase58Script(string address, out byte[] script)
    {
        script = Array.Empty<byte>();
        BigInteger n = BigInteger.Zero;
        int leadingOnes = 0;
        for (int i = 0; i < address.Length; i++)
        {
            var digit = Base58.IndexOf(address[i]);
            if (digit < 0) return false;
            if (i == leadingOnes && digit == 0) leadingOnes++;
            n = n * 58 + digit;
        }
        var raw = n.ToByteArray(isUnsigned: true, isBigEndian: true);
        // A zero value encodes as an empty array; rebuild leading '1' bytes explicitly.
        var data = new byte[leadingOnes + raw.Length];
        raw.CopyTo(data.AsSpan(leadingOnes));
        if (data.Length != 25) return false;
        var version = data[0];
        if (version != P2PKH_VERSION && version != P2SH_VERSION) return false;
        var checksum = SHA256.HashData(SHA256.HashData(data.AsSpan(0, 21)));
        if (!CryptographicOperations.FixedTimeEquals(checksum.AsSpan(0, 4), data.AsSpan(21, 4)))
            return false;
        if (version == P2PKH_VERSION)
        {
            script = new byte[25];
            script[0] = 0x76; script[1] = 0xa9; script[2] = 0x14;
            data.AsSpan(1, 20).CopyTo(script.AsSpan(3));
            script[23] = 0x88; script[24] = 0xac;
        }
        else
        {
            script = new byte[23];
            script[0] = 0xa9; script[1] = 0x14;
            data.AsSpan(1, 20).CopyTo(script.AsSpan(2));
            script[22] = 0x87;
        }
        return true;
    }

    private static bool TryBech32Script(string address, out byte[] script)
    {
        script = Array.Empty<byte>();
        var lower = address.ToLowerInvariant();
        var upper = address.ToUpperInvariant();
        if (!address.Equals(lower, StringComparison.Ordinal) && !address.Equals(upper, StringComparison.Ordinal))
            return false; // mixed case is invalid
        int separator = lower.LastIndexOf('1');
        if (separator < 1 || separator + 8 > lower.Length) return false;
        var hrp = lower[..separator];
        if (hrp != BECH32_HRP) return false;
        var dataPart = lower[(separator + 1)..];
        var data = new int[dataPart.Length];
        for (int i = 0; i < dataPart.Length; i++)
        {
            int value = Bech32Charset.IndexOf(dataPart[i]);
            if (value < 0) return false;
            data[i] = value;
        }
        if (Polymod(hrp, data) != Bech32Const) return false;
        if (data.Length < 7 || data[0] != 0) return false; // witness version 0 only
        var programData = data[1..^6];
        var program = ConvertBits(programData, 5, 8);
        if (program is null) return false;
        if (program.Length == 20)
        {
            script = new byte[22];
            script[0] = 0x00; script[1] = 0x14;
            program.CopyTo(script.AsSpan(2));
            return true;
        }
        if (program.Length == 32)
        {
            script = new byte[34];
            script[0] = 0x00; script[1] = 0x20;
            program.CopyTo(script.AsSpan(2));
            return true;
        }
        return false;
    }

    private static int Polymod(string hrp, int[] data)
    {
        int checksum = 1;
        foreach (var v in HrpExpand(hrp)) checksum = PolymodStep(checksum, v);
        foreach (var v in data) checksum = PolymodStep(checksum, v);
        return checksum;
    }

    private static int PolymodStep(int checksum, int value)
    {
        int top = checksum >>> 25;
        checksum = ((checksum & 0x1ffffff) << 5) ^ value;
        for (int i = 0; i < 5; i++)
        {
            if (((top >>> i) & 1) != 0) checksum ^= Bech32Generator[i];
        }
        return checksum;
    }

    private static int[] HrpExpand(string hrp)
    {
        var expanded = new int[hrp.Length * 2 + 1];
        for (int i = 0; i < hrp.Length; i++) expanded[i] = hrp[i] >>> 5;
        expanded[hrp.Length] = 0;
        for (int i = 0; i < hrp.Length; i++) expanded[hrp.Length + 1 + i] = hrp[i] & 31;
        return expanded;
    }

    private static byte[]? ConvertBits(int[] data, int fromBits, int toBits)
    {
        int accumulator = 0, bits = 0;
        int maxValue = (1 << toBits) - 1;
        var output = new List<byte>();
        foreach (var value in data)
        {
            if (value < 0 || (value >>> fromBits) != 0) return null;
            accumulator = (accumulator << fromBits) | value;
            bits += fromBits;
            while (bits >= toBits)
            {
                bits -= toBits;
                output.Add((byte)((accumulator >>> bits) & maxValue));
            }
        }
        if (bits >= fromBits || ((accumulator << (toBits - bits)) & maxValue) != 0) return null;
        return output.ToArray();
    }

    public EvidenceReview Review(string address, long amount, long tip,
        IReadOnlyDictionary<long, string> canonicalBlocks, IEnumerable<FixtureOutput> outputs, long requiredDepth)
    {
        if (!IsValidMainnetAddress(address) || amount <= 0 || amount > MaxUnits)
            throw new ArgumentException("Invalid quote");
        if (tip < 0 || requiredDepth < 1)
            throw new ArgumentException("Invalid chain parameters");

        Dictionary<(string, uint), FixtureOutput> seen = new();
        long confirmed = 0, pending = 0;
        foreach (var output in outputs)
        {
            if (output is null || output.TxId is null || !HashPattern.IsMatch(output.TxId) ||
                output.Units <= 0 || output.Units > MaxUnits)
                throw new ArgumentException("Invalid output");

            var key = (output.TxId, output.Index);
            if (seen.TryGetValue(key, out var prior))
            {
                if (prior != output) throw new ArgumentException("Conflicting observations");
                continue;
            }
            seen.Add(key, output);
            if (output.Address != address || output.Kind != "regular") continue;

            if (output.Height is null && output.BlockHash is null)
                pending += output.Units;
            else if (output.Height is long height && height >= 0 && height <= tip &&
                     output.BlockHash is string hash && HashPattern.IsMatch(hash))
            {
                if (!canonicalBlocks.TryGetValue(height, out var canonical) || canonical != hash)
                    continue;
                // Compare without adding 1 to a potentially maximal integer tip.
                if (tip - height >= requiredDepth - 1) confirmed += output.Units;
                else pending += output.Units;
            }
            else throw new ArgumentException("Invalid block evidence");

            if (confirmed + pending > MaxUnits)
                throw new ArgumentException("Observations exceed supply bound");
        }
        return new EvidenceReview(confirmed, pending, confirmed >= amount);
    }
}
