namespace BTCPayServer.Plugins.Monero.Payments;

public class MoneroLwsPaymentEvent
{
    public string CryptoCode { get; set; } = "XMR";
    public string TransactionHash { get; set; }
    public uint OutputIndex { get; set; }
    public long Amount { get; set; }
    public uint SubaccountIndex { get; set; }
    public uint SubaddressIndex { get; set; }
    public int Confirmations { get; set; }
    public ulong BlockHeight { get; set; }

    public override string ToString() =>
        $"{CryptoCode}: LWS payment hook ({TransactionHash} out={OutputIndex} amount={Amount} to={SubaccountIndex}/{SubaddressIndex} conf={Confirmations})";
}