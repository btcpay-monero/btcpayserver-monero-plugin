using Monero.Daemon;
using Monero.Wallet;
using Monero.Wallet.Common;

using Xunit;

namespace BTCPayServer.Plugins.IntegrationTests.Monero;

[CollectionDefinition("Mining")]
public class MoneroMiningCollection : ICollectionFixture<MiningFixture>;

public class MiningFixture : IAsyncLifetime
{
    private static readonly MoneroDaemonRpc DaemonRpc = MoneroIntegrationTestBase.GetDaemonRpc();
    private static readonly MoneroWalletRpc CashCowWallet = MoneroIntegrationTestBase.GetCashCowWalletRpc();

    public async ValueTask InitializeAsync()
    {
        MoneroWalletConfig config = new();
        config.SetSeed("tweezers unlikely mighty afloat tugs otter return boat ghetto dunes gauze gorilla whipped situated idled atom tweezers stick arbitrary segments abyss happens swagger timber otter");
        await CashCowWallet.CreateWallet(config);
        // The chain may already be mined (blockchain-cache/README.md), so let the wallet catch up before checking its height.
        await CashCowWallet.Sync(null, null);
        await MineAtLeastToHeight(71);

        List<MoneroAccount> moneroAccounts = await CashCowWallet.GetAccounts(true, false, null);
        foreach (MoneroAccount account in moneroAccounts)
        {
            TestContext.Current.SendDiagnosticMessage(
                $"Wallet's account with index {account.AccountIndex}: total balance {account.Balance}, unlocked balance {account.UnlockedBalance}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        await DaemonRpc.StopMining();
    }

    public static async Task MineToHeightOffset(ulong additionalBlocks)
    {
        var currentHeight = await DaemonRpc.GetHeight();
        await MineAtLeastToHeight(currentHeight + additionalBlocks);
    }

    private static async Task MineAtLeastToHeight(ulong targetHeight)
    {
        var currentHeight = await CashCowWallet.GetHeight();
        if (currentHeight >= targetHeight) { return; }

        var miningStatus = await DaemonRpc.GetMiningStatus();
        if (miningStatus.IsActive != true)
        {
            await DaemonRpc.StartMining(
                "43KxnPoY6vDTpQwHAWb9rBPnJVdVbWYW4GS3NFFADBvv94481rbTGyyGivDaKfGXV6RP72QCJ1qJXF9ESt7jCyFaU9ExVfq",
                1,
                false,
                false
            );
            TestContext.Current.SendDiagnosticMessage("Mining started.");
        }

        ulong lastLoggedHeight = currentHeight;
        while (true)
        {
            var height = await DaemonRpc.GetHeight();
            if (height >= targetHeight)
            {
                break;
            }

            if (height != lastLoggedHeight)
            {
                lastLoggedHeight = height;
                TestContext.Current.SendDiagnosticMessage($"Current height: {height}/{targetHeight}");
            }

            await Task.Delay(1000);
        }

        TestContext.Current.SendDiagnosticMessage($"Mining to height {targetHeight} completed.");
    }
}