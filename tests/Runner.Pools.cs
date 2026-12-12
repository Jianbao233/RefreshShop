using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Relics;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Models.RelicPools;
using MegaCrit.Sts2.Core.Models.PotionPools;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Unlocks;
using RefreshShop;

public partial class Runner
{
    private void Pools()
    {
        foreach (var character in ModelDb.AllCharacters.Where(c => c is not Deprived))
        foreach (var unlocks in new[] { UnlockState.none, UnlockState.all })
        {
            var player = Player.CreateForNewRun(character, unlocks, 11);
            var run = RunState.CreateForTest(new[] { player }, seed: "POOLTEST");
            var inv = MerchantInventory.CreateForNormalMerchant(player);
            var rng = player.PlayerRng.ToSerializable();
            var relics = character.RelicPool.GetUnlockedRelics(unlocks).Concat(ModelDb.RelicPool<SharedRelicPool>().GetUnlockedRelics(unlocks)).Select(r => r.Id).ToHashSet();
            var potions = character.PotionPool.GetUnlockedPotions(unlocks).Concat(ModelDb.PotionPool<SharedPotionPool>().GetUnlockedPotions(unlocks)).Select(p => p.Id).ToHashSet();
            for (int i = 0; i < 5; i++)
            {
                var before = Rng(player);
                var plan = RefreshPlan.Prepare(inv, true, rng);
                plan.Apply(); plan.Commit(); rng = (MegaCrit.Sts2.Core.Saves.SerializablePlayerRngSet)plan.NextRng;
                Check(inv.RelicEntries.All(e => relics.Contains(e.Model.Id) && e.Model.IsAllowed(run)), "character/unlock/run relic constraints");
                Check(inv.PotionEntries.All(e => potions.Contains(e.Model.Id)), "character/unlock potion constraints");
                Check(Rng(player) == before, "all roles retain original RNGs");
            }
        }
        _passed.Add("all playable characters with none/all unlocks: " + ModelDb.AllCharacters.Count(c => c is not Deprived) * 10 + " native refreshes");
        RegisteredModRelicPool();

        var p = Player.CreateForNewRun<Ironclad>(UnlockState.all, 11);
        var state = RunState.CreateForTest(new[] { p }, seed: "BANREFRESH");
        var inventory = MerchantInventory.CreateForNormalMerchant(p);
        var items = Items(inventory); var rngBefore = Rng(p);
        MerchantBlacklist.Core.BlacklistStore.BlockPotions = true;
        try
        {
            var before = inventory.PotionEntries.Select(e => e.Model).ToArray();
            var plan = RefreshPlan.Prepare(inventory, true, p.PlayerRng.ToSerializable());
            Check(plan.Changes.Count > 0 && !plan.Changes.Any(c => inventory.PotionEntries.Any(e => ReferenceEquals(c.Entry, e))),
                "empty potion pool leaves its slots alone and permits other items to refresh");
            plan.Apply(); plan.Commit();
            Check(inventory.PotionEntries.Select(e => e.Model).SequenceEqual(before) && Rng(p) == rngBefore,
                "empty potion pool preserves existing potions and vanilla RNG");
        }
        finally { MerchantBlacklist.Core.BlacklistStore.BlockPotions = false; }
        _passed.Add("empty potion pool preserves affected slots and permits the remaining refresh");
        ExhaustedCardType(inventory, p);
    }

