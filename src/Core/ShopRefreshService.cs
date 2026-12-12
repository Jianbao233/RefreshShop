using System;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

namespace RefreshShop;

internal static class ShopRefreshService
{
    private sealed class State { public object Rng; public bool Busy; public bool SyncUncertain; public bool Refreshed; public string Failure; }
    private static readonly ConditionalWeakTable<object, State> States = new();
    internal static bool IsBusy(object inventory) => States.GetOrCreateValue(inventory).Busy;
    internal static bool IsAvailable(object inventory) => !States.GetOrCreateValue(inventory).SyncUncertain;
    internal static string LastFailure(object inventory) => States.GetOrCreateValue(inventory).Failure;
    internal static bool HasRefreshed(object inventory) => States.GetOrCreateValue(inventory).Refreshed;
    internal static void Block(object inventory, Exception error)
    {
        var state = States.GetOrCreateValue(inventory);
        state.SyncUncertain = true;
        state.Failure = "purchase/sync: " + error.GetBaseException().Message;
    }

    // Local inventory only. Native RewardSynchronizer sends GoldLostMessage;
    // Newer games use MerchantPurchaseBridge for purchases after a local refresh.
    internal static async Task<bool> RefreshAsync(object inventory)
    {
        var state = States.GetOrCreateValue(inventory);
        if (state.Busy || state.SyncUncertain) return false;
        state.Busy = true;
        state.Failure = null;
        var stage = "preflight";
        RefreshPlan plan = null;
        object player = null, history = null;
        int goldBefore = 0, spentBefore = 0;
        bool paymentStarted = false, committed = false, purchaseLock = false;
        IDisposable vote = null;
        try
        {
            player = GameApi.Player(inventory);
            if (!GameApi.IsLocal(player)) throw new InvalidOperationException("Only the local player's inventory can be refreshed.");
            if (GameApi.UsesMerchantPurchaseSync && (bool)GameApi.Get(inventory, "IsBlitzShop")) return false;
            if (!GameApi.CanUseMerchantResults || MerchantVoteGuard.IsLeaving(GameApi.RunManager)) return false;
            if (GameApi.UsesMerchantPurchaseSync)
            {
                purchaseLock = (bool)GameApi.Call(inventory, "TryBeginPurchase");
                if (!purchaseLock) return false;
            }
            RefreshCounter.Bind(inventory);
            if (!RefreshCounter.CanRefresh()) return false;
            var cost = RefreshShopConfig.Cost;
            if (GameApi.Gold(player) < cost) return false;
            var manager = GameApi.RunManager;
            var net = GameApi.Get(manager, "NetService");
            if (!(bool)GameApi.Get(net, "IsConnected")) throw new InvalidOperationException("Not connected to the run.");
            stage = "vote";
            vote = await MerchantVoteGuard.AcquireAsync(net);
            if (vote == null || !GameApi.IsLocal(player)) return false;
            RefreshCounter.Bind(inventory);
            goldBefore = GameApi.Gold(player);
            if (!RefreshCounter.CanRefresh() || RefreshShopConfig.Cost != cost || goldBefore < cost) return false;
            stage = "preflight";
            var sync = GameApi.Get(manager, "RewardSynchronizer") ?? throw new InvalidOperationException("Reward synchronizer unavailable.");
            var syncGold = GameApi.Method(sync.GetType(), "SyncLocalGoldLost", typeof(int));
            var goldLoss = GameApi.Type("Entities.Gold.GoldLossType");
            var loseGold = GameApi.Method(GameApi.Type("Commands.PlayerCmd"), "LoseGold", typeof(decimal), player.GetType(), goldLoss);
            var run = GameApi.Get(player, "RunState");
            var currentHistory = GameApi.Get(run, "CurrentMapPointHistoryEntry");
            history = currentHistory == null ? null : GameApi.Call(currentHistory, "GetEntry", GameApi.Get(player, "NetId"));
            if (history != null) spentBefore = (int)GameApi.Get(history, "GoldSpent");
            state.Rng ??= GameApi.Call(GameApi.Get(player, "PlayerRng"), "ToSerializable");
            stage = "generation";
            plan = RefreshPlan.Prepare(inventory, RefreshShopConfig.RefillsPurchased, state.Rng);
            plan.Apply();
            if (cost > 0)
            {
                paymentStarted = true;
                stage = "payment";
                await (Task)loseGold.Invoke(null, new object[] { (decimal)cost, player, Enum.Parse(goldLoss, "Spent") });
                if (GameApi.Gold(player) != goldBefore - cost) throw new InvalidOperationException("Refresh payment did not complete.");
            }
            // A send can reach peers before throwing. Never refund/retry an ambiguous send.
            plan.Commit();
            committed = true;
            state.Refreshed = true;
            state.Rng = plan.NextRng;
            RefreshCounter.ConsumeOne();
            if (cost > 0)
            {
                try { syncGold.Invoke(sync, new object[] { cost }); }
                catch (Exception ex)
                {
                    state.SyncUncertain = true;
                    RefreshShopLog.Error("Gold synchronization failed; further refreshes are blocked for this inventory. " + ex.GetBaseException().Message);
                }
            }
            RefreshShopLog.Info($"Refresh committed: slots={plan.Changes.Count}, cost={cost}, nativeSync={!state.SyncUncertain}.");
            return true;
        }
        catch (Exception ex)
        {
            if (!committed)
            {
                plan?.Rollback();
                if (paymentStarted)
                {
                    GameApi.Set(player, "Gold", goldBefore);
                    if (history != null) GameApi.Set(history, "GoldSpent", spentBefore);
                }
            }
            if (ex.Data["RefreshShopStage"] is string category) stage += "/" + category;
            state.Failure = stage + ": " + ex.GetBaseException().Message;
            RefreshShopLog.Error("Refresh cancelled: " + ex.GetBaseException().Message + "\nStage=" + stage + "\n" + ex);
            return false;
        }
        finally
        {
            try { vote?.Dispose(); }
            finally
            {
                state.Busy = false;
                if (purchaseLock) GameApi.Call(inventory, "EndPurchase");
            }
        }
    }
}
