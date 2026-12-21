using System.Globalization;
using BTCPayServer.Payments;
using BTCPayServer.Services.Invoices;
using Microsoft.AspNetCore.Mvc;

namespace BTCPayServer.Plugins.Maza.Payments;

public class MazaPaymentLinkExtension : IPaymentLinkExtension
{
    private readonly MazaNetwork _network;

    public MazaPaymentLinkExtension(PaymentMethodId paymentMethodId, MazaNetwork network)
    {
        PaymentMethodId = paymentMethodId;
        _network = network;
    }

    public PaymentMethodId PaymentMethodId { get; }

    public string? GetPaymentLink(PaymentPrompt prompt, IUrlHelper? urlHelper)
    {
        var due = prompt.Calculate().Due;
        // Eight decimals exactly: MAZA has 8 (COIN = 100,000,000).
        return $"{_network.UriScheme}:{prompt.Destination}?amount={due.ToString("0.00000000", CultureInfo.InvariantCulture)}";
    }
}