    private void ExhaustedCardType(MerchantInventory inventory, Player player)
    {
        var slot = inventory.CharacterCardEntries[0];
        var type = GameApi.Read(slot, "_cardType");
        var pool = GameApi.Items(GameApi.Read(slot, "_cardPool")).Cast<CardModel>().ToArray();
        var blocked = pool.Where(card => card.Type.Equals(type)).Select(card => card.Id.Entry).ToHashSet();
        Check(blocked.Count > 0 && pool.Any(card => !blocked.Contains(card.Id.Entry)), "fixture exhausts only the required card type");
        MerchantBlacklist.Core.BlacklistStore.BlockedCards = blocked;
        try
        {
            GameApi.Set(slot, "CreationResult", null);
            var cost = GameApi.Read(slot, "_cost");
            var before = Rng(player);
            var plan = RefreshPlan.Prepare(inventory, true, player.PlayerRng.ToSerializable());
            Check(plan.Changes.All(change => change.Entry != slot) && plan.Changes.Any(change => change.Entry is MerchantCardEntry),
                "an exhausted card type skips that slot and still refreshes other cards");
            plan.Apply(); plan.Commit();
            Check(!slot.IsStocked && Equals(GameApi.Read(slot, "_cost"), cost) && Rng(player) == before,
                "an exhausted refill stays empty without changing its price or the game's RNG");
        }
        finally { MerchantBlacklist.Core.BlacklistStore.BlockedCards.Clear(); }
        _passed.Add("empty card type preserves a purchased slot during refill");

        var harmony = new HarmonyLib.Harmony("RefreshShop.Tests.CardFactoryError");
        var calcCost = typeof(MerchantCardEntry).GetMethod(nameof(MerchantCardEntry.CalcCost));
        var inventoryBeforeFailure = Items(inventory);
        var rngBeforeFailure = Rng(player);
        harmony.Patch(calcCost, prefix: new HarmonyLib.HarmonyMethod(typeof(Runner), nameof(FailCardPricing)));
        try
        {
            var unexpected = RefreshPlan.Prepare(inventory, true, player.PlayerRng.ToSerializable());
            unexpected.Rollback();
            throw new Exception("unrelated card errors must cancel the refresh");
        }
        catch (Exception error) when (error.GetBaseException() is NullReferenceException)
        {
            Check(Equals(error.Data["RefreshShopStage"], "cards") && Items(inventory) == inventoryBeforeFailure
                && Rng(player) == rngBeforeFailure, "unrelated card error cancels the refresh without modifying stock");
        }
        finally { harmony.UnpatchAll(harmony.Id); }
    }

    private static void FailCardPricing() => throw new NullReferenceException("Injected card pricing failure");

