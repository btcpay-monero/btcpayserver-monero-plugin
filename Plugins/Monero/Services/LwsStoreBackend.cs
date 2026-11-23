using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Monero.Services;

public class LwsStoreBackend : IMoneroStoreBackend
{
    private readonly IMoneroLwsProvider _lws;

    public LwsStoreBackend(IMoneroLwsProvider lws)
    {
        _lws = lws;
    }

    // LWS has no wallet-rpc accounts; hide the "add account" UI.
    public bool SupportsAccountCreation => false;

    public string GetWalletCreationBlocker(string cryptoCode)
    {
        // TODO: return a reason string if LWS admin access isn't configured, otherwise null
        return null;
    }

    public Task<IReadOnlyList<MoneroAccountInfo>> GetAccounts(string cryptoCode) =>
        Task.FromResult<IReadOnlyList<MoneroAccountInfo>>(null);

    public Task<long> CreateAccount(string cryptoCode, string label) =>
        throw new NotSupportedException("The LWS backend does not support accounts.");

    public Task SetupWallet(string cryptoCode, string primaryAddress, string privateViewKey, uint restoreHeight)
    {
        // TODO: register address + view key with LWS (add_account), with restoreHeight as start height,
        // then persist via SaveDefaultWalletAsync like the wallet-rpc backend does.
        throw new NotImplementedException();
    }
}