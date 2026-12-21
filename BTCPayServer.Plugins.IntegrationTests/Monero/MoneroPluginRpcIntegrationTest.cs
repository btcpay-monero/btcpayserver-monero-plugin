using System.Globalization;

using BTCPayServer.Plugins.Monero.Data;
using BTCPayServer.Plugins.Monero.Services;
using BTCPayServer.Rating;
using BTCPayServer.Services.Rates;
using BTCPayServer.Tests;
using BTCPayServer.Tests.Mocks;

using Microsoft.EntityFrameworkCore;
using Microsoft.Playwright;

using Monero.Wallet.Common;
using Monero.Wallet.Rpc;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Monero;

[Collection("Mining")]
public class MoneroPluginRpcIntegrationTest(ITestOutputHelper helper) : MoneroRpcIntegrationTestBase(helper)
{
    [Fact(Timeout = 300_000)]
    public async Task ShouldSettleInvoiceAfterPartialThenFullPayment()
    {
        await using var s = CreatePlaywrightTester();
        s.Server.PayTester.BindAllInterfaces = true;
        await s.StartAsync();

        var invoiceId = await SetupStoreWithXmrAndCreateInvoice(s, amount: "4.20",
            "46Rfn53jQRgYRjTjcX8BnxdKivDcqEkWtSiAqW4KsHy2MiPPweECCEGczzwnTy16mUBxbWBZdAZg8ZASjQ1cEYwA7eZ47ZV",
            "942910761ec1dacda5aab7e2962a4afef0190f8ebfdb706ba0248fcf3243ad01");

        // Pay half of the invoice
        await PayInvoice(s.Page, divisor: 2);

        await s.Page.GoBackAsync();
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();

        // Create a new account label
        const string accountLabel = "test-account";
        await s.Page.FillAsync("#NewAccountLabel", accountLabel);
        await s.Page.ClickAsync("button[name='command'][value='add-account']");

        // Verify account label was persisted
        var dbFactory = s.Server.PayTester.GetService<IDbContextFactory<MoneroDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        var accountLabelRecord = await db.Set<MoneroAccountLabel>()
            .AsNoTracking()
            .SingleAsync(
                x => x.StoreId == MoneroStoreWallet.DefaultKey && x.Label == accountLabel,
                TestContext.Current.CancellationToken);

        Assert.True(accountLabelRecord.AccountIndex > 0);

        // Select primary Account Index
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        var newAccountIndex = await s.Page.Locator("#AccountIndex option").Last.GetAttributeAsync("value");
        Assert.NotNull(newAccountIndex);
        await s.Page.SelectOptionAsync("#AccountIndex", newAccountIndex);
        await s.Page.ClickAsync("#SaveButton");

        // Verify selected account index
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        var selectedValue = await s.Page.Locator("#AccountIndex").InputValueAsync();
        Assert.Equal(newAccountIndex, selectedValue);

        // Mine some blocks to verify
        await MiningFixture.MineToHeightOffset(28);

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
            "44v7uYLw5BJRGckGD1BDoahExKmktpfnpWXJuPoqw3Gj3D8uvjtEN2UK9ApBTRm7nyRfZvPur8qnKLzYvMFWFtB4LCth5zp",
            "354ee039f503016c7500ea6780d0e293764f9e30978eac77869d3e6d18f6b3aa");

        // Pay half of the invoice
        (decimal halfOfTheOriginalPay, string originalAddress) = await PayInvoice(s.Page, divisor: 2);

        await s.Page.GoBackAsync();
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();

        // Create a new account label
        await s.Page.FillAsync("#NewAccountLabel", "test-account");
        await s.Page.ClickAsync("button[name='command'][value='add-account']");

        // Select primary Account Index
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        var newAccountIndex = await s.Page.Locator("#AccountIndex option").Last.GetAttributeAsync("value");
        Assert.NotNull(newAccountIndex);
        await s.Page.SelectOptionAsync("#AccountIndex", newAccountIndex);
        await s.Page.ClickAsync("#SaveButton");

        // Verify selected account index
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        var selectedValue = await s.Page.Locator("#AccountIndex").InputValueAsync();
        Assert.Equal(newAccountIndex, selectedValue);

        // Mine some blocks to verify
        await MiningFixture.MineToHeightOffset(28);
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