    private void RegisteredModRelicPool()
    {
        foreach (var type in new[] { typeof(SharedFixtureRelicPool), typeof(ForeignFixtureRelicPool),
            typeof(EligibleShopRelic), typeof(InjectedShopRelic), typeof(LockedShopRelic),
            typeof(DisallowedShopRelic), typeof(ForeignShopRelic) })
            ModelDb.Inject(type);

        var player = Player.CreateForNewRun<Ironclad>(UnlockState.all, 11);
        var run = RunState.CreateForTest(new[] { player }, seed: "MODSHOP");
        var inventory = MerchantInventory.CreateForNormalMerchant(player);
        var rng = player.PlayerRng.ToSerializable();
        var rngBefore = Rng(player);
        var vanillaShopIds = ModelDb.RelicPool<SharedRelicPool>().AllRelics.Concat(ModelDb.CharacterRelicPools.SelectMany(pool => pool.AllRelics))
            .Where(relic => relic.Rarity == RelicRarity.Shop).Select(relic => relic.Id.Entry).ToHashSet();
        var h = new HarmonyLib.Harmony("RefreshShop.Tests.RegisteredPools");
        var all = typeof(ModelDb).GetProperty(nameof(ModelDb.AllRelicPools)).GetMethod;
        var characters = typeof(ModelDb).GetProperty(nameof(ModelDb.CharacterRelicPools)).GetMethod;
        var shared = typeof(SharedRelicPool).GetMethod(nameof(SharedRelicPool.GetUnlockedRelics));
        try
        {
            Check(RefreshShopConfig.ModRelics, "third-party relics are enabled by default");
            h.Patch(all, postfix: new HarmonyLib.HarmonyMethod(typeof(Runner), nameof(AddSharedFixturePool)));
            h.Patch(characters, postfix: new HarmonyLib.HarmonyMethod(typeof(Runner), nameof(AddForeignFixturePool)));
            MerchantBlacklist.Core.BlacklistStore.BlockedRelics = vanillaShopIds;
            var plan = RefreshPlan.Prepare(inventory, true, rng);
            plan.Apply(); plan.Commit();
            Check(inventory.RelicEntries[2].Model is EligibleShopRelic, "registered shared Mod relic reaches the Shop slot");
            Check(Rng(player) == rngBefore, "custom relic refresh retains vanilla RNGs");

            vanillaShopIds.Add(ModelDb.Relic<EligibleShopRelic>().Id.Entry);
            var shopEntry = inventory.RelicEntries[2];
            var before = shopEntry.Model;
            var withoutCandidate = RefreshPlan.Prepare(inventory, true, rng);
            Check(withoutCandidate.Changes.Count > 0 && withoutCandidate.Changes.All(c => c.Entry != shopEntry),
                "an empty Shop candidate pool does not cancel other slots or admit ineligible relics");
            withoutCandidate.Apply(); withoutCandidate.Commit();
            Check(ReferenceEquals(shopEntry.Model, before), "a relic slot with no legal replacement is left as it was");

            RefreshShopConfig.SetOtherCharacterRelicsFromRitsuLib(true);
            var crossCharacter = RefreshPlan.Prepare(inventory, true, rng);
            crossCharacter.Apply(); crossCharacter.Commit();
            Check(shopEntry.Model is ForeignShopRelic, "enabled setting admits another character's unlocked Shop relic");
            Check(Rng(player) == rngBefore, "cross-character option retains vanilla RNG");
            RefreshShopConfig.SetOtherCharacterRelicsFromRitsuLib(false);
            var disabledAgain = RefreshPlan.Prepare(inventory, true, rng);
            Check(disabledAgain.Changes.All(c => c.Entry != shopEntry), "disabling option stops selecting from foreign character pool");
            disabledAgain.Rollback();

            // The only eligible Shop candidate now comes from a mod injecting a
            // model into the native shared pool, rather than adding its own pool.
            h.Patch(shared, postfix: new HarmonyLib.HarmonyMethod(typeof(Runner), nameof(InjectIntoNativePool)));
            RefreshShopConfig.SetModRelicsFromRitsuLib(false);
            RefreshShopConfig.SetOtherCharacterRelicsFromRitsuLib(true);
            SharedFixtureRelicPool.FailEnumeration = true;
            EligibleShopRelic.FailOnce = RelicFault.Filter;
            var disabledMods = RefreshPlan.Prepare(inventory, true, rng);
            Check(disabledMods.Changes.All(c => c.Entry != shopEntry) && disabledMods.Changes.Any(c => c.Entry is MerchantRelicEntry),
                "disabling mod relics excludes injected and foreign mod models, retaining native slots");
            Check(SharedFixtureRelicPool.FailEnumeration && EligibleShopRelic.FailOnce == RelicFault.Filter,
                "disabled mod content does not invoke third-party unlock or eligibility hooks");
            disabledMods.Rollback();

            RefreshShopConfig.SetOtherCharacterRelicsFromRitsuLib(false);
            RefreshShopConfig.SetModRelicsFromRitsuLib(true);
            EligibleShopRelic.FailOnce = RelicFault.None;
            var brokenPool = RefreshPlan.Prepare(inventory, true, rng);
            Check(!SharedFixtureRelicPool.FailEnumeration && brokenPool.Changes.Any(c => c.Entry == shopEntry && c.After is InjectedShopRelic),
                "a throwing pool iterator does not prevent a different pool from supplying a mod relic");
            brokenPool.Rollback();

            foreach (var fault in new[] { RelicFault.Filter, RelicFault.Rarity, RelicFault.Clone, RelicFault.Price })
            {
                EligibleShopRelic.FailOnce = fault;
                var originalModel = shopEntry.Model;
                var originalCost = shopEntry.Cost;
                var isolated = RefreshPlan.Prepare(inventory, true, rng);
                Check(EligibleShopRelic.FailOnce == RelicFault.None && isolated.Changes.All(c => c.Entry != shopEntry)
                    && isolated.Changes.Any(c => c.Entry is MerchantCardEntry) && isolated.Changes.Any(c => c.Entry is MerchantPotionEntry),
                    $"bad third-party {fault} skips exhausted relic slot while other goods refresh");
                isolated.Apply();
                Check(ReferenceEquals(shopEntry.Model, originalModel) && shopEntry.Cost == originalCost && Rng(player) == rngBefore,
                    $"third-party {fault} preserves previous relic, price and vanilla RNG");
                isolated.Rollback();
            }

            vanillaShopIds.Remove(ModelDb.Relic<EligibleShopRelic>().Id.Entry);
            EligibleShopRelic.FailOnce = RelicFault.Price;
            var retry = RefreshPlan.Prepare(inventory, true, rng);
            Check(EligibleShopRelic.FailOnce == RelicFault.None && retry.Changes.Any(c => c.Entry == shopEntry && c.After is EligibleShopRelic),
                "a failed mod price rolls another eligible candidate of the same rarity");
            retry.Rollback();

            _missingModRegistration = true;
            var missingId = RefreshPlan.Prepare(inventory, true, rng);
            Check(!_missingModRegistration && missingId.Changes.Any(c => c.Entry == shopEntry && c.After.GetType() == typeof(EligibleShopRelic)),
                "a stale mod ID in the native pool does not invalidate unrelated pools");
            missingId.Rollback();

            _brokenCharacterPools = true;
            var missingRegistry = RefreshPlan.Prepare(inventory, true, rng);
            Check(!_brokenCharacterPools && missingRegistry.Changes.Any(c => c.Entry == shopEntry && c.After is InjectedShopRelic)
                && missingRegistry.Changes.Any(c => c.Entry is MerchantCardEntry),
                "a broken character pool registry keeps the known shared pool usable");
            missingRegistry.Rollback();
        }
        finally
        {
            h.UnpatchAll(h.Id);
            MerchantBlacklist.Core.BlacklistStore.BlockedRelics = new();
            EligibleShopRelic.FailOnce = RelicFault.None;
            SharedFixtureRelicPool.FailEnumeration = false;
            _missingModRegistration = false;
            _brokenCharacterPools = false;
            RefreshShopConfig.SetOtherCharacterRelicsFromRitsuLib(false);
            RefreshShopConfig.SetModRelicsFromRitsuLib(true);
        }
        _passed.Add("registered shared Mod relics retain unlock/shop/character/blacklist restrictions");
        _passed.Add("independent mod relic filtering, pool isolation, failed eligibility/rarity/clone/price and same-rarity retry");
    }

