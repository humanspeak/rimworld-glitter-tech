using System;
using System.Collections.Generic;
using HarmonyLib;
using RimWorld;
using UnityEngine;
using Verse;

namespace GlitterTech17.Armor
{
    [StaticConstructorOnStartup]
    internal static class Bootstrap
    {
        static Bootstrap()
        {
            ArmorBills.Register(DefDatabase<RecipeDef>.AllDefsListForReading, name => DefDatabase<RecipeDef>.GetNamedSilentFail(name));
            new Harmony("local.glittertech17.armor.bills").PatchAll(typeof(ArmorBills).Assembly);
            Log.Message("[Glitter Tech] Best allowed armor material ready for " + ArmorBills.Families.Count / 3 + " bills.");
        }
    }

    internal static class ArmorBills
    {
        internal static readonly Dictionary<RecipeDef, RecipeDef[]> Families = new();
        internal static readonly HashSet<RecipeDef> Upgrades = new();
        [ThreadStatic] internal static bool BuildingMenu;

        internal static void Register(IEnumerable<RecipeDef> recipes, Func<string, RecipeDef> lookup)
        {
            const string prefix = "Make_GT_AlphaPoly_";
            foreach (var alpha in recipes)
            {
                if (!alpha.defName.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var suffix = alpha.defName.Substring(prefix.Length);
                var standard = lookup("Make_" + suffix);
                var beta = lookup("Make_GT_BetaPoly_" + suffix);
                if (standard == null || beta == null ||
                    standard.unfinishedThingDef != alpha.unfinishedThingDef ||
                    standard.unfinishedThingDef != beta.unfinishedThingDef) continue;
                var group = new[] { standard, alpha, beta };
                foreach (var recipe in group) Families[recipe] = group;
                Upgrades.Add(alpha);
                Upgrades.Add(beta);
            }
        }

        // Restrict filtering to construction of the Add Bill menu. Existing bills,
        // research, recipe counters, clipboard checks and work givers see all recipes.
        internal static List<FloatMenuOption> Menu(Func<List<FloatMenuOption>> make)
        {
            bool old = BuildingMenu;
            BuildingMenu = true;
            try { return make(); }
            finally { BuildingMenu = old; }
        }

        internal static bool Busy(Bill_Production bill)
        {
            if (bill is Bill_ProductionWithUft unfinished && unfinished.BoundUft != null) return true;
            var map = bill.billStack?.billGiver?.Map;
            if (map != null)
                foreach (var pawn in map.mapPawns.AllPawnsSpawned)
                {
                    if (pawn.CurJob?.bill == bill) return true;
                    var queue = pawn.jobs?.jobQueue;
                    if (queue != null)
                        for (int i = 0; i < queue.Count; i++)
                            if (queue[i].job?.bill == bill) return true;
                }
            return false;
        }

        internal sealed class Preferences { public int Mask = 7; }
        static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Bill, Preferences> settings = new();
        internal static Preferences For(Bill bill) => settings.GetOrCreateValue(bill);

        // Only commit the recipe after a full ingredient search succeeds.
        internal static bool Choose(Bill bill, RecipeDef[] group, Func<bool> search)
        {
            var before = bill.recipe;
            int allowed = For(bill).Mask;
            bool success = false;
            try
            {
                for (int i = 2; i >= 0; i--)
                {
                    if ((allowed & (1 << i)) == 0) continue;
                    bill.recipe = group[i];
                    if (search()) return success = true;
                }
                return false;
            }
            finally { if (!success) bill.recipe = before; }
        }
    }

    [HarmonyPatch(typeof(BillStack), nameof(BillStack.DoListing))]
    internal static class BillMenu
    {
        static void Prefix(ref Func<List<FloatMenuOption>> recipeOptionsMaker)
        {
            var original = recipeOptionsMaker;
            if (original != null) recipeOptionsMaker = () => ArmorBills.Menu(original);
        }
    }

    [HarmonyPatch(typeof(RecipeDef), nameof(RecipeDef.AvailableNow), MethodType.Getter)]
    internal static class MenuAvailability
    {
        static void Postfix(RecipeDef __instance, ref bool __result)
        {
            if (__result && ArmorBills.BuildingMenu && ArmorBills.Upgrades.Contains(__instance)) __result = false;
        }
    }

    [HarmonyPatch(typeof(Bill), nameof(Bill.ExposeData))]
    internal static class SavePreferences
    {
        static void Postfix(Bill __instance)
        {
            if (__instance.recipe == null || !ArmorBills.Families.ContainsKey(__instance.recipe)) return;
            var prefs = ArmorBills.For(__instance);
            Scribe_Values.Look(ref prefs.Mask, "gtAllowedArmorMaterials", 7);
        }
    }

