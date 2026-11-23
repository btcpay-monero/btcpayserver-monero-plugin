using System;
using System.Threading.Tasks;

using Monero.Daemon.Common;
using Monero.Daemon.Rpc;

namespace BTCPayServer.Plugins.Monero.Services;

public class LwsInvoiceBackend(IMoneroLwsProvider lws) : IMoneroInvoiceBackend
{
    // Fee estimate comes from the daemon, same as with wallet-rpc.
    // Requires DaemonRpcClients to be public and on IMoneroLwsProvider.
    public Task<GetFeeEstimateResponse> GetFeeEstimate(string cryptoCode) =>
        lws.DaemonRpcClients[cryptoCode]
            .SendCommandAsync<GetFeeEstimateRequest, GetFeeEstimateResponse>(
                "get_fee_estimate", new GetFeeEstimateRequest());

    public Task<MoneroReservedAddress> ReserveAddress(string cryptoCode, long accountIndex, string invoiceId)
    {
        // TODO, the real LWS work. There is no wallet that can "create_address" for us, so:
        //  1. take the next unused subaddress index (persist the counter in MoneroDbContext, per account)
        //  2. derive the subaddress locally from the stored primary address + private view key
        //  3. make sure LWS watches that subaddress (provision it) so incoming payments are reported
        //  4. return new MoneroReservedAddress(derivedAddress, index)
        throw new NotImplementedException("LWS subaddress reservation is not implemented yet.");
    }
}