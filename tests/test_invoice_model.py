import hashlib
import tempfile
import sqlite3
from unittest.mock import patch
import unittest
from concurrent.futures import ThreadPoolExecutor
from dataclasses import replace
from pathlib import Path

from invoice_model import (ALPHABET, MAX_UNITS, Output, initialize, parse_amount,
                           preload_fixture, reserve, review_evidence, valid_mainnet_address)

# Test-only synthetic hash160 data, never intended to receive funds.
def fixture_address(i, version=50):
    raw = bytes([version]) + i.to_bytes(20, "big")
    raw += hashlib.sha256(hashlib.sha256(raw).digest()).digest()[:4]
    n = int.from_bytes(raw, "big")
    result = ""
    while n:
        n, digit = divmod(n, 58)
        result = ALPHABET[digit] + result
    return result

class InvoiceTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.db = Path(self.temp.name) / "fixture.sqlite"
        initialize(self.db)
        self.address = fixture_address(1)
        self.block = "a" * 64
        self.out = Output("1" * 64, 0, self.address, 100_000_000, 9, self.block)

    def check(self, outputs, tip=10, canonical=None, depth=2):
        return review_evidence(self.address, 100_000_000, tip,
                               {9: self.block} if canonical is None else canonical, outputs, depth)

    def test_connections_close_on_success_and_failure(self):
        opened = []
        connect = sqlite3.connect

        def capture(*args, **kwargs):
            conn = connect(*args, **kwargs)
            opened.append(conn)
            self.addCleanup(conn.close)
            return conn

        with patch("invoice_model.sqlite3.connect", side_effect=capture):
            initialize(self.db)
            preload_fixture(self.db, self.address)
            reserve(self.db, "retry", "1")
            reserve(self.db, "retry", "1")
            with self.assertRaises(ValueError):
                reserve(self.db, "different", "1")
        self.assertTrue(opened)
        for conn in opened:
            with self.assertRaises(sqlite3.ProgrammingError):
                conn.execute("SELECT 1")

    def test_exact_units(self):
        for text, expected in [("0.00000001", 1), ("1.00000001", 100000001),
                               ("10000000000", MAX_UNITS), ("12.34", 1234000000)]:
            self.assertEqual(parse_amount(text), expected)

    def test_bad_amounts(self):
        for bad in ["0", "-1", "1e-8", "0.000000001", "10000000000.00000001",
                    "1\n", " 1", "NaN", 1.0, True, "١"]:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                parse_amount(bad)

    def test_sdk_fixture(self):
        self.assertTrue(valid_mainnet_address("MPyj2TSiJ3mUjwFQ6Yzm278x7w4kmDWwhC"))
        self.assertTrue(valid_mainnet_address("4gWasxcKk3avCgnkNDZDy4MvnPpogpNRgM"))

    def test_wrong_network_and_checksum(self):
        self.assertFalse(valid_mainnet_address(fixture_address(1, 111)))
        self.assertFalse(valid_mainnet_address(self.address[:-1] + ("1" if self.address[-1] != "1" else "2")))

    def test_reservation_retry_and_restart(self):
        preload_fixture(self.db, self.address)
        self.assertEqual(reserve(self.db, "invoice-a", "1.0"), self.address)
        initialize(self.db)
        self.assertEqual(reserve(self.db, "invoice-a", "1.00000000"), self.address)
        with self.assertRaises(ValueError):
            reserve(self.db, "invoice-a", "2")

    def test_concurrent_unique_reservations(self):
        for i in range(1, 17):
            preload_fixture(self.db, fixture_address(i))
        with ThreadPoolExecutor(max_workers=8) as pool:
            addresses = list(pool.map(lambda i: reserve(self.db, str(i), "1"), range(16)))
        self.assertEqual(len(set(addresses)), 16)

    def test_concurrent_same_invoice(self):
        for i in range(1, 5):
            preload_fixture(self.db, fixture_address(i))
        with ThreadPoolExecutor(max_workers=4) as pool:
            addresses = list(pool.map(lambda _: reserve(self.db, "same", "1"), range(4)))
        self.assertEqual(len(set(addresses)), 1)

    def test_pool_exhaustion(self):
        with self.assertRaises(ValueError):
            reserve(self.db, "invoice-a", "1")

    def test_confirmed_is_not_settled(self):
        result = self.check([self.out])
        self.assertTrue(result["threshold_met"])
        self.assertEqual(result["settlement"], "manual-review-only")

    def test_mempool_does_not_count(self):
        result = self.check([replace(self.out, height=None, block_hash=None)])
        self.assertEqual(result["pending_units"], 100_000_000)
        self.assertFalse(result["threshold_met"])

    def test_insufficient_depth(self):
        self.assertFalse(self.check([self.out], tip=9)["threshold_met"])

    def test_reorganization_retracts_evidence(self):
        self.assertTrue(self.check([self.out])["threshold_met"])
        self.assertFalse(self.check([self.out], canonical={9: "b"*64})["threshold_met"])
        self.assertFalse(self.check([self.out], canonical={})["threshold_met"])

    def test_duplicate_output_not_counted_twice(self):
        partial = replace(self.out, units=60_000_000)
        self.assertFalse(self.check([partial, partial])["threshold_met"])

    def test_conflicting_duplicates_rejected(self):
        with self.assertRaises(ValueError):
            self.check([self.out, replace(self.out, units=1)])

    def test_split_payment(self):
        part = replace(self.out, units=50_000_000)
        self.assertTrue(self.check([part, replace(part, index=1)])["threshold_met"])

    def test_wrong_destination_and_staking_ignored(self):
        self.assertFalse(self.check([replace(self.out, address=fixture_address(2))])["threshold_met"])
        self.assertFalse(self.check([replace(self.out, kind="coinstake")])["threshold_met"])

    def test_untrusted_height_units_rejected(self):
        for bad in [replace(self.out, height=11), replace(self.out, units=True),
                    replace(self.out, block_hash=None)]:
            with self.subTest(bad=bad), self.assertRaises(ValueError):
                self.check([bad])

if __name__ == "__main__":
    unittest.main()
