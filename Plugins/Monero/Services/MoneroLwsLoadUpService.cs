using System;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Data;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Monero.Services;

public class MoneroLwsLoadUpService(
    ILogger<MoneroLwsLoadUpService> logger,
    IMoneroLwsProvider lws,
    IServiceScopeFactory scopeFactory) : IHostedService
{
    private const string CryptoCode = "XMR";

    public async Task StartAsync(CancellationToken ct)
    {
        try
        {
            logger.LogInformation("Loading existing wallets from DB into LWS");

            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<MoneroDbContext>();

            var wallet = await db.StoreWallets
                .AsNoTracking()
                .SingleOrDefaultAsync(w => w.StoreId == MoneroStoreWallet.DefaultKey, ct);

            if (wallet is null)
            {
                logger.LogInformation("No default {CryptoCode} wallet stored, skipping LWS login.", CryptoCode);
                return;
            }

            await lws.Login(wallet.PrimaryAddress, wallet.PrivateViewKey);
            var summary = await lws.UpdateSummary(CryptoCode, wallet.PrimaryAddress, wallet.PrivateViewKey);

            var migration = scope.ServiceProvider.GetRequiredService<LwsInvoiceMigration>();
            await migration.Run(wallet, summary?.CurrentHeight ?? 0, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load {CryptoCode} wallet into LWS.", CryptoCode);
        }
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}