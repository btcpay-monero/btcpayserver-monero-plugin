using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

using BTCPayServer.Payments;
using BTCPayServer.Plugins.Monero.Data;
using BTCPayServer.Plugins.Monero.Payments;
using BTCPayServer.Services.Invoices;

using Microsoft.EntityFrameworkCore;

namespace BTCPayServer.Plugins.Monero.Services;

public class LwsInvoiceMigration(
    InvoiceRepository invoices,
    PaymentMethodHandlerDictionary handlers,
    IDbContextFactory<MoneroDbContext> dbFactory,
    IMoneroLwsProvider lws)
{
    public async Task Run(MoneroStoreWallet wallet, long tip, CancellationToken ct)
    {
        var pmi = PaymentTypes.CHAIN.GetPaymentMethodId("XMR");
        var handler = (MoneroLikePaymentMethodHandler)handlers[pmi];

        await SeedCounters(wallet, pmi, handler, ct);

        var open = (await invoices.GetMonitoredInvoices(pmi, ct))
            .Where(i => i.GetPaymentPrompt(pmi)?.Activated is true)
            .ToArray();
        if (open.Length == 0)
        {
            return;
        }

        foreach ((uint major, uint minor) in open.SelectMany(i => UsedIndexes(i, pmi, handler)).Distinct())
        {
            await lws.UpsertSubaddress(wallet.PrimaryAddress, wallet.PrivateViewKey, major, minor, minor);
        }

        if (tip <= 0)
        {
            throw new InvalidOperationException("Daemon height unknown, skipping rescan");
        }

        // ~120 s per block, plus about a day of margin
        var oldest = open.Min(i => i.InvoiceTime);
        var blocks = (long)((DateTimeOffset.UtcNow - oldest).TotalSeconds / 120) + 720;
        await lws.Rescan(wallet.PrimaryAddress, Math.Max(0, tip - blocks), ct);
    }

    private static IEnumerable<(uint Major, uint Minor)> UsedIndexes(
        InvoiceEntity invoice, PaymentMethodId pmi, MoneroLikePaymentMethodHandler handler)
    {
        if (invoice.GetPaymentPrompt(pmi) is { Activated: true } prompt)
        {
            var d = handler.ParsePaymentPromptDetails(prompt.Details);
            yield return ((uint)d.AccountIndex, (uint)d.AddressIndex);
        }

        foreach (var payment in invoice.GetPayments(false).Where(p => p.PaymentMethodId == pmi))
        {
            var p = handler.ParsePaymentDetails(payment.Details);
            yield return ((uint)p.SubaccountIndex, (uint)p.SubaddressIndex);
        }
    }

    private async Task SeedCounters(MoneroStoreWallet wallet, PaymentMethodId pmi,
        MoneroLikePaymentMethodHandler handler, CancellationToken ct)
    {
        var highest = new Dictionary<uint, uint>();

        const int pageSize = 500;
        var skip = 0;
        InvoiceEntity[] page;
        do
        {
            page = await invoices.GetInvoices(
                new InvoiceQuery { IncludeArchived = true, Skip = skip, Take = pageSize }, ct);

            foreach ((uint major, uint minor) in page.SelectMany(i => UsedIndexes(i, pmi, handler)))
            {
                highest[major] = Math.Max(minor, highest.GetValueOrDefault(major));
            }

            skip += pageSize;
        } while (page.Length == pageSize);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach ((uint major, uint minor) in highest)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "MoneroPlugin"."MoneroSubaddressCounter" ("StoreId", "Major", "LastMinor")
                VALUES ({wallet.StoreId}, {(int)major}, {(long)minor})
                ON CONFLICT ("StoreId", "Major")
                DO UPDATE SET "LastMinor" = GREATEST("MoneroSubaddressCounter"."LastMinor", EXCLUDED."LastMinor")
                """, ct);
        }
    }
}