using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using LudeonTK;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace DDOverflowFix
{
    /// <summary>
    /// A faction Dynamic Diplomacy or vanilla marks defeated never comes back. With the chance set here, a Dynamic Diplomacy
    /// expansion gives its new settlement to a defeated original faction (the oldest of its def, so never a rebellion clone)
    /// instead of the nearby faction, and that faction is no longer defeated. Tile choice, the expansion limit and ruin
    /// resettling stay as they are. Defeated factions stay defeated until then, so Dynamic Diplomacy rebellions keep
    /// creating clones instead of picking them, and they do not raid or visit without a settlement.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_Expansion_Revival
    {
        public const float DefaultChance = 0.1f;
        public static float Chance = DefaultChance;

        private static readonly MethodInfo SetFactionMethod = AccessTools.Method(typeof(WorldObject), nameof(WorldObject.SetFaction));
        private static readonly MethodInfo AssignMethod = AccessTools.Method(typeof(Patch_Expansion_Revival), nameof(AssignOwner));
        private static readonly MethodInfo LetterMethod = AccessTools.Method(typeof(Patch_Expansion_Revival), nameof(Letter));

        // The settlement the running expansion handed to a revived faction.
        private static WorldObject revivedSettlement;

        public static bool Prepare() => SetFactionMethod != null && TargetMethod() != null;

        public static MethodBase TargetMethod() =>
            AccessTools.Method(AccessTools.TypeByName("DynamicDiplomacy.IncidentWorker_NPCExpansion"), "TryExecuteWorker");

        public static void Prefix() => revivedSettlement = null;

        public static void Finalizer() => revivedSettlement = null;

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int owners = 0, letters = 0;
            foreach (CodeInstruction code in instructions)
            {
                if (code.Calls(SetFactionMethod))
                {
                    code.opcode = System.Reflection.Emit.OpCodes.Call;
                    code.operand = AssignMethod;
                    owners++;
                }
                else if (code.operand is MethodInfo m && m.DeclaringType == typeof(LetterStack) && m.Name == nameof(LetterStack.ReceiveLetter)
                    && m.GetParameters().Length == 10)
                {
                    code.opcode = System.Reflection.Emit.OpCodes.Call;
                    code.operand = LetterMethod;
                    letters++;
                }
                yield return code;
            }
            if (owners != 1 || letters != 1)
                Log.Warning($"[DD Fixes & Tweaks] Expansion owner/letter found {owners}/{letters} times instead of once; defeated factions may not return.");
        }

        /// <summary>Drop-in for the new settlement's SetFaction call.</summary>
        public static void AssignOwner(WorldObject settlement, Faction nearby)
        {
            Faction revived = null;
            if (Chance > 0f && Rand.Chance(Chance))
            {
                List<Faction> candidates = Candidates();
                if (candidates.Count > 0)
                    revived = candidates.RandomElement();
            }
            if (revived == null)
            {
                settlement.SetFaction(nearby);
                return;
            }
            revived.defeated = false;
            if (revived.leader == null || revived.leader.Dead)
                revived.TryGenerateNewLeader();
            settlement.SetFaction(revived);
            revivedSettlement = settlement;
            Log.Message($"[DD Fixes & Tweaks] Expansion revived defeated faction {revived.Name} ({revived.def.defName}, Faction_{revived.loadID}).");
        }

        /// <summary>Drop-in for the expansion letter; a revived faction gets its own text instead of the nearby founder's.</summary>
        public static void Letter(LetterStack stack, TaggedString label, TaggedString text, LetterDef def, LookTargets targets, Faction relatedFaction,
            Quest quest, List<ThingDef> hyperlinkThingDefs, string debugInfo, int delayTicks, bool playSound)
        {
            if (revivedSettlement != null)
            {
                label = "DDAF_FactionReturns".Translate();
                text = "DDAF_FactionReturnsDesc".Translate(revivedSettlement.Faction.Name, revivedSettlement.Label);
                relatedFaction = revivedSettlement.Faction;
            }
            stack.ReceiveLetter(label, text, def, targets, relatedFaction, quest, hyperlinkThingDefs, debugInfo, delayTicks, playSound);
        }

        /// <summary>Defeated factions that are the oldest of their def and could hold settlements.</summary>
        public static List<Faction> Candidates()
        {
            List<Faction> all = Find.FactionManager.AllFactionsListForReading;
            var result = new List<Faction>();
            foreach (Faction f in all)
            {
                if (!f.defeated || f.temporary || f.IsPlayer || f.def.isPlayer || f.def.hidden || f.def.settlementGenerationWeight <= 0f)
                    continue;
                if (all.Any(o => o != f && o.def == f.def && o.loadID < f.loadID))
                    continue;
                result.Add(f);
            }
            return result;
        }

        public static void DrawSetting(Listing_Standard listing)
        {
            listing.Gap(4f);
            TaggedString label = "DDAF_RevivalChance".Translate(Chance.ToStringPercent());
            string tooltip = "DDAF_RevivalChanceDesc".Translate();
            SettingsWarnings.WarnIfNoExpansion(ref label, ref tooltip);
            listing.Label(label, -1f, tooltip);
            Chance = Mathf.Round(listing.Slider(Chance, 0f, 1f) * 20f) / 20f;
        }

        [DebugAction("Dynamic Diplomacy Fix", "List defeated original factions", allowedGameStates = AllowedGameStates.Playing)]
        private static void ListCandidates()
        {
            List<Faction> candidates = Candidates();
            foreach (Faction f in candidates)
                Log.Message($"[DD Fixes & Tweaks] Defeated original faction: {f.Name} ({f.def.defName}, Faction_{f.loadID}), leader={f.leader?.LabelShort ?? "none"}.");
            Messages.Message($"{candidates.Count} defeated original faction(s) can return through expansion (see log).", MessageTypeDefOf.NeutralEvent, false);
        }
    }
}
