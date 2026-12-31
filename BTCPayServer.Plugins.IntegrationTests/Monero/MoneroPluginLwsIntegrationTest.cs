using System.Globalization;

using BTCPayServer.Plugins.Monero.Data;
using BTCPayServer.Plugins.Monero.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using BTCPayServer.Tests;
using BTCPayServer.Tests.Mocks;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Playwright;

using Monero.Wallet.Common;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Monero;

[Collection("Mining")]
public class MoneroPluginLwsIntegrationTest(ITestOutputHelper helper) : MoneroLwsIntegrationTestBase(helper)
{
    private const string XmrNavLink = "a.nav-link[href*='monerolike/XMR']";

    [Fact(Timeout = 300_000)]
    public async Task ShouldSettleInvoiceAfterPartialThenFullPayment()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        var invoiceId = await SetupStoreWithXmrAndCreateInvoice(s, amount: "4.20",
            "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua",
            "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702");

        // Pay half of the invoice
        await PayInvoice(s.Page, divisor: 2);

        await s.Page.GoBackAsync();
        await CreateAndSelectAccount(s, "test-account");

        // Mine some blocks to verify
        await MiningFixture.MineToHeightOffset(18);

        await AssertPartialPaymentState(s.Page, invoiceId);

        // Pay the invoice fully
        await PayInvoice(s.Page);

