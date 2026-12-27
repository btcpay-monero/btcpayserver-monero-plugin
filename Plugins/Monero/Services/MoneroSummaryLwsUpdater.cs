using System;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Logging;
using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Data;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Monero.Services;

public class MoneroSummaryLwsUpdater : IHostedService
{
    private readonly IMoneroLwsProvider _MoneroLwsProvider;
    private readonly MoneroLikeConfiguration _moneroLikeConfiguration;
    private readonly IDbContextFactory<MoneroDbContext> _dbFactory;

    public Logs Logs { get; }

    private CancellationTokenSource _Cts;
    private string _registeredAddress;

    public MoneroSummaryLwsUpdater(IMoneroLwsProvider moneroLwsProvider,
        MoneroLikeConfiguration moneroLikeConfiguration,
        IDbContextFactory<MoneroDbContext> dbFactory,
        Logs logs)
    {
        _MoneroLwsProvider = moneroLwsProvider;
        _moneroLikeConfiguration = moneroLikeConfiguration;
        _dbFactory = dbFactory;
        Logs = logs;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _Cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        foreach (var moneroLikeConfigurationItem in _moneroLikeConfiguration.MoneroLikeConfigurationItems)
        {
            _ = StartLoop(moneroLikeConfigurationItem.Key, _Cts.Token);
        }

        return Task.CompletedTask;
    }

    private async Task StartLoop(string cryptoCode, CancellationToken cancellation)
    {
        Logs.PayServer.LogInformation("Starting listening Monero-like daemons ({CryptoCode})", cryptoCode);
        try
        {
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    await using var db = await _dbFactory.CreateDbContextAsync(cancellation);
                    var wallet = await db.StoreWallets.FindAsync([MoneroStoreWallet.DefaultKey], cancellation);

                    await _MoneroLwsProvider.UpdateSummary(cryptoCode, wallet?.PrimaryAddress, wallet?.PrivateViewKey);

                    if (wallet is not null && wallet.PrimaryAddress != _registeredAddress)
                    {
                        await _MoneroLwsProvider.Login(wallet.PrimaryAddress, wallet.PrivateViewKey);
                        await _MoneroLwsProvider.EnsurePaymentWebhook(wallet.PrimaryAddress, cancellation);
                        _registeredAddress = wallet.PrimaryAddress;
                    }

                    var delay = _MoneroLwsProvider.IsAvailable(cryptoCode)
                        ? TimeSpan.FromMinutes(1)
                        : TimeSpan.FromSeconds(10);
                    await Task.Delay(delay, cancellation);
                }
                catch (Exception ex) when (!cancellation.IsCancellationRequested)
                {
                    Logs.PayServer.LogError(ex, "Unhandled exception in Summary updater ({CryptoCode})", cryptoCode);
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellation);
                }
            }
        }
        catch when (cancellation.IsCancellationRequested)
        {
            // ignored
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _Cts?.Cancel();
        _Cts?.Dispose();
        return Task.CompletedTask;
    }
}