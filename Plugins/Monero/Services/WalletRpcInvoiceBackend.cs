using System.Threading.Tasks;

using Monero.Daemon.Common;
using Monero.Daemon.Rpc;
using Monero.Wallet.Rpc;

namespace BTCPayServer.Plugins.Monero.Services;

public class WalletRpcInvoiceBackend(IMoneroRpcProvider rpc) : IMoneroInvoiceBackend
{
    // Not async on purpose: the request starts immediately and is awaited later, as in the old handler.
    public Task<GetFeeEstimateResponse> GetFeeEstimate(string cryptoCode) =>
        rpc.DaemonRpcClients[cryptoCode]
            .SendCommandAsync<GetFeeEstimateRequest, GetFeeEstimateResponse>(
                "get_fee_estimate", new GetFeeEstimateRequest());

    public async Task<MoneroReservedAddress> ReserveAddress(string cryptoCode, long accountIndex, string invoiceId)
    {
        var res = await rpc.WalletRpcClients[cryptoCode]
            .SendCommandAsync<CreateAddressRequest, CreateAddressResponse>(
                "create_address",
                new CreateAddressRequest
                {
                    Label = $"btcpay invoice #{invoiceId}",
                    AccountIndex = accountIndex
                });
        return new MoneroReservedAddress(res.Address, res.Index);
    }
}