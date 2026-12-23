using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Data;

using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Monero.Services;

public class LwsStoreBackend : IMoneroStoreBackend
{
    private const int ViewKeyLength = 64;
    private const uint InitialMinorRange = 500;
    private const int StandardAddressLength = 95;
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    private readonly IMoneroLwsProvider _lws;
    private readonly IDbContextFactory<MoneroDbContext> _dbContextFactory;

    public LwsStoreBackend(IMoneroLwsProvider lws, IDbContextFactory<MoneroDbContext> dbContextFactory)
    {
        _lws = lws;
        _dbContextFactory = dbContextFactory;
    }

    public string GetWalletCreationBlocker(string cryptoCode)
    {
        return null;
    }

    public async Task<IReadOnlyList<MoneroAccountInfo>> GetAccounts(string cryptoCode)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var wallet = await db.StoreWallets.FindAsync(MoneroStoreWallet.DefaultKey);
        if (wallet is null)
        {
            return null;
        }

        var res = await _lws.GetSubaddrs(wallet.PrimaryAddress, wallet.PrivateViewKey);
        var labels = await db.AccountLabels
            .Where(l => l.StoreId == wallet.StoreId)
            .ToDictionaryAsync(l => l.AccountIndex, l => l.Label);

        return res.AllSubaddrs
            .Select(e => e.AccountIndex)
            .Append(0L)
            .Distinct()
            .OrderBy(i => i)
            .Select(i => new MoneroAccountInfo(i,
                labels.TryGetValue(i, out var label) ? label : i == 0 ? "Primary" : null))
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

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var wallet = await db.StoreWallets.FirstOrDefaultAsync()
                     ?? throw new InvalidOperationException("No wallet configured.");

        var res = await _lws.GetSubaddrs(wallet.PrimaryAddress, wallet.PrivateViewKey);
        var next = res.AllSubaddrs.Select(e => e.AccountIndex).Append(0L).Max() + 1;

        // Upsert first: an orphan major with no label is harmless, but a labeled account that LWS never scans is not.
        await _lws.UpsertSubaddress(wallet.PrimaryAddress, wallet.PrivateViewKey, (uint)next, 0, InitialMinorRange - 1);

        db.AccountLabels.Add(new MoneroAccountLabel { StoreId = wallet.StoreId, AccountIndex = next, Label = label });
        await db.SaveChangesAsync();
        return next;
    }

    public async Task SetupWallet(string cryptoCode, string primaryAddress, string privateViewKey, uint restoreHeight)
    {
        if (!IsPlausibleAddress(primaryAddress))
        {
            throw new InvalidOperationException("Invalid address format");
        }

        if (!IsHex64(privateViewKey))
        {
            throw new InvalidOperationException("Invalid private view key format");
        }

        var login = await _lws.Login(primaryAddress, privateViewKey);

        // Only call import if the account starts later than the wallet's history.
        if (restoreHeight > 0 && login.StartHeight > restoreHeight)
        {
            await _lws.ImportWalletRequest(primaryAddress, privateViewKey, restoreHeight);
        }

        await _dbContextFactory.SaveDefaultWalletAsync(primaryAddress, privateViewKey);
        await _lws.UpdateSummary(cryptoCode, primaryAddress, privateViewKey);
    }

    private static bool IsPlausibleAddress(string address) =>
        !string.IsNullOrWhiteSpace(address)
        && address.Length == StandardAddressLength
        && address.All(Base58Alphabet.Contains);

    private static bool IsHex64(string key) =>
        !string.IsNullOrWhiteSpace(key)
        && key.Length == ViewKeyLength
        && key.All(Uri.IsHexDigit);
}