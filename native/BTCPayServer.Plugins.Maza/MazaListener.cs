using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Client.Models;
using BTCPayServer.Data;
using BTCPayServer.Events;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Payments;
using BTCPayServer.Plugins.Maza.Services;
using BTCPayServer.Services.Invoices;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Maza.InvoicePolicy;

namespace BTCPayServer.Plugins.Maza;

/// <summary>
/// Polls the MAZA node for transactions paying an invoice address and records one
/// payment row per (txid, output index). Settlement is derived from the canonical
/// chain (getblockhash(height) must equal the block the tx claims), never from the
/// node's getreceivedbyaddress totals.
/// </summary>
public class MazaListener : BackgroundService
{
    private const int PollSeconds = 10;
    private const decimal UnitsPerMaza = 100_000_000m;

    private readonly InvoiceRepository _invoiceRepository;
    private readonly EventAggregator _eventAggregator;
    private readonly PaymentService _paymentService;
    private readonly PaymentMethodHandlerDictionary _handlers;
    private readonly MazaConfiguration _configuration;
    private readonly ILogger<MazaListener> _logger;

    public MazaListener(
        InvoiceRepository invoiceRepository,
        EventAggregator eventAggregator,
        PaymentService paymentService,
        PaymentMethodHandlerDictionary handlers,
        MazaConfiguration configuration,
        ILogger<MazaListener> logger)
    {
        _invoiceRepository = invoiceRepository;
        _eventAggregator = eventAggregator;
        _paymentService = paymentService;
        _handlers = handlers;
        _configuration = configuration;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MAZA listener poll failed");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(PollSeconds), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private async Task PollAsync(CancellationToken ct)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("MAZA");
        if (!_handlers.TryGetValue(pmi, out var h))
        {
            return;
        }
        var handler = (MazaPaymentMethodHandler)h;
        var item = _configuration.Get("MAZA");
        if (item?.DaemonRpcUri is null)
        {
            return;
        }

        using var rpc = new MazaRpcClient(item.DaemonRpcUri, item.Username, item.Password, walletName: item.WalletName);
        long tip;
        try
        {
            tip = await rpc.GetBlockCountAsync(ct);
        }
        catch (MazaRpcException)
        {
            return;
        }

        var monitored = await _invoiceRepository.GetMonitoredInvoices(pmi);
        var byId = monitored.ToDictionary(i => i.Id);

        // GetMonitoredInvoices stops returning an invoice once its payment is settled
        // and the invoice is complete, so a reorganization after settlement would never
        // be seen. Re-check recent invoices that carry a MAZA payment (reorg window).
        try
        {
            var recent = await _invoiceRepository.GetInvoices(new InvoiceQuery
            {
                StartDate = DateTimeOffset.UtcNow.AddHours(-2),
                IncludeArchived = true,
                Take = 200
            });
            foreach (var inv in recent)
            {
                if (byId.ContainsKey(inv.Id))
                {
                    continue;
                }
                var p = inv.GetPaymentPrompt(pmi);
                if (p?.Destination is null || !p.Activated)
                {
                    continue;
                }
                if (!inv.GetPayments(false).Any(x => x.PaymentMethodId == pmi))
                {
                    continue;
                }
                byId[inv.Id] = inv;
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "MAZA listener recent-invoice scan failed");
        }

        foreach (var invoice in byId.Values)
        {
            var prompt = invoice.GetPaymentPrompt(pmi);
            if (prompt?.Destination is null || !prompt.Activated)
            {
                continue;
            }
            try
            {
                await CheckInvoiceAsync(invoice, prompt, pmi, handler, rpc, tip, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MAZA listener failed for invoice {InvoiceId}", invoice.Id);
            }
        }
    }

    private async Task CheckInvoiceAsync(
        InvoiceEntity invoice,
        PaymentPrompt prompt,
        PaymentMethodId pmi,
        MazaPaymentMethodHandler handler,
        MazaRpcClient rpc,
        long tip,
        CancellationToken ct)
    {
        var address = prompt.Destination!;
        var promptDetails = handler.ParsePaymentPromptDetails(prompt.Details);
        var required = promptDetails.InvoiceSettledConfirmationThreshold
                       ?? (invoice.SpeedPolicy == SpeedPolicy.HighSpeed ? 0 : 1);

        var existing = invoice.GetPayments(false)
            .Where(p => p.PaymentMethodId == pmi)
            .ToDictionary(p => p.Id, p => p);

        var seen = new HashSet<string>();
        var updated = new List<PaymentEntity>();
        var scanHealthy = true;

        if (!OfflineInvoicePolicy.TryGetScriptPubKey(address, out var script))
        {
            return;
        }
        var scriptHex = Convert.ToHexString(script).ToLowerInvariant();

        long? startHeight;
        try
        {
            startHeight = await FindStartHeightAsync(rpc, invoice.InvoiceTime, tip, ct);
        }
        catch (MazaRpcException)
        {
            return;
        }
        if (startHeight is null)
        {
            return;
        }

        // MazaCoin's node has no address index, so scan blocks from the invoice's
        // creation window to the tip and match outputs to the invoice script.
        for (long height = startHeight.Value; height <= tip; height++)
        {
            string blockHash;
            JsonElement block;
            try
            {
                blockHash = await rpc.GetBlockHashAsync(height, ct);
                block = await rpc.GetBlockAsync(blockHash, 2, ct);
            }
            catch (MazaRpcException)
            {
                scanHealthy = false;
                break;
            }
            if (block.ValueKind != JsonValueKind.Object ||
                !block.TryGetProperty("hash", out var bhField) || bhField.ValueKind != JsonValueKind.String ||
                !string.Equals(bhField.GetString(), blockHash, StringComparison.OrdinalIgnoreCase) ||
                !block.TryGetProperty("height", out var hField) || hField.ValueKind != JsonValueKind.Number ||
                !hField.TryGetInt64(out var blockHeight) || blockHeight != height ||
                !block.TryGetProperty("tx", out var txs) || txs.ValueKind != JsonValueKind.Array)
            {
                scanHealthy = false;
                break;
            }
            var confirmations = (int)Math.Max(0, tip - height + 1);
            foreach (var tx in txs.EnumerateArray())
            {
                if (tx.ValueKind != JsonValueKind.Object)
                {
                    scanHealthy = false;
                    continue;
                }
                var txid = tx.TryGetProperty("txid", out var tid) && tid.ValueKind == JsonValueKind.String
                    ? tid.GetString() : null;
                if (string.IsNullOrEmpty(txid))
                {
                    scanHealthy = false;
                    continue;
                }
                if (!tx.TryGetProperty("vout", out var vouts) || vouts.ValueKind != JsonValueKind.Array)
                {
                    scanHealthy = false;
                    continue;
                }
                foreach (var vout in vouts.EnumerateArray())
                {
                    if (!PaysToScript(vout, scriptHex))
                    {
                        continue;
                    }
                    var index = vout.TryGetProperty("n", out var n) ? n.GetInt64() : 0;
                    var units = ParseUnits(vout);
                    if (units <= 0)
                    {
                        continue;
                    }
                    var id = $"{txid}#{index}";
                    if (!seen.Add(id))
                    {
                        continue;
                    }

                    var details = new MazaPaymentData
                    {
                        TransactionId = txid,
                        BlockHash = blockHash,
                        BlockHeight = height,
                        ConfirmationCount = confirmations,
                        OutputIndex = index,
                        AmountUnits = units,
                        InvoiceSettledConfirmationThreshold = promptDetails.InvoiceSettledConfirmationThreshold
                    };
                    var status = SettlementDecision.CanSettle(SettlementState.CanonicalBlock, confirmations, required)
                        ? PaymentStatus.Settled
                        : PaymentStatus.Processing;

                    if (existing.TryGetValue(id, out var prior))
                    {
                        var priorDetails = prior.GetDetails<MazaPaymentData>(handler);
                        if (prior.Status != status || priorDetails?.ConfirmationCount != confirmations ||
                            priorDetails?.BlockHash != details.BlockHash)
                        {
                            prior.Status = status;
                            prior.Details = JToken.FromObject(details, handler.Serializer);
                            updated.Add(prior);
                        }
                    }
                    else
                    {
                        var paymentData = new PaymentData
                        {
                            Status = status,
                            Amount = units / UnitsPerMaza,
                            Created = DateTimeOffset.UtcNow,
                            Id = id,
                            Currency = "MAZA",
                            InvoiceDataId = invoice.Id
                        }.Set(invoice, handler, details);
                        var payment = await _paymentService.AddPayment(paymentData, new HashSet<string> { txid });
                        if (payment is not null)
                        {
                            _logger.LogInformation("MAZA invoice {InvoiceId} received payment {Id} {Amount} MAZA ({Confirmations} conf)",
                                invoice.Id, id, units / UnitsPerMaza, confirmations);
                            await ReceivedPayment(invoice, payment);
                        }
                    }
                }
            }
        }

        // Anything recorded before that the chain no longer shows is retracted
        // (reorganization or dropped transaction) rather than silently kept.
        // Only when every lookup in this scan succeeded: a transient RPC error must
        // not read as "the chain no longer has this payment".
        if (scanHealthy)
        {
            foreach (var (id, prior) in existing)
            {
                if (seen.Contains(id))
                {
                    continue;
                }
                if (prior.Status != PaymentStatus.Unaccounted)
                {
                    prior.Status = PaymentStatus.Unaccounted;
                    updated.Add(prior);
                }
            }
        }

        if (updated.Count > 0)
        {
            await _paymentService.UpdatePayments(updated);
        }

        // The host's watcher does not reopen Settled invoices. Re-read persisted
        // accounting (including other payment methods) before reopening a naturally
        // settled invoice whose MAZA evidence is no longer sufficiently confirmed.
        // Retry this reconciliation even when the invalidated row was already saved
        // by a previous poll before an interrupted invoice-status update.
        var reopened = false;
        if (scanHealthy && existing.Values.Any(p => p.Status != PaymentStatus.Settled))
        {
            var current = await _invoiceRepository.GetInvoice(invoice.Id, true);
            if (current is { Status: InvoiceStatus.Settled } &&
                current.ExceptionStatus != InvoiceExceptionStatus.Marked)
            {
                // Match BTCPay InvoiceWatcher's actual confirmation accounting,
                // rather than treating any surviving payment row as sufficient.
                var unconfirmedPaid = current.GetPayments(false)
                    .Where(p => p.Status == PaymentStatus.Processing)
                    .Sum(p => p.InvoicePaidAmount.Net);
                if (current.MinimumNetDue + unconfirmedPaid > 0.0m)
                {
                    // Return to Processing and let the host handle underpayment,
                    // expiry and reconfirmation. Do not override manually marked,
                    // Invalid, Expired, or otherwise unrelated invoices.
                    current.Status = InvoiceStatus.Processing;
                    await _invoiceRepository.UpdateInvoiceStatus(current.Id, current.GetInvoiceState());
                    _eventAggregator.Publish(new InvoiceDataChangedEvent(current));
                    reopened = true;
                }
            }
        }
        if (updated.Count > 0 || reopened)
        {
            _eventAggregator.Publish(new InvoiceNeedUpdateEvent(invoice.Id));
        }
    }

    private static async Task<(string? BlockHash, long Height, int Confirmations, SettlementState State, bool Ok)> CanonicalBlockAsync(
        JsonElement tx, MazaRpcClient rpc, long tip, CancellationToken ct)
    {
        if (!tx.TryGetProperty("blockhash", out var bh) || bh.ValueKind != JsonValueKind.String)
        {
            return (null, 0, 0, SettlementState.Mempool, true);
        }
        var blockHash = bh.GetString();
        if (string.IsNullOrEmpty(blockHash))
        {
            return (null, 0, 0, SettlementState.Mempool, true);
        }
        try
        {
            var block = await rpc.GetBlockAsync(blockHash, 1, ct);
            if (!block.TryGetProperty("height", out var h) || h.ValueKind != JsonValueKind.Number)
            {
                return (blockHash, 0, 0, SettlementState.Unknown, false);
            }
            var height = h.GetInt64();
            if (height < 0 || height > tip)
            {
                return (blockHash, height, 0, SettlementState.Unknown, false);
            }
            var canonicalHash = await rpc.GetBlockHashAsync(height, ct);
            if (!string.Equals(canonicalHash, blockHash, StringComparison.OrdinalIgnoreCase))
            {
                return (blockHash, height, 0, SettlementState.NonCanonicalBlock, true);
            }
            var confirmations = (int)Math.Max(0, tip - height + 1);
            return (blockHash, height, confirmations, SettlementState.CanonicalBlock, true);
        }
        catch (MazaRpcException)
        {
            return (blockHash, 0, 0, SettlementState.Unknown, false);
        }
    }

    private static async Task<long?> FindStartHeightAsync(MazaRpcClient rpc, DateTimeOffset invoiceTime, long tip, CancellationToken ct)
    {
        // First block whose timestamp is at or after the invoice time (with an hour of slack).
        long lo = 0, hi = tip;
        var target = invoiceTime.ToUnixTimeSeconds() - 3600;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            var hash = await rpc.GetBlockHashAsync(mid, ct);
            var header = await rpc.GetBlockHeaderAsync(hash, ct);
            var time = header.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.Number
                ? t.GetInt64() : 0;
            if (time < target) lo = mid + 1; else hi = mid;
        }
        return lo;
    }

