using System.Numerics;
using System.Security.Cryptography;
using Maza.InvoicePolicy;

var policy = new OfflineInvoicePolicy();
int passed = 0;
var address = FixtureAddress(1);
var block = new string('a', 64);
var output = new FixtureOutput(new string('1', 64), 0, address, 100_000_000, 9, block);
var canonical = new Dictionary<long, string> { [9] = block };

void Test(string name, Action test)
{
    test();
    passed++;
    Console.WriteLine("PASS " + name);
}
void Check(bool condition)
{
    if (!condition) throw new Exception("Assertion failed");
}
void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
EvidenceReview Review(IEnumerable<FixtureOutput> outputs, long tip = 10,
    IReadOnlyDictionary<long, string>? blocks = null, long depth = 2) =>
    policy.Review(address, 100_000_000, tip, blocks ?? canonical, outputs, depth);

void WithPool(Action<FixturePool, string> action)
{
    var directory = Directory.CreateTempSubdirectory("maza-fixtures-");
    var db = Path.Combine(directory.FullName, "fixture.sqlite");
    try
    {
        var pool = new FixturePool(db);
        pool.Initialize();
        action(pool, db);
        // This must work without garbage collection or ignored errors on Windows.
        File.Delete(db);
        Check(!File.Exists(db));
    }
    finally { directory.Delete(recursive: true); }
}

// These are deterministic synthetic hashes, not wallet-derived addresses. Never send funds.
static string FixtureAddress(byte index, byte version = 50)
{
    var raw = new byte[25];
    raw[0] = version;
    raw[20] = index;
    SHA256.HashData(SHA256.HashData(raw.AsSpan(0, 21))).AsSpan(0, 4).CopyTo(raw.AsSpan(21));
    var n = new BigInteger(raw, isUnsigned: true, isBigEndian: true);
    var result = "";
    while (n > 0)
    {
        n = BigInteger.DivRem(n, 58, out var digit);
        result = OfflineInvoicePolicy.Base58[(int)digit] + result;
    }
    return result;
}

Test("Exact units", () =>
{
    Check(policy.ParseAmount("0.00000001") == 1);
    Check(policy.ParseAmount("1.00000001") == 100_000_001);
    Check(policy.ParseAmount("10000000000") == OfflineInvoicePolicy.MaxUnits);
    Check(policy.ParseAmount("12.34") == 1_234_000_000);
});
Test("Invalid amounts", () =>
{
    foreach (var bad in new string?[] { null, "0", "-1", "1e-8", "0.000000001", "10000000000.00000001",
               "1\n", " 1", "NaN", "١", "123456789012", "1." })
        Throws<ArgumentException>(() => policy.ParseAmount(bad));
});
Test("Address fixtures and checksums", () =>
{
    Check(policy.IsValidMainnetAddress(address));
    Check(policy.IsValidMainnetAddress("MPyj2TSiJ3mUjwFQ6Yzm278x7w4kmDWwhC")); // P2PKH version 50
    Check(policy.IsValidMainnetAddress("4gWasxcKk3avCgnkNDZDy4MvnPpogpNRgM")); // P2SH version 9
    Check(policy.IsValidMainnetAddress("maza1qghm3csx2f2hc8upw74gsu2z808lw70g636uhw7")); // Bech32 P2WPKH
    Check(policy.IsValidMainnetAddress("MAZA1QGHM3CSX2F2HC8UPW74GSU2Z808LW70G636UHW7")); // Bech32 upper case
    Check(policy.IsValidMainnetAddress("MAZA1ZZZZZZZZZZZZZZZZZZZZZZZdsugbn")); // Base58Check sharing the maza1 prefix
    Check(!policy.IsValidMainnetAddress(FixtureAddress(1, 111))); // wrong version byte
    Check(!policy.IsValidMainnetAddress(address[..^1] + (address[^1] == '1' ? '2' : '1'))); // broken checksum
    Check(!policy.IsValidMainnetAddress("maza1Qghm3csx2f2hc8upw74gsu2z808lw70g636uhw7")); // mixed case
    Check(!policy.IsValidMainnetAddress("MAZA1QMUL\u212ARXQY4YHAKSZHRYKUG0WHFR480ZKUD7VSD2")); // non-ASCII look-alike
});
Test("Reservation retry and restart", () => WithPool((pool, db) =>
{
    pool.Preload(address);
    Check(pool.Reserve("invoice-a", "1.0") == address);
    var reopened = new FixturePool(db);
    reopened.Initialize();
    Check(reopened.Reserve("invoice-a", "1.00000000") == address);
    Throws<InvalidOperationException>(() => reopened.Reserve("invoice-a", "2"));
    Throws<InvalidOperationException>(() => reopened.Reserve("invoice-b", "1"));
}));
Test("Concurrent unique reservations", () => WithPool((pool, _) =>
{
    for (byte i = 1; i <= 16; i++) pool.Preload(FixtureAddress(i));
    var results = new string[16];
    Parallel.For(0, 16, i => results[i] = pool.Reserve(i.ToString(), "1"));
    Check(results.Distinct().Count() == 16);
}));
Test("Concurrent retry", () => WithPool((pool, _) =>
{
    for (byte i = 1; i <= 4; i++) pool.Preload(FixtureAddress(i));
    var results = new string[8];
    Parallel.For(0, 8, i => results[i] = pool.Reserve("same", "1"));
    Check(results.Distinct().Count() == 1);
}));
Test("Empty pool closes on error", () => WithPool((pool, _) =>
    Throws<InvalidOperationException>(() => pool.Reserve("empty", "1"))));
