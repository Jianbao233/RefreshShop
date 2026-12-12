using System;
using System.Collections.Generic;
using System.Linq;

namespace RefreshShop;

// Isolate optional content per pool and per model. Missing game API members
// on native types still reach RefreshPlan so it can roll the operation back.
internal static class RelicCandidates
{
    internal readonly record struct Candidate(object Model, string Id, object Rarity);
    private static readonly Type Db = GameApi.Type("Models.ModelDb");

    private static bool IsMod(object value) => value.GetType().Assembly != Db.Assembly;

    private static void Warn(object source, string operation, Exception error)
    {
        var type = source as Type ?? source.GetType();
        RefreshShopLog.Warn($"Skipped {type.Assembly.GetName().Name}/{type.FullName} during {operation}. {error.GetBaseException()}");
    }

    private static object[] ReadPools(string name)
    {
        // The registries are lazy. A mod character's RelicPool getter can fail
        // before we even have an individual pool to inspect.
        var property = GameApi.Property(Db, name);
        try { return GameApi.Items(property.GetValue(null)); }
        catch (Exception ex)
        {
            Warn(Db, name, ex);
            return null;
        }
    }

    private static IEnumerable<object> Pools(object player, bool includeMods)
    {
        var sharedType = GameApi.Type("Models.RelicPools.SharedRelicPool");
        var shared = Db.GetMethod("RelicPool").MakeGenericMethod(sharedType).Invoke(null, null);
        var includeOthers = RefreshShopConfig.OtherCharacterRelics;
        var characters = includeMods || includeOthers
            ? ReadPools("CharacterRelicPools")?.ToHashSet() : null;
        if (includeOthers && characters != null)
        {
            foreach (var character in characters) yield return character;
        }
        else
        {
            var character = GameApi.Get(player, "Character");
            object own = null;
            try { own = GameApi.Get(character, "RelicPool"); }
            catch (Exception ex) when (IsMod(character)) { Warn(character, "RelicPool", ex); }
            if (own != null) yield return own;
        }
        yield return shared;
        // If the character registry failed, we cannot tell which extra pools
        // are shared. Keep the local and native shared pools only.
        if (!includeMods || characters == null) yield break;

        // Additional independent pools are shared. Do not treat a mod character's
        // own pool as shared, or expose native event/ancient pools.
        foreach (var pool in ReadPools("AllRelicPools") ?? Array.Empty<object>())
            if (pool != null && IsMod(pool) && !characters.Contains(pool)) yield return pool;
    }

    internal static List<Candidate> Collect(object player, object run)
    {
        var includeMods = RefreshShopConfig.ModRelics;
        var unlocks = GameApi.Get(player, "UnlockState");
        var seen = new HashSet<string>();
        var result = new List<Candidate>();
        foreach (var pool in Pools(player, includeMods).Distinct())
        {
            if (pool == null || (!includeMods && IsMod(pool))) continue;
            object[] models;
            try
            {
                // Force deferred iterators here so one pool cannot stop its neighbours.
                models = GameApi.Items(GameApi.Call(pool, "GetUnlockedRelics", unlocks));
            }
            // A native pool can itself contain a stale ModHelper registration.
            // GetUnlockedRelics resolves those IDs before we have a model to check.
            catch (Exception ex) when (IsMod(pool) ||
                ex.GetBaseException().GetType().FullName == "MegaCrit.Sts2.Core.Models.Exceptions.ModelNotFoundException")
            {
                Warn(pool, "GetUnlockedRelics", ex);
                continue;
            }

            foreach (var model in models)
            {
                // Some content frameworks inject their models into native pools.
                if (model == null || (!includeMods && IsMod(model))) continue;
                try
                {
                    var id = GameApi.Id(model);
                    if (seen.Contains(id) || !(bool)GameApi.Get(model, "IsAllowedInShops")
                        || !(bool)GameApi.Call(model, "IsAllowed", run) || BlacklistBridge.IsBanned("Relic", model))
                        continue;
                    var rarity = GameApi.Get(model, "Rarity");
                    seen.Add(id);
                    result.Add(new Candidate(model, id, rarity));
                }
                catch (Exception ex) when (IsMod(model))
                {
                    Warn(model, "shop eligibility", ex);
                }
            }
        }
        return result;
    }

    internal static bool IsShopRelic(object model)
    {
        if (model == null) return false;
        try { return GameApi.Get(model, "Rarity").ToString() == "Shop"; }
        catch (Exception ex) when (IsMod(model))
        {
            Warn(model, "existing slot rarity", ex);
            return false;
        }
    }

    internal static bool TryPopulate(object entry, object model)
    {
        var oldModel = GameApi.Get(entry, "Model");
        var oldCost = GameApi.Read(entry, "_cost");
        try
        {
            GameApi.Set(entry, "Model", GameApi.Call(model, "ToMutable"));
            GameApi.Call(entry, "CalcCost");
            return true;
        }
        catch (Exception ex) when (IsMod(model))
        {
            GameApi.Set(entry, "Model", oldModel);
            GameApi.Write(entry, "_cost", oldCost);
            Warn(model, "relic creation or pricing", ex);
            return false;
        }
    }
}
