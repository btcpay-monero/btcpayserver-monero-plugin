using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Data;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

using Monero.Wallet.Rpc;

namespace BTCPayServer.Plugins.Monero.Services;

public class MoneroRpcLoadUpService(
    ILogger<MoneroRpcLoadUpService> logger,
    IMoneroRpcProvider moneroRpcProvider,
    IDbContextFactory<MoneroDbContext> moneroDbFactory)
    : IHostedService
{
    private const string CryptoCode = "XMR";

    [Obsolete("Remove optional password parameter")]
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            logger.LogInformation("Attempt to load existing wallet");

            string walletDir = moneroRpcProvider.GetWalletDirectory(CryptoCode);
            if (!string.IsNullOrEmpty(walletDir))
            {
                string password = "";
                string passwordFile = Path.Combine(walletDir, "password");
                bool passwordFileExists = File.Exists(passwordFile);
                if (passwordFileExists)
                {
                    password = await File.ReadAllTextAsync(passwordFile, cancellationToken);
                    password = password.Trim();
                }

                await moneroRpcProvider.OpenWallet(CryptoCode, "wallet", password);

                if (passwordFileExists)
                {
                    logger.LogInformation("Old wallet file password detected - deprecation started");
                    await moneroRpcProvider.ChangeWalletPassword(CryptoCode, password, "");
                    logger.LogInformation("Wallet file password cleared");
                    File.Delete(passwordFile);
                    logger.LogInformation("Legacy wallet password file deleted - deprecation finished");
                }

                logger.LogInformation("Wallet successfully loaded");
            }
            else
            {
                logger.LogInformation("No wallet directory configured, skipping wallet migration");
            }

            await moneroRpcProvider.UpdateSummary(CryptoCode);

            if (!moneroRpcProvider.Summaries.TryGetValue(CryptoCode, out var summary) || !summary.WalletAvailable)
            {
                logger.LogInformation(
                    "No active {CryptoCode} wallet available; skipping wallet persistence and account label migration",
                    CryptoCode);

                return;
            }

            await RecordPrimaryAddressAndViewKeyAsync(cancellationToken);
            await RecordAccountLabelsAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to load {CryptoCode} wallet", CryptoCode);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    private async Task RecordAccountLabelsAsync(CancellationToken ct)
    {
        try
        {
            var response = await moneroRpcProvider.WalletRpcClients[CryptoCode]
                .SendCommandAsync<GetAccountsRequest, GetAccountsResponse>(
                    "get_accounts",
                    new GetAccountsRequest(), ct);

            var labels = response?.Accounts
                .Where(x => x.AccountIndex.HasValue)
                .Select(x => new MoneroAccountLabel
                {
                    StoreId = MoneroStoreWallet.DefaultKey,
                    AccountIndex = x.AccountIndex.Value,
                    Label = x.Label
                })
                .ToList();

            if (labels is not { Count: > 0 })
            {
                logger.LogInformation(
                    "No {CryptoCode} account labels returned by wallet RPC; skipping migration",
                    CryptoCode);
                return;
            }

            await using var db = await moneroDbFactory.CreateDbContextAsync(ct);

            var strategy = db.Database.CreateExecutionStrategy();

            await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);

                await db.Set<MoneroAccountLabel>()
                    .Where(x => x.StoreId == MoneroStoreWallet.DefaultKey)
                    .ExecuteDeleteAsync(ct);

                db.Set<MoneroAccountLabel>().AddRange(labels);

                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
            });

            logger.LogInformation(
                "Migrated {Count} XMR account labels: {Labels}",
                labels.Count,
                string.Join(", ", labels.Select(x => $"{x.AccountIndex}='{x.Label}'")));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to migrate {CryptoCode} account labels", CryptoCode);
        }
    }

    private async Task RecordPrimaryAddressAndViewKeyAsync(CancellationToken ct)
    {
        try
        {
            var address = await moneroRpcProvider.GetPrimaryAddress(CryptoCode);
            var viewKey = await moneroRpcProvider.GetPrivateViewKey(CryptoCode);

            await moneroDbFactory.SaveDefaultWalletAsync(address, viewKey, ct);

            logger.LogInformation("Recorded {CryptoCode} primary address and view key", CryptoCode);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record {CryptoCode} primary address and view key", CryptoCode);
        }
    }
}