Test("Duplicate fixture closes on error", () => WithPool((pool, _) =>
{
    pool.Preload(address);
    Throws<Microsoft.Data.Sqlite.SqliteException>(() => pool.Preload(address));
}));
Test("Confirmed remains manual review", () =>
{
    var result = Review([output]);
    Check(result.ThresholdMet && result.Settlement == "manual-review-only");
});
Test("Mempool does not count", () =>
{
    var result = Review([output with { Height = null, BlockHash = null }]);
    Check(!result.ThresholdMet && result.PendingUnits == 100_000_000);
});
Test("Insufficient depth", () => Check(!Review([output], tip: 9).ThresholdMet));
Test("Reorganization retracts evidence", () =>
{
    Check(Review([output]).ThresholdMet);
    Check(!Review([output], blocks: new Dictionary<long, string> { [9] = new string('b', 64) }).ThresholdMet);
    Check(!Review([output], blocks: new Dictionary<long, string>()).ThresholdMet);
});
Test("Duplicate output counted once", () =>
{
    var partial = output with { Units = 60_000_000 };
    Check(Review([partial, partial]).ConfirmedUnits == 60_000_000);
});
Test("Conflicting duplicates rejected", () =>
    Throws<ArgumentException>(() => Review([output, output with { Units = 1 }])));
Test("Split payment", () =>
{
    var part = output with { Units = 50_000_000 };
    Check(Review([part, part with { Index = 1 }]).ThresholdMet);
});
Test("Wrong destination and non-regular kind ignored", () =>
{
    Check(!Review([output with { Address = FixtureAddress(2) }]).ThresholdMet);
    Check(!Review([output with { Kind = "coinbase" }]).ThresholdMet);
});
Test("Malformed block evidence rejected", () =>
{
    Throws<ArgumentException>(() => Review([output with { Height = 11 }]));
    Throws<ArgumentException>(() => Review([output with { BlockHash = null }]));
    Throws<ArgumentException>(() => Review([output with { Units = 0 }]));
});
Test("Aggregate bound and maximal tip", () =>
{
    Throws<ArgumentException>(() => Review([output with { Units = OfflineInvoicePolicy.MaxUnits },
        output with { Index = 1 }]));
    Check(Review([output], tip: long.MaxValue, depth: long.MaxValue - 9).ThresholdMet);
});