        await MiningFixture.MineToHeightOffset(17);
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        await AssertFullyPaidReceipt(s.Page, "$4.20");
    }

    [Fact(Timeout = 300_000)]
    public async Task ShouldReuseOriginalAddressForSubsequentPartialPayment()
    {
        await using var s = CreatePlaywrightTester();
        s.Server.PayTester.BindAllInterfaces = true;
        await s.StartAsync();

        var invoiceId = await SetupStoreWithXmrAndCreateInvoice(s, amount: "4.20",
            "4A4DAtyN2dK8XrYvCDpsoxguBZiPCMM2HJiqUDgSULG2gSHFYNAdsnyDecYzuCa9mEEZBFapRnAhcMW5vikPQzRD4656zdz",
            "69b71e86fe69fb44cadd31c18afa54b61c5353dda2b086b73ec8ee2452f6320d");

        // Pay half of the invoice
        (decimal halfOfTheOriginalPay, string originalAddress) = await PayInvoice(s.Page, divisor: 2);

        await s.Page.GoBackAsync();
        await CreateAndSelectAccount(s, "test-account");

        // Mine some blocks to verify
        await MiningFixture.MineToHeightOffset(27);
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        await AssertPartialPaymentState(s.Page, invoiceId);

        // Pay the invoice with original half
        await PayInvoice(s.Page, 1, halfOfTheOriginalPay, originalAddress);

        await MiningFixture.MineToHeightOffset(23);

        // Pay the invoice fully
        await PayInvoice(s.Page);

        // Mine blocks to verify
        await MiningFixture.MineToHeightOffset(16);

        await s.Page.Locator("#ReceiptLink").ClickAsync();

        // Second payment should reuse original address
        var destinationCells = s.Page.Locator("#PaymentDetails table tbody tr td:first-child .truncate-center-text");
        var destinations = await destinationCells.AllInnerTextsAsync();
        Assert.Equal(3, destinations.Count);
        Assert.Equal(originalAddress, destinations[0]);
        Assert.Equal(originalAddress, destinations[1]);
    }

    [Fact(Timeout = 300_000)]
    public async Task ShouldSettlePartiallyPaidInvoiceAfterSwitchingToLws()
    {
        // start with RPC
        Environment.SetEnvironmentVariable("BTCPAY_XMR_BACKEND", "monero-wallet-rpc");

        await using var s = CreatePlaywrightTester();
        s.Server.PayTester.BindAllInterfaces = true;
        await s.StartAsync();

        var invoiceId = await SetupStoreWithXmrAndCreateInvoice(s, amount: "4.20",
            "46XrbnmU2KoKLavQrwNssD5VuGEXyNF6a9YuD3MFPuvMMRvg1HwrE6JTsS6aP429arUaGQAtFLoL88uNm8XYSGRE5MKF3xr",
            "7be43aa7a8bd1ec2f00569153f7e71e5360219d7bf0f16a5c38f28de0e2d3e06");

        (_, string address) = await PayInvoice(s.Page, divisor: 2);
        await MiningFixture.MineToHeightOffset(18);
        await s.Page.GoBackAsync();
        await AssertPartialPaymentState(s.Page, invoiceId); // wallet-rpc has recorded it

        // Switch backend and restart on the same database
        await s.Page.GotoAsync("about:blank");
        Environment.SetEnvironmentVariable("BTCPAY_XMR_BACKEND", "monero-lws-server");
        await s.Server.PayTester.RestartAsync();
        s.Server.PayTester.GetService<IMoneroLwsProvider>(); // throws if still on wallet-rpc

        await s.GoToUrl($"/i/{invoiceId}");
        await s.Page.ClickAsync("#DetailsToggle");
        var rotatedAddress = await GetInvoiceAddress(s.Page);

        // Pay the invoice fully
        await PayInvoice(s.Page);

        await MiningFixture.MineToHeightOffset(17);
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();

        await AssertFullyPaidReceipt(s.Page, "$4.20");

        SetupMockRates(s); // the restart dropped the mocks
        await s.GoToUrl($"/stores/{s.StoreId}");
        await CreateInvoice(s, "4.20");
        var newAddress = await GetInvoiceAddress(s.Page);

        Assert.NotEqual(address, newAddress);
        Assert.NotEqual(rotatedAddress, newAddress);
    }

    [Fact]
    public async Task ShouldUseSelectedAccountForNewInvoices()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        // Invoice 1 is created while account 0 is selected
        await SetupStoreWithXmrAndCreateInvoice(s, amount: "1.00",
            "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua",
            "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702");
        var firstAddress = await GetInvoiceAddress(s.Page);

        // Back to the store page, the invoice page has no store navigation
        await s.Page.GoBackAsync();

        // Create account "test-account" and select it
        var accountIndex = int.Parse(await CreateAndSelectAccount(s, "test-account"));
        Assert.True(accountIndex > 0);

        // Invoice 2 must be derived on the new major
        await CreateInvoice(s, "4.20");
        var secondAddress = await GetInvoiceAddress(s.Page);
        Assert.NotEqual(firstAddress, secondAddress);

        // One counter row per major used, each advanced past 0
        var dbFactory = s.Server.PayTester.GetService<IDbContextFactory<MoneroDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken))
        {
            var rows = await db.Set<MoneroSubaddressCounter>()
                .ToListAsync(cancellationToken: TestContext.Current.CancellationToken);
            var dump = string.Join(", ", rows.Select(r => $"{r.StoreId}/{r.Major}={r.LastMinor}"));

            // Invoice 1 used account 0 (minor 1, since (0,0) is the primary address)
            Assert.True(rows.Any(r => r.Major == 0 && r.LastMinor >= 1), $"no use of major 0: [{dump}]");

            // Invoice 2 used the selected account, and nothing else
            Assert.True(rows.Any(r => r.Major == accountIndex), $"no use of major {accountIndex}: [{dump}]");
            Assert.Equal(2, rows.Count);
        }

        // Paying invoice 2 proves LWS scans the range registered for the new major
        await PayInvoice(s.Page);
        await MiningFixture.MineToHeightOffset(17);
        TestContext.Current.CancellationToken.ThrowIfCancellationRequested();
        await AssertFullyPaidReceipt(s.Page, "$4.20");
    }

    [Fact]
    public async Task ShouldLoadViewWalletOnStartUpIfExistsInDb()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();
        await IntegrationTestUtils.CreateDbRecordWithXmrWallet(MoneroStoreWallet.DefaultKey,
            "4A4DAtyN2dK8XrYvCDpsoxguBZiPCMM2HJiqUDgSULG2gSHFYNAdsnyDecYzuCa9mEEZBFapRnAhcMW5vikPQzRD4656zdz",
            "69b71e86fe69fb44cadd31c18afa54b61c5353dda2b086b73ec8ee2452f6320d");

        await s.RegisterNewUser(true);
        await s.CreateNewStore();

        await s.Page.Locator(XmrNavLink).ClickAsync();

        var walletNotAvailable = await s.Page
            .Locator("li.list-group-item:text('Wallet available: False')")
            .InnerTextAsync();

        Assert.Contains("Wallet available: False", walletNotAvailable);

        // Re-run the startup logic, now that the record exists
        var loadUp = s.Server.PayTester
            .GetService<IEnumerable<IHostedService>>()
            .OfType<MoneroLwsLoadUpService>()
            .Single();
        await loadUp.StartAsync(CancellationToken.None);

        await s.Page.Locator(XmrNavLink).ClickAsync();

        var walletAvailable = await s.Page
            .Locator("li.list-group-item:text('Wallet available: True')")
            .InnerTextAsync();

        Assert.Contains("Wallet available: True", walletAvailable);
    }

    [Fact]
    public async Task ShouldFailWhenWrongPrimaryAddress()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        await s.Page.Locator(XmrNavLink).ClickAsync();
        await SubmitWalletDetails(s,
            "wrongprimaryaddress78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua",
            "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702");

        var errorText = await s.Page
            .Locator("div.validation-summary-errors li")
            .InnerTextAsync();

        Assert.Equal("Could not generate view wallet from keys: Invalid address format", errorText);
    }

    [Fact]
    public async Task ShouldFailWhenWrongViewKey()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        await s.Page.Locator(XmrNavLink).ClickAsync();
        await SubmitWalletDetails(s,
            "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua",
            "wrongKey8e8c1979b4c7dae13dc149fd95cd7ff2883becffe160c21f9e02c821c08");

        var errorText = await s.Page
            .Locator("div.validation-summary-errors li")
            .InnerTextAsync();

        Assert.Equal("Could not generate view wallet from keys: Invalid private view key format", errorText);
    }

    private static async Task SubmitWalletDetails(PlaywrightTester s, string primaryAddress, string privateViewKey)
    {
        await s.Page.Locator("input#PrimaryAddress").FillAsync(primaryAddress);
        await s.Page.Locator("input#PrivateViewKey").FillAsync(privateViewKey);
        await s.Page.Locator("input#RestoreHeight").FillAsync("0");
        await s.Page.ClickAsync("button[name='command'][value='set-wallet-details']");
    }

    private static void SetupMockRates(PlaywrightTester s)
    {
        if (!s.Server.PayTester.MockRates)
        {
            return;
        }

        var rateProviderFactory = s.Server.PayTester.GetService<RateProviderFactory>();
        rateProviderFactory.Providers.Clear();

        var coinAverageMock = new MockRateProvider();
        coinAverageMock.ExchangeRates.Add(new PairRate(CurrencyPair.Parse("BTC_USD"), new BidAsk(5000m)));
        coinAverageMock.ExchangeRates.Add(new PairRate(CurrencyPair.Parse("BTC_EUR"), new BidAsk(4000m)));
        coinAverageMock.ExchangeRates.Add(new PairRate(CurrencyPair.Parse("XMR_BTC"), new BidAsk(4500m)));
        rateProviderFactory.Providers.Add("coingecko", coinAverageMock);

        var kraken = new MockRateProvider();
        kraken.ExchangeRates.Add(new PairRate(CurrencyPair.Parse("BTC_USD"), new BidAsk(50000m)));
        kraken.ExchangeRates.Add(new PairRate(CurrencyPair.Parse("XMR_USD"), new BidAsk(150m)));
        kraken.ExchangeRates.Add(new PairRate(CurrencyPair.Parse("XMR_BTC"), new BidAsk(0.003m)));
        rateProviderFactory.Providers.Add("kraken", kraken);
    }

    private static async Task<string> SetupStoreWithXmrAndCreateInvoice(
        PlaywrightTester s,
        string amount,
        string primaryAddress,
        string privateViewKey
    )
    {
        SetupMockRates(s);
        await s.RegisterNewUser(true);
        await s.CreateNewStore(preferredExchange: "Kraken");
        await s.Page.Locator(XmrNavLink).ClickAsync();
        await SubmitWalletDetails(s, primaryAddress, privateViewKey);
        var message = await s.Page
            .GetByText("View-only wallet created. The wallet will soon become available.")
            .InnerTextAsync();
        Assert.Contains("View-only wallet created", message);

        // Set rate provider
        await s.Page.Locator("#menu-item-General").ClickAsync();
        await s.Page.Locator("#menu-item-Rates").ClickAsync();
        await s.Page.FillAsync("#DefaultCurrencyPairs", "BTC_USD,XMR_USD,XMR_BTC");
        await s.Page.SelectOptionAsync("#PrimarySource_PreferredExchange", "kraken");
        await s.Page.Locator("#page-primary").ClickAsync();

        // Enable xmr wallet
        await s.Page.Locator(XmrNavLink).ClickAsync();

        // reload until Enabled shows up
        var enabled = s.Page.Locator("#Enabled");
        for (var i = 0; i < 90 && await enabled.CountAsync() == 0; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken);
            await s.Page.ReloadAsync();
        }

        await enabled.CheckAsync();
        await s.Page.SelectOptionAsync("#SettlementConfirmationThresholdChoice", "3");
        await s.Page.ClickAsync("#SaveButton");

        return await CreateInvoice(s, amount);
    }

    private static async Task<string> CreateInvoice(PlaywrightTester s, string amount)
    {
        // Generate a new invoice
        await s.Page.Locator("a.nav-link[href*='invoices']").ClickAsync();
        await s.Page.Locator("#page-primary").ClickAsync();
        await s.Page.FillAsync("#Amount", amount);
        await s.Page.FillAsync("#BuyerEmail", "monero@monero.com");
        await s.Page.Locator("#page-primary").ClickAsync();

        // View the invoice (the list is newest first and may hold several invoices)
        var href = await s.Page.Locator("a[href^='/i/']").First.GetAttributeAsync("href");
        var invoiceId = href?.Split("/i/").Last()!;
        await s.Page.Locator($"a[href='/i/{invoiceId}']").ClickAsync();
        await s.Page.ClickAsync("#DetailsToggle");

        // Verify the total fiat amount
        var totalFiat = await s.Page
            .Locator("#PaymentDetails-TotalFiat dd.clipboard-button")
            .InnerTextAsync();
        Assert.Equal($"${amount}", totalFiat);

        return invoiceId;
    }

    private static async Task<string> CreateAndSelectAccount(PlaywrightTester s, string label)
    {
        // Create a new account label
        await s.Page.Locator(XmrNavLink).ClickAsync();
        await s.Page.FillAsync("#NewAccountLabel", label);
        await s.Page.ClickAsync("button[name='command'][value='add-account']");

        // Select the new account
        await s.Page.Locator(XmrNavLink).ClickAsync();
        var index = await s.Page.Locator("#AccountIndex option").Last.GetAttributeAsync("value");
        Assert.NotNull(index);
        await s.Page.SelectOptionAsync("#AccountIndex", index);
        await s.Page.ClickAsync("#SaveButton");

        // Verify selected account index
        await s.Page.Locator(XmrNavLink).ClickAsync();
        Assert.Equal(index, await s.Page.Locator("#AccountIndex").InputValueAsync());
        return index;
    }

    private static async Task<string> GetInvoiceAddress(IPage page)
    {
        var address = await page.Locator("#Address_XMR-CHAIN [data-text]")
            .GetAttributeAsync("data-text");
        Assert.NotNull(address);
        return address;
    }

    private static async Task<(decimal AmountPaid, string Address)> PayInvoice(
        IPage page,
        int divisor = 1,
        decimal? amountDueXmr = null,
        string? address = null)
    {
        address ??= await GetInvoiceAddress(page);

        if (amountDueXmr is null)
        {
            var raw = await page.Locator("#PaymentDetails-AmountDue dd.clipboard-button")
                .GetAttributeAsync("data-clipboard");
            amountDueXmr = decimal.Parse(raw!, CultureInfo.InvariantCulture);
        }

        var piconero = (long)(amountDueXmr.Value * 1_000_000_000_000m / divisor);

        await GetCashCowWalletRpc().TransferAsync([
            new TransferDestination { Address = address, Amount = piconero }
        ]);

        return (piconero / 1_000_000_000_000m, address);
    }

    private static async Task AssertFullyPaidReceipt(IPage page, string expectedFiatAmount)
    {
        await page.Locator("#ReceiptLink").ClickAsync();
        var amountPaidSection = page.Locator("#InvoiceSummary .d-flex.flex-column",
            new PageLocatorOptions { HasText = "Amount Paid" });
        await Assertions.Expect(amountPaidSection.Locator("dt.fs-2")).ToHaveTextAsync(expectedFiatAmount);
    }
}