using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Maza.Configuration;
using BTCPayServer.Plugins.Maza.Data;
using BTCPayServer.Plugins.Maza.Services;
using BTCPayServer.Services.Stores;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Maza;

/// <summary>
/// Keeps a small buffer of unused receiving addresses per store in the plugin's
/// table, so an invoice can always be given a fresh address even right after a
/// restart. Each address is generated with the store id as the node wallet account,
/// which is the per-store isolation boundary inside the single node wallet.
/// </summary>
public class MazaAddressPoolHostedService : BackgroundService
{
    public const int TargetFreeAddresses = 20;

    private readonly MazaConfiguration _configuration;
    private readonly MazaAddressPool _pool;
    private readonly StoreRepository _storeRepository;
    private readonly ILogger<MazaAddressPoolHostedService> _logger;

    public MazaAddressPoolHostedService(
        MazaConfiguration configuration,
        MazaAddressPool pool,
        StoreRepository storeRepository,
        ILogger<MazaAddressPoolHostedService> logger)
    {
        _configuration = configuration;
        _pool = pool;
        _storeRepository = storeRepository;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RefillAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MAZA address pool refill failed");
            }
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
            }
            catch (TaskCanceledException)
            {
                break;
            }
        }
    }

    private async Task RefillAsync(CancellationToken ct)
    {
        var item = _configuration.Get("MAZA");
        if (item?.DaemonRpcUri is null)
        {
            return;
        }
        var stores = await _storeRepository.GetStores();
        if (stores.Length == 0)
        {
            return;
        }
        using var rpc = new MazaRpcClient(item.DaemonRpcUri, item.Username, item.Password);
        foreach (var store in stores)
        {
            var free = await _pool.FreeCountAsync(store.Id, ct);
            if (free >= TargetFreeAddresses)
            {
                continue;
            }
            var missing = TargetFreeAddresses - free;
            for (var i = 0; i < missing; i++)
            {
                ct.ThrowIfCancellationRequested();
                var address = await rpc.GetNewAddressAsync(store.Id, ct);
                await _pool.AddAsync(store.Id, address, ct);
            }
            _logger.LogInformation("MAZA address pool refilled for store {StoreId}: {Missing} new addresses ({Free} free)",
                store.Id, missing, await _pool.FreeCountAsync(store.Id, ct));
        }
    }
}
