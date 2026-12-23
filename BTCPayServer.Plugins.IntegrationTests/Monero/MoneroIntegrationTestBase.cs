using System.Diagnostics;

using BTCPayServer.Tests;

using Microsoft.Playwright;

using Monero.Common;
using Monero.Daemon;
using Monero.Wallet;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Monero;

public abstract class MoneroIntegrationTestBase : UnitTestBase, IAsyncLifetime
{
    protected MoneroIntegrationTestBase(ITestOutputHelper helper) : base(helper)
    {
        SetDefaultEnv("BTCPAY_XMR_DAEMON_URI", "http://127.0.0.1:18081");
        SetDefaultEnv("BTCPAY_XMR_WALLET_DAEMON_URI", "http://127.0.0.1:18082");
        SetDefaultEnv("BTCPAY_XMR_LWS_URI", "http://127.0.0.1:8443");
        SetDefaultEnv("BTCPAY_XMR_LWS_ADMIN_URI", "http://127.0.0.1:8444");
        SetDefaultEnv("BTCPAY_XMR_LWS_ZMQ_URI", "tcp://127.0.0.1:5556");
        SetDefaultEnv("BTCPAY_XMR_WALLET_DAEMON_WALLETDIR", "/wallet");
        SetDefaultEnv("BTCPAY_NODEFAULTCHAIN", "true");
        SetDefaultEnv("PLAYWRIGHT_HEADLESS", "false");
        SetDefaultEnv("TESTS_PORT", "14142");
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => IntegrationTestUtils.CleanUpAsync();

    public static MoneroDaemonRpc GetDaemonRpc()
    {
        return new MoneroDaemonRpc(new MoneroRpcConnection(
            new Uri(Environment.GetEnvironmentVariable("BTCPAY_XMR_DAEMON_URI") ?? "http://127.0.0.1:18081"), "", ""));
    }

    public static MoneroWalletRpc GetCashCowWalletRpc()
    {
        return new MoneroWalletRpc(new MoneroRpcConnection(
            new Uri(Environment.GetEnvironmentVariable("BTCPAY_XMR_CASHCOW_WALLET_DAEMON_URI") ??
                    "http://127.0.0.1:18092"), "", ""));
    }

    private static void SetDefaultEnv(string key, string defaultValue)
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
        {
            Environment.SetEnvironmentVariable(key, defaultValue);
        }
    }

    protected static async Task AssertPartialPaymentState(IPage page, string invoiceId)
    {
        await page.Locator("a.nav-link[href*='invoices']").ClickAsync();
        await ExpectBadgeWithReload(page, invoiceId, "New (paid partial)");
        await page.Locator(".invoice-details-link").ClickAsync();
        await page.Locator("a.invoice-checkout-link").ClickAsync();
        await Assertions.Expect(page.Locator("#PaymentInfo"))
            .ToContainTextAsync("The invoice hasn't been paid in full.");
    }

    private static async Task ExpectBadgeWithReload(IPage page, string invoiceId, string text, int timeoutMs = 60_000)
    {
        var badge = page.Locator($"[data-invoice-state-badge='{invoiceId}']");
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (true)
        {
            try
            {
                await Assertions.Expect(badge)
                    .ToContainTextAsync(text, new LocatorAssertionsToContainTextOptions { Timeout = 2_000 });
                return;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await page.ReloadAsync();
            }
        }
    }
}

public abstract class MoneroRpcIntegrationTestBase : MoneroIntegrationTestBase
{
    protected MoneroRpcIntegrationTestBase(ITestOutputHelper helper) : base(helper)
    {
        Environment.SetEnvironmentVariable("BTCPAY_XMR_BACKEND", "monero-wallet-rpc");
    }
}

public abstract class MoneroLwsIntegrationTestBase : MoneroIntegrationTestBase
{
    protected MoneroLwsIntegrationTestBase(ITestOutputHelper helper) : base(helper)
    {
        Environment.SetEnvironmentVariable("BTCPAY_XMR_BACKEND", "monero-lws-server");
        LoadAdminKey();
    }

    private static void LoadAdminKey()
    {
        // Set in the compose `tests` service; host runs otherwise continue below
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BTCPAY_XMR_LWS_ADMIN_KEY")) ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("BTCPAY_XMR_LWS_ADMIN_KEY_FILE")))
        {
            return;
        }

        var path = Path.GetTempFileName();
        try
        {
            using var docker = Process.Start("docker",
                ["cp", "lws-init:/home/monero-lws/.bitmonero/admin.key", path]);
            docker.WaitForExit();
            if (docker.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    "Could not read the LWS admin key. Run `docker compose up dev` first.");
            }

            Environment.SetEnvironmentVariable("BTCPAY_XMR_LWS_ADMIN_KEY", File.ReadAllText(path).Trim());
        }
        finally
        {
            File.Delete(path);
        }
    }
}