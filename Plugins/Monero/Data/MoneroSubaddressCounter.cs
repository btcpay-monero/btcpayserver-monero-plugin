using System.ComponentModel.DataAnnotations;

namespace BTCPayServer.Plugins.Monero.Data;

public class MoneroSubaddressCounter
{
    [MaxLength(50)]
    public string StoreId { get; set; }

    public int Major { get; set; }

    /// <summary>Last minor index handed out for this (store, major).</summary>
    public long LastMinor { get; set; }
}