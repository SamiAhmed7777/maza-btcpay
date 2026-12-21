using System;
using System.Threading.Tasks;
using BTCPayServer.Data;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Data;
using BTCPayServer.Plugins.Maza.Services;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace BTCPayServer.Plugins.Maza.Payments;

public class MazaPaymentMethodHandler : IPaymentMethodHandler
{
    private readonly MazaNetwork _network;
    private readonly MazaConfiguration _configuration;
    private readonly MazaAddressPool _pool;
    private readonly ILogger<MazaPaymentMethodHandler> _logger;

    public MazaPaymentMethodHandler(
        MazaNetwork network,
        MazaConfiguration configuration,
        MazaAddressPool pool,
        ILogger<MazaPaymentMethodHandler> logger)
    {
        _network = network;
        _configuration = configuration;
        _pool = pool;
        _logger = logger;
        PaymentMethodId = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
    }

    public JsonSerializer Serializer { get; } = BlobSerializer.CreateSerializer().Serializer;
    public PaymentMethodId PaymentMethodId { get; }

    public bool IsConfigured => _configuration.Get(_network.CryptoCode)?.DaemonRpcUri is not null;

    private MazaRpcClient? CreateClient()
    {
        var item = _configuration.Get(_network.CryptoCode);
        if (item?.DaemonRpcUri is null)
        {
            return null;
        }
        return new MazaRpcClient(item.DaemonRpcUri, item.Username, item.Password, walletName: item.WalletName);
    }

    public Task BeforeFetchingRates(PaymentMethodContext context)
    {
        context.Prompt.Currency = _network.CryptoCode;
        context.Prompt.Divisibility = _network.Divisibility;
        return Task.CompletedTask;
    }

    public async Task ConfigurePrompt(PaymentMethodContext context)
    {
        using var rpc = CreateClient();
        if (rpc is null)
        {
            throw new PaymentMethodUnavailableException("BTCPAY_MAZA_DAEMON_URI is not configured");
        }

        try
        {
            await rpc.GetBlockCountAsync();
        }
        catch (Exception ex)
        {
            throw new PaymentMethodUnavailableException($"MAZA node is not available: {ex.Message}");
        }

        var invoice = context.InvoiceEntity;
        var address = await _pool.ReserveAsync(invoice.StoreId, invoice.Id);
        if (address is null)
        {
            // Pool empty: ask the node wallet for one address for this store, persist it, then reserve it.
            var fresh = await rpc.GetNewAddressAsync(invoice.StoreId);
            await _pool.AddAsync(invoice.StoreId, fresh);
            address = await _pool.ReserveAsync(invoice.StoreId, invoice.Id);
        }
        if (address is null)
        {
            throw new PaymentMethodUnavailableException("No free MAZA address could be reserved");
        }

        var config = ParsePaymentMethodConfig(context.PaymentMethodConfig);
        var details = new MazaPaymentPromptDetails
        {
            InvoiceSettledConfirmationThreshold = config.InvoiceSettledConfirmationThreshold
        };

        context.Prompt.Destination = address;
        context.Prompt.Details = JObject.FromObject(details, Serializer);
        context.TrackedDestinations.Add(address);
        _logger.LogInformation("MAZA invoice {InvoiceId} reserved address {Address}", invoice.Id, address);
    }

    public MazaPaymentPromptDetails ParsePaymentMethodConfig(JToken config)
    {
        return config.ToObject<MazaPaymentPromptDetails>(Serializer) ?? new MazaPaymentPromptDetails();
    }

    object IPaymentMethodHandler.ParsePaymentMethodConfig(JToken config) => ParsePaymentMethodConfig(config);

    public MazaPaymentPromptDetails ParsePaymentPromptDetails(JToken details)
    {
        return details.ToObject<MazaPaymentPromptDetails>(Serializer) ?? new MazaPaymentPromptDetails();
    }

    object IPaymentMethodHandler.ParsePaymentPromptDetails(JToken details) => ParsePaymentPromptDetails(details);

    public MazaPaymentData ParsePaymentDetails(JToken details)
    {
        return details.ToObject<MazaPaymentData>(Serializer)
               ?? throw new FormatException($"Invalid {nameof(MazaPaymentData)}");
    }

    object IPaymentMethodHandler.ParsePaymentDetails(JToken details) => ParsePaymentDetails(details);
}
