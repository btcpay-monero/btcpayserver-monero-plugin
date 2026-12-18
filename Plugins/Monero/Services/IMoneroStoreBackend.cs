using System.Collections.Generic;
using System.Threading.Tasks;

namespace BTCPayServer.Plugins.Monero.Services;

public sealed record MoneroAccountInfo(long Index, string Label);

public interface IMoneroStoreBackend
{
    /// <summary>Whether the UI should offer "add account".</summary>
    bool SupportsAccountCreation { get; }

    /// <summary>Null if wallet setup is possible, otherwise a user-facing reason why not.</summary>
    string GetWalletCreationBlocker(string cryptoCode);

    /// <summary>Returns null when accounts are unavailable or the backend has no account concept.</summary>
    Task<IReadOnlyList<MoneroAccountInfo>> GetAccounts(string cryptoCode);

    Task<long> CreateAccount(string cryptoCode, string label);

    Task SetupWallet(string cryptoCode, string primaryAddress, string privateViewKey, uint restoreHeight);
}