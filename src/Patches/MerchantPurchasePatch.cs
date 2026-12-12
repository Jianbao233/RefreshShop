using System.Reflection;
using System.Threading.Tasks;
using HarmonyLib;

namespace RefreshShop.Patches;

[HarmonyPatch]
internal static class MerchantPurchasePatch
{
    static bool Prepare() => GameApi.UsesMerchantPurchaseSync;
    static MethodBase TargetMethod() => GameApi.Method(GameApi.Type("Multiplayer.Game.MerchantSynchronizer"),
        "PurchaseLocalEntry", GameApi.Type("Entities.Merchant.MerchantEntry"));
    static bool Prefix(object __instance, object __0, ref Task<bool> __result)
    {
        if (!MerchantPurchaseBridge.Handles(__instance, __0, out var inventory)) return true;
        __result = MerchantPurchaseBridge.PurchaseAsync(inventory, __0);
        return false;
    }
}

[HarmonyPatch]
internal static class MerchantRelicObtainPatch
{
    static bool Prepare() => GameApi.UsesMerchantPurchaseSync;
    static MethodBase TargetMethod() => GameApi.Method(GameApi.Type("Commands.RelicCmd"), "Obtain",
        GameApi.Type("Models.RelicModel"), GameApi.Type("Entities.Players.Player"), typeof(int));
    static void Prefix(object __0, object __1) => MerchantPurchaseBridge.BeforeRelicObtained(__0, __1);
}
