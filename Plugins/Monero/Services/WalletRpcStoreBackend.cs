using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Configuration;
using BTCPayServer.Plugins.Monero.Data;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

using Monero.Wallet.Rpc;

namespace BTCPayServer.Plugins.Monero.Services;

public class WalletRpcStoreBackend : IMoneroStoreBackend
{
    private readonly IMoneroRpcProvider _rpc;
    private readonly MoneroLikeConfiguration _configuration;
    private readonly IDbContextFactory<MoneroDbContext> _dbFactory;
    private readonly ILogger<WalletRpcStoreBackend> _logger;

    public WalletRpcStoreBackend(
        IMoneroRpcProvider rpc,
        MoneroLikeConfiguration configuration,
        IDbContextFactory<MoneroDbContext> dbFactory,
        ILogger<WalletRpcStoreBackend> logger)
    {
        _rpc = rpc;
        _configuration = configuration;
        _dbFactory = dbFactory;
        _logger = logger;
    }

    public MoneroSummary GetSummary(string cryptoCode) =>
        _rpc.Summaries.TryGetValue(cryptoCode, out var summary) ? summary : null;

    public bool HasActiveWallet(string cryptoCode) =>
        _rpc.Summaries.TryGetValue(cryptoCode, out var summary) && summary.WalletAvailable;

    public string GetWalletCreationBlocker(string cryptoCode) =>
        _configuration.MoneroLikeConfigurationItems.TryGetValue(cryptoCode, out var item) &&
        item.WalletDirectory != null
            ? null
            : "This installation doesn't support wallet creation (BTCPAY_XMR_WALLET_DAEMON_WALLETDIR is not set)";

    public async Task<IReadOnlyList<MoneroAccountInfo>> GetAccounts(string cryptoCode)
    {
        if (!HasActiveWallet(cryptoCode))
        {
            return null;
        }

        var response = await _rpc.WalletRpcClients[cryptoCode]
            .SendCommandAsync<GetAccountsRequest, GetAccountsResponse>("get_accounts", new GetAccountsRequest());
        return response?.Accounts
            .Where(a => a.AccountIndex.HasValue)
            .Select(a => new MoneroAccountInfo(a.AccountIndex.Value, a.Label))
            .ToList();
    }

    public async Task<long> CreateAccount(string cryptoCode, string label)
    {
        if (string.IsNullOrWhiteSpace(label) || label.Length > MoneroAccountLabel.MaxLabelLength)
        {
            throw new ArgumentException(
                "Account label must be non-empty and cannot exceed 200 characters.",
                nameof(label));
        }

        var account = await _rpc.WalletRpcClients[cryptoCode]
            .SendCommandAsync<CreateAccountRequest, CreateAccountResponse>(
                "create_account",
                new CreateAccountRequest { Label = label });

        await using var db = await _dbFactory.CreateDbContextAsync();

        db.Set<MoneroAccountLabel>().Add(new MoneroAccountLabel
        {
            StoreId = MoneroStoreWallet.DefaultKey,
            AccountIndex = account.AccountIndex,
            Label = label
        });

        await db.SaveChangesAsync();

        return account.AccountIndex;
    }

    public async Task SetupWallet(string cryptoCode, string primaryAddress, string privateViewKey, uint restoreHeight)
    {
        await _rpc.WalletRpcClients[cryptoCode]
            .SendCommandAsync<GenerateFromKeysRequest, GenerateFromKeysResponse>("generate_from_keys",
                new GenerateFromKeysRequest
                {
                    PrimaryAddress = primaryAddress,
                    PrivateViewKey = privateViewKey,
                    WalletFileName = "wallet",
                    RestoreHeight = restoreHeight
                });

        await RecordPrimaryAddressAndViewKeyAsync(cryptoCode);
    }

    private async Task RecordPrimaryAddressAndViewKeyAsync(string cryptoCode)
    {
        try
        {
            var address = await _rpc.GetPrimaryAddress(cryptoCode);
            var viewKey = await _rpc.GetPrivateViewKey(cryptoCode);
            await _dbFactory.SaveDefaultWalletAsync(address, viewKey);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to record primary address and view key for {CryptoCode}",
                cryptoCode?.Replace("\r", string.Empty).Replace("\n", string.Empty));
        }
    }
}