    private static void AddSharedFixturePool(ref IEnumerable<RelicPoolModel> __result) =>
        __result = __result.Append(ModelDb.RelicPool<SharedFixtureRelicPool>());

    private static bool _brokenCharacterPools;
    private static void AddForeignFixturePool(ref IEnumerable<RelicPoolModel> __result)
    {
        if (_brokenCharacterPools)
        {
            _brokenCharacterPools = false;
            throw new InvalidOperationException("Injected character relic pool registration failure");
        }
        __result = __result.Append(ModelDb.RelicPool<ForeignFixtureRelicPool>());
    }

    private static bool _missingModRegistration;
    private static void InjectIntoNativePool(ref IEnumerable<RelicModel> __result)
    {
        var stale = _missingModRegistration;
        _missingModRegistration = false;
        __result = __result.Append(stale
            ? ModelDb.GetById<RelicModel>(new ModelId("RELIC", "REFRESHSHOP_MISSING_MOD_RELIC"))
            : ModelDb.Relic<InjectedShopRelic>());
    }
}

public sealed class SharedFixtureRelicPool : RelicPoolModel
{
    internal static bool FailEnumeration;
    public override string EnergyColorName => "colorless";
    protected override IEnumerable<RelicModel> GenerateAllRelics() =>
        new RelicModel[] { ModelDb.Relic<EligibleShopRelic>(), ModelDb.Relic<LockedShopRelic>(), ModelDb.Relic<DisallowedShopRelic>() };
    public override IEnumerable<RelicModel> GetUnlockedRelics(UnlockState unlockState)
    {
        if (FailEnumeration)
        {
            FailEnumeration = false;
            throw new InvalidOperationException("Injected deferred mod pool failure");
        }
        foreach (var relic in AllRelics)
            if (relic is not LockedShopRelic) yield return relic;
    }
}

public sealed class ForeignFixtureRelicPool : RelicPoolModel
{
    public override string EnergyColorName => "colorless";
    protected override IEnumerable<RelicModel> GenerateAllRelics() => new[] { ModelDb.Relic<ForeignShopRelic>() };
}

internal enum RelicFault { None, Filter, Rarity, Clone, Price }
public class EligibleShopRelic : RelicModel
{
    internal static RelicFault FailOnce;
    private static void FailIfRequested(RelicFault fault)
    {
        if (FailOnce != fault) return;
        FailOnce = RelicFault.None;
        throw new InvalidOperationException($"Injected mod relic {fault} failure");
    }
    public override bool IsAllowedInShops { get { FailIfRequested(RelicFault.Filter); return true; } }
    public override RelicRarity Rarity { get { FailIfRequested(RelicFault.Rarity); return RelicRarity.Shop; } }
    public override int MerchantCost { get { FailIfRequested(RelicFault.Price); return base.MerchantCost; } }
    protected override void DeepCloneFields() { FailIfRequested(RelicFault.Clone); base.DeepCloneFields(); }
}
public sealed class InjectedShopRelic : EligibleShopRelic { }
public sealed class LockedShopRelic : RelicModel { public override RelicRarity Rarity => RelicRarity.Shop; }
public sealed class ForeignShopRelic : RelicModel { public override RelicRarity Rarity => RelicRarity.Shop; }
public sealed class DisallowedShopRelic : RelicModel
{
    public override RelicRarity Rarity => RelicRarity.Shop;
    public override bool IsAllowedInShops => false;
}

// Optional external API fixture; no real player blacklist is read or changed.
namespace MerchantBlacklist.Core
{
    public static class BlacklistStore
    {
        public static bool BlockPotions;
        public static HashSet<string> BlockedCards = new();
        public static HashSet<string> BlockedRelics = new();
        public static bool IsRelicBanned(string id) => BlockedRelics.Contains(id);
        public static bool IsPotionBanned(string id) => BlockPotions;
        public static bool IsCardBanned(string id) => BlockedCards.Contains(id);
    }
}