    [HarmonyPatch(typeof(Bill), nameof(Bill.Clone))]
    internal static class CopyPreferences
    {
        static void Postfix(Bill __instance, Bill __result)
        {
            if (__result != null && ArmorBills.Families.ContainsKey(__instance.recipe))
                ArmorBills.For(__result).Mask = ArmorBills.For(__instance).Mask;
        }
    }

    [HarmonyPatch(typeof(Dialog_BillConfig), "DoIngredientConfigPane")]
    internal static class MaterialList
    {
        static readonly string[] Labels = { "Standard", "Alpha-poly", "Beta-poly" };
        static void Prefix(float x, ref float y, float width, ref float height, Bill_Production ___bill)
        {
            var bill = ___bill;
            if (bill == null || !ArmorBills.Families.TryGetValue(bill.recipe, out var group)) return;
            var top = y; var prefs = ArmorBills.For(bill);
            Widgets.Label(new Rect(x,y,width,28f), "Allowed plating (best first)");
            y += 30f;
            for (int i = 2; i >= 0; i--)
            {
                int bit = 1 << i;
                bool was = (prefs.Mask & bit) != 0, enabled = was;
                var row = new Rect(x,y,width,26f);
                Widgets.CheckboxLabeled(row, Labels[i], ref enabled);
                string costs = "";
                foreach (var ingredient in group[i].ingredients)
                    if (ingredient.IsFixedIngredient)
                        costs += ingredient.GetBaseCount() + " x " + ingredient.FixedIngredient.label + "\n";
                TooltipHandler.TipRegion(row, costs.TrimEnd());
                y += 30f;
                if (was == enabled) continue;
                prefs.Mask ^= bit;
                bill.nextTickToSearchForIngredients = 0;
                bill.paused = false;
                if (!ArmorBills.Busy(bill) && prefs.Mask != 0)
                    for (int k = 2; k >= 0; k--)
                        if ((prefs.Mask & (1 << k)) != 0) { bill.recipe = group[k]; break; }
            }
            Widgets.Label(new Rect(x,y,width,54f), prefs.Mask == 0 ? "No materials allowed." :
                "Uses the best available set for each new item.");
            y += 56f;
            // Leave space for the native fabric filter and ingredient radius slider.
            height -= y - top;
        }
    }

    [HarmonyPatch(typeof(WorkGiver_DoBill), "TryFindBestBillIngredients")]
    internal static class FindMaterials
    {
        [ThreadStatic] static bool probing;
        delegate bool Finder(Bill bill, Pawn pawn, Thing giver, List<ThingCount> chosen, List<IngredientCount> missing);
        static readonly Finder search = (Finder)AccessTools.Method(typeof(WorkGiver_DoBill),
            "TryFindBestBillIngredients").CreateDelegate(typeof(Finder));

        static bool Prefix(Bill bill, Pawn pawn, Thing billGiver, List<ThingCount> chosen,
            List<IngredientCount> missingIngredients, ref bool __result)
        {
            if (probing || !(bill is Bill_Production production) ||
                !ArmorBills.Families.TryGetValue(bill.recipe, out var group)) return true;
            __result = false;
            chosen.Clear();
            if (ArmorBills.Busy(production)) return false;
            probing = true;
            try
            {
                __result = ArmorBills.Choose(bill, group, () =>
                {
                    chosen.Clear();
                    missingIngredients?.Clear();
                    return search(bill, pawn, billGiver, chosen, missingIngredients);
                });
            }
            finally { probing = false; }
            return false;
        }
    }

    // Target-count bills count each allowed tier once, using the game's quality,
    // storage, hit point and equipped-item checks for each product.
    [HarmonyPatch(typeof(RecipeWorkerCounter), nameof(RecipeWorkerCounter.CountProducts))]
    internal static class CountArmor
    {
        [ThreadStatic] static bool counting;
        static void Postfix(RecipeWorkerCounter __instance, Bill_Production bill, ref int __result)
        {
            if (counting || !ArmorBills.Families.TryGetValue(__instance.recipe, out var group)) return;
            int mask = ArmorBills.For(bill).Mask;
            int sum = 0;
            counting = true;
            try
            {
                for (int i = 0; i < group.Length; i++)
                    if ((mask & (1 << i)) != 0)
                        sum += group[i] == __instance.recipe ? __result : group[i].WorkerCounter.CountProducts(bill);
                __result = sum;
            }
            finally { counting = false; }
        }
    }
}

