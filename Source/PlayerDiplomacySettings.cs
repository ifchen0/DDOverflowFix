using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DynamicDiplomacy;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace DDOverflowFix
{
    /// <summary>
    /// Keeps the player diplomacy option in Dynamic Diplomacy's own settings: saved in its settings file and drawn in its
    /// settings window right after the ideo bloc checkbox.
    /// </summary>
    public static class PlayerDiplomacySettings
    {
        /// <summary>
        /// Dynamic Diplomacy reads its settings when the mod is constructed, before Harmony patches exist, so the extra
        /// values are read once more after patching.
        /// </summary>
        public static void Reload()
        {
            NPCDiploSettings dd = NPCDiploSettings.Instance;
            if (dd == null)
                return;
            if (DefaultSettings.IsFreshInstall(dd))
            {
                DefaultSettings.Apply(dd.settings);
                return;
            }
            LoadedModManager.ReadModSettings<NPCDiploModSettings>(dd.Content.FolderName, dd.GetType().Name);
        }
    }

    [HarmonyPatch(typeof(NPCDiploModSettings), nameof(NPCDiploModSettings.ExposeData))]
    public static class Patch_NPCDiploModSettings_ExposeData
    {
        public static void Postfix(NPCDiploModSettings __instance)
        {
            Scribe_Values.Look(ref PlayerDiplomacy.Enabled, "ddafPlayerDiplomacy", false);
            // Older versions stored a whole percent per 6 hours; kept only to take it over once.
            int chance = 1;
            Scribe_Values.Look(ref chance, "ddafPlayerDiplomacyChance", 1);
            Scribe_Values.Look(ref PlayerDiplomacy.PerYear, "ddafPlayerDiplomacyPerYear", -1f);
            if (Scribe.mode == LoadSaveMode.LoadingVars && PlayerDiplomacy.PerYear < 0f)
                PlayerDiplomacy.PerYear = Frequency.PercentToPerYear(chance);
            Frequency.ExposeData(__instance);
            Scribe_Values.Look(ref BaseSiege.Chance, "ddafBaseSiegeChance", BaseSiege.DefaultChance);
            Scribe_Values.Look(ref Patch_InitArenaMap_Pirates.Enabled, "ddafPirates", true);
            Scribe_Values.Look(ref ArenaSurvivors.Enabled, "ddafKeepSurvivors", true);
            Scribe_Values.Look(ref Patch_Expansion_TechWeights.Enabled, "ddafTechWeightedExpansion", true);
            Scribe_Values.Look(ref Patch_Expansion_Revival.Chance, "ddafRevivalChance", Patch_Expansion_Revival.DefaultChance);
        }
    }

    [HarmonyPatch(typeof(NPCDiploSettings), nameof(NPCDiploSettings.DoSettingsWindowContents))]
    public static class Patch_NPCDiploSettings_PlayerDiplomacyOption
    {
        // Dynamic Diplomacy sizes its scroll view as inRect.height + 500, which this mod's extra rows (player diplomacy,
        // per-year frequencies, settlement map chance, pirates, survivors, tech-weighted expansion, revival chance, warning
        // notes that wrap, the settlement cleanup button) outgrow. The content height is measured when the listing ends
        // and used for the next frame instead; the first frame uses a generous guess.
        private const float FirstFrameExtra = 1100f;
        private const float BottomMargin = 12f;
        public static float ScrollExtra = FirstFrameExtra;
        private static float viewHeight;

        private static readonly FieldInfo ScrollExtraField = AccessTools.Field(typeof(Patch_NPCDiploSettings_PlayerDiplomacyOption), nameof(ScrollExtra));
        private static readonly MethodInfo ListingEnd = AccessTools.Method(typeof(Listing), nameof(Listing.End));
        private static readonly MethodInfo MeasureEnd = AccessTools.Method(typeof(Patch_NPCDiploSettings_PlayerDiplomacyOption), nameof(EndAndMeasure));

        public static void Prefix(Rect inRect) => viewHeight = inRect.height;

        /// <summary>Drop-in for the listing's End call: ends it and keeps the content height for the next frame.</summary>
        public static void EndAndMeasure(Listing listing)
        {
            listing.End();
            ScrollExtra = Mathf.Max(0f, listing.CurHeight + BottomMargin - viewHeight);
        }

        private static readonly FieldInfo IdeoBloc = AccessTools.Field(typeof(NPCDiploModSettings), nameof(NPCDiploModSettings.repAllowIdeoBloc));
        private static readonly MethodInfo Drawer = AccessTools.Method(typeof(Patch_NPCDiploSettings_PlayerDiplomacyOption), nameof(CheckboxThenOption));

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            bool heightDone = false, endDone = false, optionDone = false, afterIdeoBloc = false;
            foreach (CodeInstruction ins in codes)
            {
                // The scroll view is a fixed inRect.height + 500; use the measured content height instead.
                if (!heightDone && ins.LoadsConstant(500f))
                {
                    ins.opcode = OpCodes.Ldsfld;
                    ins.operand = ScrollExtraField;
                    heightDone = true;
                }
                else if (!endDone && ins.Calls(ListingEnd))
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = MeasureEnd;
                    endDone = true;
                }
                else if (!optionDone && ins.LoadsField(IdeoBloc, byAddress: true))
                    afterIdeoBloc = true;
                else if (afterIdeoBloc && !optionDone && ins.operand is MethodInfo m && m.Name == nameof(Listing_Standard.CheckboxLabeled)
                    && m.GetParameters().Length == 5)
                {
                    ins.opcode = OpCodes.Call;
                    ins.operand = Drawer;
                    optionDone = true;
                }
            }
            if (!optionDone)
                Log.Warning("[DD Fixes & Tweaks] Ideo bloc checkbox not found in Dynamic Diplomacy settings; the player diplomacy option is not shown.");
            if (!heightDone || !endDone)
                Log.Warning($"[DD Fixes & Tweaks] Dynamic Diplomacy settings scroll height not adjusted (height {heightDone}, end {endDone}); the bottom rows may be cut off.");
            return codes;
        }

        /// <summary>Drop-in for the ideo bloc CheckboxLabeled call: draws it, then the player diplomacy option.</summary>
        public static void CheckboxThenOption(Listing_Standard listing, string label, ref bool checkOn, string tooltip, float height, float labelPct)
        {
            listing.CheckboxLabeled(label, ref checkOn, tooltip, height, labelPct);
            listing.Gap(4f);
            listing.CheckboxLabeled("DDAF_PlayerDiplomacy".Translate(), ref PlayerDiplomacy.Enabled, "DDAF_PlayerDiplomacyDesc".Translate());
            if (PlayerDiplomacy.Enabled)
            {
                listing.Gap(4f);
                PlayerDiplomacy.PerYear = Frequency.Slider(listing, "DDAF_PlayerDiplomacyPerYear".Translate(Frequency.Format(PlayerDiplomacy.PerYear)),
                    PlayerDiplomacy.PerYear, null);
            }
        }
    }
}
