using System;
using System.Linq;
using System.Threading.Tasks;

using BTCPayServer.Plugins.Monero.Data;

using Microsoft.EntityFrameworkCore;

using Monero.Daemon.Common;
using Monero.Daemon.Rpc;
using Monero.Lws.Crypto.Derivation;

namespace BTCPayServer.Plugins.Monero.Services;

public class LwsInvoiceBackend(
    IMoneroLwsProvider lws,
    IDbContextFactory<MoneroDbContext> dbContextFactory,
    ISubaddressDeriver deriver) : IMoneroInvoiceBackend
{
    public Task<GetFeeEstimateResponse> GetFeeEstimate(string cryptoCode) =>
        lws.DaemonRpcClients[cryptoCode]
            .SendCommandAsync<GetFeeEstimateRequest, GetFeeEstimateResponse>(
                "get_fee_estimate", new GetFeeEstimateRequest());

    public async Task<MoneroReservedAddress> ReserveAddress(string cryptoCode, long accountIndex, string invoiceId)
    {
        var major = checked((uint)accountIndex);

        await using var db = await dbContextFactory.CreateDbContextAsync();

        var wallet = await db.StoreWallets.FindAsync(MoneroStoreWallet.DefaultKey)
                     ?? throw new InvalidOperationException("No XMR wallet configured.");

        // Atomically take the next minor index. (0,0) is the primary address, so major 0 starts at 1.
        var storeId = MoneroStoreWallet.DefaultKey;
        long first = major == 0 ? 1 : 0;

        var entity = db.Model.FindEntityType(typeof(MoneroSubaddressCounter))
                     ?? throw new InvalidOperationException("MoneroSubaddressCounter is not in the model.");
        var table = entity.GetTableName();
        var schema = entity.GetSchema() ?? "MoneroPlugin";

        // Identifiers come from our own model (not user input); values stay parameterized ({0}, {1}, {2}).
        var sql = $$"""
                    INSERT INTO "{{schema}}"."{{table}}" ("StoreId", "Major", "LastMinor")
                    VALUES ({0}, {1}, {2})
                    ON CONFLICT ("StoreId", "Major")
                    DO UPDATE SET "LastMinor" = "{{table}}"."LastMinor" + 1
                    RETURNING "LastMinor" AS "Value"
                    """;

        var rows = await db.Database
            .SqlQueryRaw<long>(sql, storeId, (int)major, first)
            .ToListAsync();
        var minor = checked((uint)rows.Single());

        var address = deriver.Derive(wallet.PrimaryAddress, wallet.PrivateViewKey, major, minor);

        await lws.UpsertSubaddress(wallet.PrimaryAddress, wallet.PrivateViewKey, major, minor, minor);

        return new MoneroReservedAddress(address, minor);
    }
}