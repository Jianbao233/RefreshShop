using System;
using System.Threading;
using System.Threading.Tasks;

namespace RefreshShop;

// Retain native local purchase, hooks, inventory events and restocking. Only the
// network representation changes for a locally refreshed ordinary inventory.
internal static class MerchantPurchaseBridge
{
    private sealed class Purchase
    {
        internal object Player, Model, Sync;
        internal string Kind;
        internal int Cost;
        internal bool Sent;
    }
    private static readonly AsyncLocal<Purchase> Current = new();

    internal static bool Handles(object synchronizer, object entry, out object inventory)
    {
        inventory = null;
        // On exit the inventory list may already be empty. Let the native
        // refusal run before attempting to look up a stale slot.
        var manager = GameApi.RunManager;
        if ((bool)GameApi.Get(manager, "IsSingleplayerOrFakeMultiplayer") || MerchantVoteGuard.IsLeaving(manager)) return false;
        inventory = GameApi.Call(synchronizer, "GetInventoryFor", GameApi.Get(entry, "Player"));
        return GameApi.IsLocal(GameApi.Player(inventory)) && ShopRefreshService.HasRefreshed(inventory)
            && entry.GetType().Name is "MerchantCardEntry" or "MerchantRelicEntry" or "MerchantPotionEntry";
    }

    internal static async Task<bool> PurchaseAsync(object inventory, object entry)
    {
        if (ShopRefreshService.IsBusy(inventory) || !ShopRefreshService.IsAvailable(inventory)
            || !GameApi.CanUseMerchantResults) return false;
        if (!(bool)GameApi.Call(inventory, "TryBeginPurchase")) return false;
        var previous = Current.Value;
        bool started = false;
        try
        {
            var player = GameApi.Player(inventory);
            if (!GameApi.IsLocal(player)) throw new InvalidOperationException("Non-local purchase.");
            var net = GameApi.Get(GameApi.RunManager, "NetService");
            if (!(bool)GameApi.Get(net, "IsConnected")) return false;
            // Let the original method raise its normal failure events (out of stock,
            // insufficient gold or full potion slots) without sending any result.
            if (!(bool)GameApi.Get(entry, "IsStocked") || !(bool)GameApi.Get(entry, "EnoughGold"))
                return await (Task<bool>)GameApi.Call(entry, "OnTryPurchaseUnsynchronized", inventory, false);
            using var vote = await MerchantVoteGuard.AcquireAsync(net);
            if (vote == null || !GameApi.IsLocal(player)) return false;
            var kind = entry.GetType().Name.Replace("Merchant", "").Replace("Entry", "");
            var model = kind == "Card" ? GameApi.Get(GameApi.Get(entry, "CreationResult"), "Card") : GameApi.Get(entry, "Model");
            var purchase = new Purchase { Player = player, Model = model, Kind = kind,
                Cost = (int)GameApi.Get(entry, "Cost"), Sync = GameApi.Get(GameApi.RunManager, "RewardSynchronizer") };
            // Resolve all required methods before the native operation can change state.
            GameApi.Method(purchase.Sync.GetType(), "SyncLocalGoldLost", typeof(int));
            GameApi.Method(purchase.Sync.GetType(), "SyncLocalObtained" + kind, GameApi.Type("Models." + kind + "Model"));
            Current.Value = purchase;
            started = true;
            bool success = await (Task<bool>)GameApi.Call(entry, "OnTryPurchaseUnsynchronized", inventory, false);
            if (success && !purchase.Sent) Send(purchase);
            return success;
        }
        catch (Exception ex) when (!started)
        {
            RefreshShopLog.Error("Purchase cancelled before applying results. " + ex);
            return false;
        }
        catch (Exception ex)
        {
            // Native hooks may already have changed state, or a send may have reached peers.
            // Do not retry or claim an atomic rollback after an ambiguous purchase.
            ShopRefreshService.Block(inventory, ex);
            RefreshShopLog.Error("Purchase interrupted; further refreshed-item purchases and refreshes are blocked. " + ex.GetBaseException().Message + "\n" + ex);
            throw;
        }
        finally
        {
            Current.Value = previous;
            GameApi.Call(inventory, "EndPurchase");
        }
    }

    // A relic can ask for synchronized player choices in AfterObtained. Publish
    // its pre-obtain state before starting that operation, just as the older game did.
    internal static void BeforeRelicObtained(object relic, object player)
    {
        var purchase = Current.Value;
        if (purchase != null && purchase.Kind == "Relic" && !purchase.Sent
            && ReferenceEquals(purchase.Model, relic) && ReferenceEquals(purchase.Player, player)) Send(purchase);
    }

    private static void Send(Purchase purchase)
    {
        if (!(bool)GameApi.Get(GameApi.Get(GameApi.RunManager, "NetService"), "IsConnected"))
            throw new InvalidOperationException("Connection lost during purchase.");
        purchase.Sent = true;
        if (purchase.Cost > 0) GameApi.Call(purchase.Sync, "SyncLocalGoldLost", purchase.Cost);
        GameApi.Call(purchase.Sync, "SyncLocalObtained" + purchase.Kind, purchase.Model);
    }
}
