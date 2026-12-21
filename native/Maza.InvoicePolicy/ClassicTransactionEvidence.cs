using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;

namespace Maza.InvoicePolicy;

// Offline adapter for MazaCoin transaction serialization (Bitcoin wire format, optional
// BIP141 witness) and getblock verbosity 1 results. It never contacts a node or
// establishes chain authenticity.
public sealed class ClassicTransactionEvidence
{
    private const int MaxTransactionBytes = 1_000_000;
    private const int MaxBlockJsonChars = 8_000_000;
    private readonly OfflineInvoicePolicy policy = new();

    // canonicalHash/height must come from a separately verified, stable chain
    // snapshot. A JSON block's claimed confirmations are intentionally ignored.
    public IReadOnlyList<FixtureOutput> NormalizeConfirmed(
        string recipient, string expectedTxId, string rawHex,
        long height, string canonicalHash, string blockJson)
    {
        if (!policy.IsValidMainnetAddress(recipient) || height < 0 ||
            !IsHash(expectedTxId) || !IsHash(canonicalHash))
            throw new ArgumentException("Invalid evidence request");
        if (rawHex is null || rawHex.Length == 0 || rawHex.Length > MaxTransactionBytes * 2 ||
            rawHex.Length % 2 != 0)
            throw new ArgumentException("Invalid transaction size");
        if (blockJson is null || blockJson.Length > MaxBlockJsonChars)
            throw new ArgumentException("Invalid block fixture size");

        byte[] raw = Convert.FromHexString(rawHex);
        if (!OfflineInvoicePolicy.TryGetScriptPubKey(recipient, out var script))
            throw new ArgumentException("Unsupported recipient address");

        using var block = JsonDocument.Parse(blockJson);
        var blockHash = Required(block.RootElement, "hash");
        var blockHeight = Required(block.RootElement, "height");
        var txIds = Required(block.RootElement, "tx");
        if (blockHash.ValueKind != JsonValueKind.String || blockHash.GetString() != canonicalHash ||
            blockHeight.ValueKind != JsonValueKind.Number || !blockHeight.TryGetInt64(out var observedHeight) ||
            observedHeight != height || txIds.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("Block does not match canonical reference");

        var members = new HashSet<string>(StringComparer.Ordinal);
        foreach (var txId in txIds.EnumerateArray())
        {
            if (txId.ValueKind != JsonValueKind.String || !IsHash(txId.GetString()) ||
                !members.Add(txId.GetString()!))
                throw new ArgumentException("Malformed block transaction list");
        }
        if (!members.Contains(expectedTxId))
            throw new ArgumentException("Transaction is not in reference block");

        var parsed = ParseTransaction(raw);
        var digest = SHA256.HashData(SHA256.HashData(parsed.Stripped));
        Array.Reverse(digest);
        if (!Convert.ToHexString(digest).Equals(expectedTxId, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Transaction ID does not match serialized bytes");

        var matches = new List<FixtureOutput>();
        long total = 0;
        for (int i = 0; i < parsed.Outputs.Count; i++)
        {
            var (units, outputScript) = parsed.Outputs[i];
            if (units < 0 || units > OfflineInvoicePolicy.MaxUnits ||
                units > OfflineInvoicePolicy.MaxUnits - total)
                throw new ArgumentException("Transaction value outside MAZA range");
            total += units;
            if (units > 0 && outputScript.AsSpan().SequenceEqual(script))
                matches.Add(new FixtureOutput(expectedTxId, (uint)i, recipient, units, height, canonicalHash));
        }

        // Mining rewards are not ordinary invoice payments.
        return parsed.Coinbase ? Array.Empty<FixtureOutput>() : matches;
    }

    private sealed record ParsedTransaction(byte[] Stripped, List<(long Units, byte[] Script)> Outputs, bool Coinbase);

    private static ParsedTransaction ParseTransaction(byte[] raw)
    {
        var reader = new TransactionReader(raw);
        using var stripped = new MemoryStream(raw.Length);

        int versionStart = reader.Position;
        var version = reader.UInt32();
        if (version != 1 && version != 2)
            throw new ArgumentException("Unsupported transaction version");
        stripped.Write(raw, versionStart, reader.Position - versionStart);

        bool segwit = false;
        if (reader.Peek() == 0x00)
        {
            // BIP141 marker (0x00) + flag (0x01); neither is part of the stripped txid serialization.
            var marker = reader.Bytes(2);
            if (marker[0] != 0x00 || marker[1] != 0x01) throw new ArgumentException("Malformed witness marker");
            segwit = true;
        }

        int vinCountStart = reader.Position;
        int inputs = reader.Count(41);
        if (inputs == 0) throw new ArgumentException("Transaction has no inputs");
        stripped.Write(raw, vinCountStart, reader.Position - vinCountStart);

        bool coinbase = false;
        for (int i = 0; i < inputs; i++)
        {
            int start = reader.Position;
            var previousHash = reader.Bytes(32);
            var previousIndex = reader.UInt32();
            bool nullHash = true;
            foreach (var b in previousHash) nullHash &= b == 0;
            bool nullOutpoint = nullHash && previousIndex == uint.MaxValue;
            if (nullOutpoint && inputs != 1)
                throw new ArgumentException("Unexpected null input in regular transaction");
            coinbase |= nullOutpoint;
            reader.Bytes(reader.Count(1));
            _ = reader.UInt32(); // sequence
            stripped.Write(raw, start, reader.Position - start);
        }

        int voutCountStart = reader.Position;
        int outputs = reader.Count(9);
        if (outputs == 0) throw new ArgumentException("Transaction has no outputs");
        stripped.Write(raw, voutCountStart, reader.Position - voutCountStart);

        var parsedOutputs = new List<(long, byte[])>(outputs);
        for (int i = 0; i < outputs; i++)
        {
            int start = reader.Position;
            long units = reader.Int64();
            var outputScript = reader.Bytes(reader.Count(1)).ToArray();
            parsedOutputs.Add((units, outputScript));
            stripped.Write(raw, start, reader.Position - start);
        }

        if (segwit)
        {
            for (int i = 0; i < inputs; i++)
            {
                int items = reader.Count(1);
                for (int j = 0; j < items; j++)
                    reader.Bytes(reader.Count(1));
            }
        }

        int lockStart = reader.Position;
        _ = reader.UInt32(); // nLockTime
        stripped.Write(raw, lockStart, 4);
        if (!reader.Done) throw new ArgumentException("Trailing transaction bytes");

        return new ParsedTransaction(stripped.ToArray(), parsedOutputs, coinbase);
    }

    private static bool IsHash(string? value) => value is { Length: 64 } &&
        value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static JsonElement Required(JsonElement element, string key)
    {
        if (element.ValueKind != JsonValueKind.Object) throw new ArgumentException("Expected block object");
        JsonElement result = default;
        bool found = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!property.NameEquals(key)) continue;
            if (found) throw new ArgumentException("Duplicate block field");
            result = property.Value;
            found = true;
        }
        return found ? result : throw new ArgumentException("Missing block field");
    }

    private ref struct TransactionReader
    {
        private readonly ReadOnlySpan<byte> all;
        private ReadOnlySpan<byte> remaining;
        private int position;

        public TransactionReader(ReadOnlySpan<byte> bytes)
        {
            all = bytes;
            remaining = bytes;
            position = 0;
        }

        public int Position => position;
        public bool Done => remaining.IsEmpty;

        public byte Peek() => remaining.IsEmpty ? throw new ArgumentException("Truncated transaction") : remaining[0];

        public ReadOnlySpan<byte> Bytes(int count)
        {
            if (count < 0 || count > remaining.Length)
                throw new ArgumentException("Truncated transaction");
            var result = remaining[..count];
            remaining = remaining[count..];
            position += count;
            return result;
        }

        public uint UInt32() => BinaryPrimitives.ReadUInt32LittleEndian(Bytes(4));
        public long Int64() => BinaryPrimitives.ReadInt64LittleEndian(Bytes(8));

        // A minimally encoded CompactSize, additionally bounded by remaining bytes.
        public int Count(int minimumBytes)
        {
            var marker = Bytes(1)[0];
            ulong value = marker switch
            {
                253 => BinaryPrimitives.ReadUInt16LittleEndian(Bytes(2)),
                254 => UInt32(),
                255 => BinaryPrimitives.ReadUInt64LittleEndian(Bytes(8)),
                _ => marker
            };
            if ((marker == 253 && value < 253) ||
                (marker == 254 && value <= ushort.MaxValue) ||
                (marker == 255 && value <= uint.MaxValue) ||
                value > (ulong)(remaining.Length / minimumBytes))
                throw new ArgumentException("Invalid CompactSize");
            return (int)value;
        }
    }
}