    private static async Task<string> SetupStoreWithXmrAndCreateInvoice(
        PlaywrightTester s,
        string amount,
        string primaryAddress,
        string privateViewKey
    )
    {
        if (s.Server.PayTester.MockRates)
        {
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

        await s.RegisterNewUser(true);
        await s.CreateNewStore(preferredExchange: "Kraken");
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        await s.Page.Locator("input#PrimaryAddress").FillAsync(primaryAddress);
        await s.Page.Locator("input#PrivateViewKey").FillAsync(privateViewKey);
        await s.Page.Locator("input#RestoreHeight").FillAsync("0");
        await s.Page.ClickAsync("button[name='command'][value='set-wallet-details']");
        var message = await s.Page
            .GetByText("View-only wallet created. The wallet will soon become available.")
            .InnerTextAsync();
        Assert.Contains("View-only wallet created", message);
        await AssertWalletPersisted(s, primaryAddress, privateViewKey);
        await Task.Delay(TimeSpan.FromSeconds(5),
            TestContext.Current
                .CancellationToken); // wallet-rpc needs some time to create wallet files. refactor this later

        // Set rate provider
        await s.Page.Locator("#menu-item-General").ClickAsync();
        await s.Page.Locator("#menu-item-Rates").ClickAsync();
        await s.Page.FillAsync("#DefaultCurrencyPairs", "BTC_USD,XMR_USD,XMR_BTC");
        await s.Page.SelectOptionAsync("#PrimarySource_PreferredExchange", "kraken");
        await s.Page.Locator("#page-primary").ClickAsync();

        // Enable xmr wallet
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        await s.Page.CheckAsync("#Enabled");
        await s.Page.SelectOptionAsync("#SettlementConfirmationThresholdChoice", "3");
        await s.Page.ClickAsync("#SaveButton");

        // Generate a new invoice
        await s.Page.Locator("a.nav-link[href*='invoices']").ClickAsync();
        await s.Page.Locator("#page-primary").ClickAsync();
        await s.Page.FillAsync("#Amount", amount);
        await s.Page.FillAsync("#BuyerEmail", "monero@monero.com");
        await s.Page.Locator("#page-primary").ClickAsync();

        // View the invoice
        var href = await s.Page.Locator("a[href^='/i/']").GetAttributeAsync("href");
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

    private static async Task AssertWalletPersisted(PlaywrightTester s, string primaryAddress, string privateViewKey)
    {
        var dbFactory = s.Server.PayTester.GetService<IDbContextFactory<MoneroDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        var wallet = await db.StoreWallets
            .AsNoTracking()
            .SingleOrDefaultAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(wallet);
        Assert.Equal(primaryAddress, wallet.PrimaryAddress);
        Assert.Equal(privateViewKey, wallet.PrivateViewKey);
    }

    private static async Task AssertFullyPaidReceipt(IPage page, string expectedFiatAmount)
    {
        await page.Locator("#ReceiptLink").ClickAsync();
        var amountPaidSection = page.Locator("#InvoiceSummary .d-flex.flex-column",
            new PageLocatorOptions { HasText = "Amount Paid" });
        await Assertions.Expect(amountPaidSection.Locator("dt.fs-2")).ToHaveTextAsync(expectedFiatAmount);
    }

    private static async Task<(decimal AmountPaid, string Address)> PayInvoice(
        IPage page,
        int divisor = 1,
        decimal? amountDueXmr = null,
        string? address = null)
    {
        address ??= await page.Locator("#Address_XMR-CHAIN [data-text]")
            .GetAttributeAsync("data-text");

        if (amountDueXmr is null)
        {
            var raw = await page.Locator("#PaymentDetails-AmountDue dd.clipboard-button")
                .GetAttributeAsync("data-clipboard");
            amountDueXmr = decimal.Parse(raw!, CultureInfo.InvariantCulture);
        }

        var piconero = (long)(amountDueXmr.Value * 1_000_000_000_000m / divisor);

        await GetCashCowWalletRpc().TransferAsync([
            new TransferDestination { Address = address!, Amount = piconero }
        ]);

        return (piconero / 1_000_000_000_000m, address!);
    }

    [Fact]
    public async Task ShouldMigrateAccountLabelsOnStartUp()
    {
        const string primaryAddress =
            "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua";
        const string privateViewKey =
            "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702";
        const string firstLabel = "first-account";
        const string secondLabel = "second-account";

        await IntegrationTestUtils.CreateTestXmrWalletFilesViaRpc(
            primaryAddress, privateViewKey, "");

        var accountIndices = await IntegrationTestUtils.CreateTestXmrWalletAccountLabelsViaRpc(
            firstLabel, secondLabel);

        await IntegrationTestUtils.CloseTestXmrWalletFilesViaRpc();

        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        var dbFactory = s.Server.PayTester.GetService<IDbContextFactory<MoneroDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync(TestContext.Current.CancellationToken);

        var labels = await db.Set<MoneroAccountLabel>()
            .AsNoTracking()
            .Where(x => x.StoreId == MoneroStoreWallet.DefaultKey)
            .ToDictionaryAsync(x => x.AccountIndex, x => x.Label,
                TestContext.Current.CancellationToken);

        Assert.Equal(firstLabel, labels[accountIndices.First]);
        Assert.Equal(secondLabel, labels[accountIndices.Second]);
    }

    [Fact]
    public async Task ShouldFailWhenWrongPrimaryAddress()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        await s.Page.Locator("input#PrimaryAddress")
            .FillAsync("wrongprimaryaddresscu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua");
        await s.Page.Locator("input#PrivateViewKey")
            .FillAsync("1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702");
        await s.Page.Locator("input#RestoreHeight").FillAsync("0");
        await s.Page.ClickAsync("button[name='command'][value='set-wallet-details']");
        var errorText = await s.Page
            .Locator("div.validation-summary-errors li")
            .InnerTextAsync();

        Assert.Equal("Could not generate view wallet from keys: Failed to parse public address", errorText);
    }

    [Fact]
    public async Task ShouldFailWhenWalletFileAlreadyExists()
    {
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();

        IMoneroRpcProvider moneroRpcProvider = s.Server.PayTester.GetService<IMoneroRpcProvider>();
        await moneroRpcProvider.WalletRpcClients["XMR"]
            .SendCommandAsync<GenerateFromKeysRequest, GenerateFromKeysResponse>("generate_from_keys",
                new GenerateFromKeysRequest
                {
                    PrimaryAddress =
                        "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua",
                    PrivateViewKey = "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702",
                    WalletFileName = "wallet",
                    Password = ""
                }, TestContext.Current.CancellationToken);
        await moneroRpcProvider.CloseWallet("XMR");

        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        await s.Page.Locator("input#PrimaryAddress")
            .FillAsync(
                "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua");
        await s.Page.Locator("input#PrivateViewKey")
            .FillAsync("1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702");
        await s.Page.Locator("input#RestoreHeight").FillAsync("0");
        await s.Page.ClickAsync("button[name='command'][value='set-wallet-details']");
        var errorText = await s.Page
            .Locator("div.validation-summary-errors li")
            .InnerTextAsync();

        Assert.Equal("Could not generate view wallet from keys: Wallet already exists.", errorText);
    }

    [Fact]
    public async Task ShouldLoadViewWalletOnStartUpIfExists()
    {
        const string primaryAddress =
            "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua";
        const string privateViewKey = "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702";
        await IntegrationTestUtils.CreateTestXmrWalletFilesViaRpc(primaryAddress, privateViewKey, "");
        await IntegrationTestUtils.CloseTestXmrWalletFilesViaRpc();
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        await AssertWalletPersisted(s, primaryAddress, privateViewKey);

        var walletRpcIsAvailable = await s.Page
            .Locator("li.list-group-item:text('Wallet available: True')")
            .InnerTextAsync();

        Assert.Contains("Wallet available: True", walletRpcIsAvailable);
    }

    [Fact(
        Skip = "Requires container environment / proper local wallet path",
        SkipUnless = nameof(IntegrationTestUtils.RunsInContainer),
        SkipType = typeof(IntegrationTestUtils)
    )]
    public async Task ShouldLoadViewWalletWithPasswordOnStartUpIfExists()
    {
        const string primaryAddress =
            "43S43rG2jJc7Dj1Pywjcu1Vq78xnETacP9tyLCdKKn2WD1vuzjVSGAUTK4ygNgkKqvQ9R9DCqB8NhPdJdrpv7UN642rgRua";
        const string privateViewKey = "1884e6e3c7f31d69cb9dd73d0e69656499dd8a12a152f70c59b561fe6b0fd702";
        await IntegrationTestUtils.CreateTestXmrWalletWithPasswordAsync(primaryAddress, privateViewKey, "pass123",
            "wallet_password");
        await IntegrationTestUtils.CloseTestXmrWalletFilesViaRpc();
        await using var s = CreatePlaywrightTester();
        await s.StartAsync();
        await s.RegisterNewUser(true);
        await s.CreateNewStore();
        await s.Page.Locator("a.nav-link[href*='monerolike/XMR']").ClickAsync();
        await AssertWalletPersisted(s, primaryAddress, privateViewKey);

        var walletRpcIsAvailable = await s.Page
            .Locator("li.list-group-item:text('Wallet available: True')")
            .InnerTextAsync();

        Assert.Contains("Wallet available: True", walletRpcIsAvailable);
    }
}