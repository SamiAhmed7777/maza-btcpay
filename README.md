# MazaCoin (MAZA) for BTCPay Server

A BTCPay Server plugin that adds **MazaCoin (MAZA)** as a chain payment method.

Status: **v0.1.0 candidate — not published, not in the official plugin directory, no
production/live-value pilot.** BTCPay's maintainers require altcoin support to ship
as a plugin rather than as changes to BTCPay core (`btcpayserver/btcpayserver#7972`
was closed with that rule), so this repository is the plugin-shaped implementation
of the MAZA work that previously lived in the `btcpayserver-maza` source overlay.

## What the plugin does

- Registers `MAZA` as a BTCPay chain payment method (8 decimals, `maza` URI scheme).
- Allocates one address per invoice from a durable, store-scoped address pool
  (SQLite, `UPDATE ... FOR UPDATE SKIP LOCKED`, unique index on the invoice id).
- Renders the checkout, records one payment row per `(txid, output index)` and
  settles or retracts from canonical block evidence — never from the node's
  `getreceivedbyaddress` totals or a JSON `confirmations` field.
- Polls the MAZA node over JSON-RPC. MazaCoin's node has no address index, so the
  listener scans blocks from the invoice's creation window to the tip and matches
  outputs against the invoice's scriptPubKey.
- Store settings page (store-category-nav) and per-store configuration.

## Addresses and amounts

- Base58Check P2PKH version **50** (`M…`), P2SH version **9** (`4…`).
- Bech32 witness v0 with HRP `maza` (P2WPKH 20-byte / P2WSH 32-byte programs).
- 1 MAZA = 100,000,000 units. Amounts are parsed as strings into integer units and
  never through floating point. Non-ASCII look-alike characters are rejected before
  any case folding.
- Transactions are parsed in Bitcoin wire format (version, optional BIP141 witness
  marker/flag, inputs, outputs, witnesses, locktime); the txid is computed over the
  stripped serialization. Coinbase outputs never count as invoice payments.

## Configuration

Environment variables (the plugin logs a warning and disables MAZA when the URI is
missing; it never fails BTCPay startup):

- `BTCPAY_MAZA_DAEMON_URI` — node JSON-RPC endpoint (e.g. `http://127.0.0.1:12832/`)
- `BTCPAY_MAZA_DAEMON_USERNAME`, `BTCPAY_MAZA_DAEMON_PASSWORD`
- `BTCPAY_MAZA_WALLET_NAME`

A fixed default rate rule (`MAZA_USD = 0.0001`) keeps fiat invoices working for a
store that has not set its own `MAZA_<CCY>` rule.

## Tests

Offline, synthetic only — no node, no keys, no funds:

    python3 -m unittest discover -s tests -v        # Python reference model
    dotnet run --project native/FixtureTests/FixtureTests.csproj -c Release   # 31 native fixtures

The native fixtures cover exact units, address validation (P2PKH, P2SH, Bech32,
look-alikes), the durable pool (retry, restart, concurrency), reorg retraction and
the serialized-transaction adapter (coinbase, witness txid, malformed input).

Building the plugin itself needs the BTCPay Server source as a submodule at
`.upstream/btcpayserver` (see `.github/workflows/native-tests.yml`):

    git submodule update --init --recursive
    dotnet build native/BTCPayServer.Plugins.Maza/BTCPayServer.Plugins.Maza.csproj -c Release -m:1

## Not verified yet

- No end-to-end run against a live `mazad` (regtest or otherwise): the RPC paths,
  block scan and invoice lifecycle are written against the Bitcoin-family RPC
  surface and the offline fixtures, not exercised against a running daemon.
- No BTCPay install/upgrade check of a packaged `.btcpay` archive.
- No mempool/pending-payment observation (only confirmed blocks are scanned).
- Upstream dependencies are not merged: `btcpayserver/NBXplorer#593` (draft),
  `MetacoSA/NBitcoin#1400`.

Synthetic fixture addresses in tests are not wallet-derived; never send funds to them.