// Bitcoin-format transaction adapter (MazaCoin wire format). All data is synthetic
// and must never be broadcast.
var adapter = new ClassicTransactionEvidence();
const string sdkRecipient = "MPyj2TSiJ3mUjwFQ6Yzm278x7w4kmDWwhC";
const string recipientScript = "76a914b05f0d132d9237ff5808919d1ac837cc6edac69f88ac";
string TxId(string raw)
{
    var digest = SHA256.HashData(SHA256.HashData(Convert.FromHexString(raw)));
    Array.Reverse(digest);
    return Convert.ToHexString(digest).ToLowerInvariant();
}
string BlockFixture(string txid, long height = 9, string? hash = null, int confirmations = 100) =>
    System.Text.Json.JsonSerializer.Serialize(new { hash = hash ?? block, height, tx = new[] { txid }, confirmations });
string RawFixture(string outputs, bool coinbase = false) =>
    "01000000" +
    "01" +
    (coinbase ? new string('0', 64) + "ffffffff" : new string('a', 64) + "00000000") +
    "00ffffffff" + outputs + "00000000";
string PaymentOutput(long units) =>
    Convert.ToHexString(BitConverter.IsLittleEndian
        ? BitConverter.GetBytes(units)
        : BitConverter.GetBytes(units).Reverse().ToArray()) + "19" + recipientScript;
IReadOnlyList<FixtureOutput> Normalize(string raw, string? expectedId = null, string? blockJson = null,
    string? recipient = null) =>
    adapter.NormalizeConfirmed(recipient ?? sdkRecipient, expectedId ?? TxId(raw), raw, 9, block,
        blockJson ?? BlockFixture(expectedId ?? TxId(raw)));