    private static bool PaysToScript(JsonElement vout, string scriptHex)
    {
        if (!vout.TryGetProperty("scriptPubKey", out var spk) || spk.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (spk.TryGetProperty("hex", out var hex) && hex.ValueKind == JsonValueKind.String)
        {
            return string.Equals(hex.GetString(), scriptHex, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    private static bool PaysTo(JsonElement vout, string address)
    {
        if (!vout.TryGetProperty("scriptPubKey", out var spk) || spk.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        if (spk.TryGetProperty("addresses", out var addrs) && addrs.ValueKind == JsonValueKind.Array)
        {
            foreach (var a in addrs.EnumerateArray())
            {
                if (a.ValueKind == JsonValueKind.String &&
                    string.Equals(a.GetString(), address, StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        if (spk.TryGetProperty("address", out var single) && single.ValueKind == JsonValueKind.String)
        {
            return string.Equals(single.GetString(), address, StringComparison.Ordinal);
        }
        return false;
    }

    private static long ParseUnits(JsonElement vout)
    {
        if (!vout.TryGetProperty("value", out var value))
        {
            return 0;
        }
        // The node serialises the value as a decimal JSON number in whole coins.
        // Parse the raw token text as decimal (not double) and scale to units.
        var raw = value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null;
        if (raw is null || !decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var coins))
        {
            return 0;
        }
        return (long)decimal.Round(coins * UnitsPerMaza, 0, MidpointRounding.AwayFromZero);
    }

    private async Task ReceivedPayment(InvoiceEntity invoice, PaymentEntity payment)
    {
        var prompt = invoice.GetPaymentPrompt(payment.PaymentMethodId);
        if (prompt is not null && prompt.Activated && prompt.Destination == payment.Destination)
        {
            invoice = await _invoiceRepository.GetInvoice(invoice.Id) ?? invoice;
        }
        _eventAggregator.Publish(new InvoiceEvent(invoice, InvoiceEvent.ReceivedPayment) { Payment = payment });
    }
}
