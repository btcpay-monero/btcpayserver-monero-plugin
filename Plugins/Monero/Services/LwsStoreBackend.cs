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
    private const int StandardAddressLength = 95;
    private const string Base58Alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";

    private readonly IMoneroLwsProvider _lws;
    private readonly IDbContextFactory<MoneroDbContext> _dbContextFactory;

    public LwsStoreBackend(IMoneroLwsProvider lws, IDbContextFactory<MoneroDbContext> dbContextFactory)
    {
        _lws = lws;
        _dbContextFactory = dbContextFactory;
    }

    public bool SupportsAccountCreation => false;

    public string GetWalletCreationBlocker(string cryptoCode)
    {
        return null;
    }

    public Task<IReadOnlyList<MoneroAccountInfo>> GetAccounts(string cryptoCode) =>
        Task.FromResult<IReadOnlyList<MoneroAccountInfo>>(null);

    public Task<long> CreateAccount(string cryptoCode, string label) =>
        throw new NotSupportedException("The LWS backend does not support accounts.");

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