var paymentRaw = RawFixture("01" + PaymentOutput(100_000_000));
Test("Raw txid and amount", () =>
{
    var evidence = Normalize(paymentRaw).Single();
    Check(evidence.Units == 100_000_000 && evidence.Index == 0 && evidence.TxId == TxId(paymentRaw) &&
          evidence.Height == 9 && evidence.BlockHash == block);
    Check(policy.Review(sdkRecipient, 100_000_000, 10, canonical, [evidence], 2).ThresholdMet);
    Check(!policy.Review(sdkRecipient, 100_000_000, 9, canonical, [evidence], 2).ThresholdMet);
    Check(!policy.Review(sdkRecipient, 100_000_000, 10,
          new Dictionary<long, string> { [9] = new string('b', 64) }, [evidence], 2).ThresholdMet);
});
Test("Raw txid mismatch and version tampering", () =>
{
    var txid = TxId(paymentRaw);
    Throws<ArgumentException>(() => Normalize(paymentRaw, new string('1', 64)));
    Throws<ArgumentException>(() => Normalize("03000000" + paymentRaw[8..], txid));
});
Test("Reference block identity and membership", () =>
{
    var txid = TxId(paymentRaw);
    Throws<ArgumentException>(() => Normalize(paymentRaw, blockJson: BlockFixture(txid, height: 8)));
    Throws<ArgumentException>(() => Normalize(paymentRaw, blockJson: BlockFixture(txid, hash: new string('b', 64))));
    Throws<ArgumentException>(() => Normalize(paymentRaw, blockJson: BlockFixture(new string('1', 64))));
    Throws<ArgumentException>(() => Normalize(paymentRaw, blockJson: "{\"hash\":\"" + block +
        "\",\"hash\":\"" + block + "\",\"height\":9,\"tx\":[\"" + txid + "\"]}"));
    // The adapter must never trust the daemon's reported confirmations.
    Check(Normalize(paymentRaw, blockJson: BlockFixture(txid, confirmations: 0)).Count == 1);
    Check(Normalize(paymentRaw, blockJson: BlockFixture(txid, confirmations: 99999)).Count == 1);
});
Test("Coinbase never counts", () =>
{
    Check(Normalize(RawFixture("01" + PaymentOutput(100_000_000), coinbase: true)).Count == 0);
});
Test("Destination and output index verified from serialized script", () =>
{
    Check(Normalize(paymentRaw, recipient: FixtureAddress(2)).Count == 0);
    var evidence = Normalize(RawFixture("02" + PaymentOutput(50_000_000) + PaymentOutput(50_000_000)));
    Check(evidence.Count == 2 && evidence[0].Index == 0 && evidence[1].Index == 1);
    Check(policy.Review(sdkRecipient, 100_000_000, 10, canonical, evidence, 2).ThresholdMet);
});
Test("Reject truncated and trailing transaction bytes", () =>
{
    Throws<ArgumentException>(() => Normalize(paymentRaw[..^2]));
    Throws<ArgumentException>(() => Normalize(paymentRaw + "00"));
    Throws<ArgumentException>(() => Normalize(paymentRaw[..8] + "fd0100" + paymentRaw[10..]));
    Throws<ArgumentException>(() => Normalize(paymentRaw[..8] + "ff" + new string('f', 16) + paymentRaw[10..]));
});
Test("Reject negative and excessive serialized amounts", () =>
{
    Throws<ArgumentException>(() => Normalize(RawFixture("01" + PaymentOutput(-1))));
    Throws<ArgumentException>(() => Normalize(RawFixture("01" + PaymentOutput(OfflineInvoicePolicy.MaxUnits + 1))));
    Throws<ArgumentException>(() => Normalize(RawFixture("02" + PaymentOutput(OfflineInvoicePolicy.MaxUnits) + PaymentOutput(1))));
});
Test("Segwit transaction txid uses the stripped serialization", () =>
{
    // version + marker/flag + 1 input + 1 output + witness (1 item) + locktime
    var segwitRaw = "01000000" + "0001" + "01" + new string('a', 64) + "00000000" + "00" + "ffffffff" +
                    "01" + PaymentOutput(100_000_000) + "01" + "20" + new string('c', 64) + "00000000";
    var stripped = "01000000" + "01" + new string('a', 64) + "00000000" + "00" + "ffffffff" +
                   "01" + PaymentOutput(100_000_000) + "00000000";
    var evidence = Normalize(segwitRaw, TxId(stripped)).Single();
    Check(evidence.Units == 100_000_000);
});
Test("Non-canonical or failed canonical checks never settle at zero confirmations", () =>
{
    Check(!SettlementDecision.CanSettle(SettlementState.NonCanonicalBlock, 0, 0));
    Check(!SettlementDecision.CanSettle(SettlementState.NonCanonicalBlock, 5, 0));
    Check(!SettlementDecision.CanSettle(SettlementState.NonCanonicalBlock, 5, 1));
    Check(!SettlementDecision.CanSettle(SettlementState.Unknown, 0, 0));
    Check(!SettlementDecision.CanSettle(SettlementState.Unknown, 5, 1));
    Check(SettlementDecision.CanSettle(SettlementState.Mempool, 0, 0));
    Check(!SettlementDecision.CanSettle(SettlementState.Mempool, 0, 1));
    Check(!SettlementDecision.CanSettle(SettlementState.Mempool, 0, -1));
    Check(SettlementDecision.CanSettle(SettlementState.CanonicalBlock, 1, 0));
    Check(SettlementDecision.CanSettle(SettlementState.CanonicalBlock, 1, 1));
    Check(!SettlementDecision.CanSettle(SettlementState.CanonicalBlock, 0, 0));
    Check(!SettlementDecision.CanSettle(SettlementState.CanonicalBlock, 0, 1));
    Check(!SettlementDecision.CanSettle(SettlementState.CanonicalBlock, -1, 0));
    Check(!SettlementDecision.CanSettle(SettlementState.CanonicalBlock, 3, -1));
});

Test("RPC timeout followed by successful retry in next poll", RpcTransportFixtures.TimeoutThenHealthy);
Test("RPC transport unavailable followed by successful next poll", RpcTransportFixtures.UnavailableThenHealthy);
Test("RPC caller cancellation propagates", RpcTransportFixtures.CallerCancellation);
Test("RPC JSON error remains distinct from transport failure", RpcTransportFixtures.RpcError);
Console.WriteLine($"Passed {passed} native synthetic fixture tests.");
