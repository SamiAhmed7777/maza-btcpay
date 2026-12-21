using System;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.Abstractions.Models;
using BTCPayServer.Configuration;
using BTCPayServer.Hosting;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Data;
using BTCPayServer.Plugins.Maza.Payments;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Maza.InvoicePolicy;

namespace BTCPayServer.Plugins.Maza;

public sealed class MazaPlugin : BaseBTCPayServerPlugin
{
    public override Version Version => new(0, 1, 0);

    public override IBTCPayServerPlugin.PluginDependency[] Dependencies { get; } =
    [
        new() { Identifier = "BTCPayServer", Condition = ">=2.5.0" }
    ];

    public override void Execute(IServiceCollection services)
    {
        var network = new MazaNetwork
        {
            CryptoCode = "MAZA",
            DisplayName = "MazaCoin",
            Divisibility = 8,
            CryptoImagePath = "maza.svg",
            UriScheme = "maza",
            // No exchange lists MAZA. A fixed default keeps fiat invoices working for a
            // store that has not set its own rate rule; a store can override MAZA_<CCY>.
            DefaultRateRules =
            [
                "MAZA_USD = 0.0001",
                "MAZA_BTC = MAZA_USD / BTC_USD"
            ]
        };
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId(network.CryptoCode);
        services.AddDefaultPrettyName(pmi, network.DisplayName);
        services.AddBTCPayNetwork(network);

        services.AddSingleton(ConfigureMaza);
        services.AddSingleton<MazaAddressPool>();
        services.AddSingleton(provider =>
            (IPaymentMethodHandler)ActivatorUtilities.CreateInstance(provider, typeof(MazaPaymentMethodHandler), network));
        services.AddSingleton(provider =>
            (IPaymentLinkExtension)ActivatorUtilities.CreateInstance(provider, typeof(MazaPaymentLinkExtension), network, pmi));
        services.AddSingleton(provider =>
            (ICheckoutModelExtension)ActivatorUtilities.CreateInstance(provider, typeof(MazaCheckoutModelExtension), network, pmi));
        services.AddPluginDbContext<MazaDbContext>();
        services.AddHostedService<MazaAddressPoolHostedService>();
        services.AddHostedService<MazaListener>();
        services.AddSingleton<OfflineInvoicePolicy>();
        services.AddUIExtension("store-category-nav", "/Views/NavExtension.cshtml");
    }

    private static MazaConfiguration ConfigureMaza(IServiceProvider serviceProvider)
    {
        var configuration = serviceProvider.GetRequiredService<IConfiguration>();
        var logger = serviceProvider.GetRequiredService<ILogger<MazaPlugin>>();
        var result = new MazaConfiguration();

        var daemonUri = configuration.GetOrDefault<Uri?>("BTCPAY_MAZA_DAEMON_URI", null);
        var username = configuration.GetOrDefault<string?>("BTCPAY_MAZA_DAEMON_USERNAME", null);
        var password = configuration.GetOrDefault<string?>("BTCPAY_MAZA_DAEMON_PASSWORD", null);
        var wallet = configuration.GetOrDefault<string?>("BTCPAY_MAZA_WALLET_NAME", null);

        if (daemonUri is null)
        {
            logger.LogWarning("BTCPAY_MAZA_DAEMON_URI is not configured; MAZA payments are disabled");
            return result;
        }

        result.Items["MAZA"] = new MazaConfigurationItem
        {
            DaemonRpcUri = daemonUri,
            Username = username,
            Password = password,
            WalletName = wallet
        };
        logger.LogInformation("MAZA node configured at {Uri}", daemonUri);
        return result;
    }
}
