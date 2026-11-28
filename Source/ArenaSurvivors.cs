using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace DDOverflowFix
{
    /// <summary>
    /// When a battle with no player pawns ends, Dynamic Diplomacy destroys every fighter with DestroyMode.Vanish. Destroyed
    /// pawns can never be generated again, so mods that bring world pawns back (and vanilla's own world pawn reuse) never
    /// see them. With the option on, living fighters leave the map like vanilla raiders do and become world pawns; downed
    /// humanlikes of the losing side are kidnapped by the winner instead (vanilla tracker: recruited over time).
    /// Faction leaders are never taken: vanilla reuses a faction's leader for its leader-kind fighters even while another
    /// faction holds them (the leader check comes before the kidnapped check), so a held leader would fight again while
    /// still on the captor's list. A fighter that is still on a captor's list (such a leader, or one from an older save)
    /// has evidently escaped and is taken off it first (see Patch_SpawnPawnSet_ReleaseCaptives).
    /// </summary>
    public static class ArenaSurvivors
    {
        public static bool Enabled = true;

        private static readonly AccessTools.FieldRef<object, List<Pawn>> Lhs =
            Arena.ArenaType == null ? null : AccessTools.FieldRefAccess<List<Pawn>>(Arena.ArenaType, "lhs");
        private static readonly AccessTools.FieldRef<object, List<Pawn>> Rhs =
            Arena.ArenaType == null ? null : AccessTools.FieldRefAccess<List<Pawn>>(Arena.ArenaType, "rhs");

        // The outcome is read once per battle end: pawns leaving the map during the cleanup loop would change it.
        private static object outcomeArena;
        private static int outcomeTick = -1;
        private static List<Pawn> losers;
        private static Faction winner;

        /// <summary>Drop-in for DD's Thing.Destroy(mode) call on each fighter at the end of a battle.</summary>
        public static void DestroyOrRelease(Thing thing, DestroyMode mode, object arena)
        {
            if (Enabled && thing is Pawn pawn && !pawn.Dead)
            {
                if (arena != null && Lhs != null)
                    EnsureOutcome(arena);
                // Fled pawns that already left the map are world pawns; keep them.
                if (pawn.IsWorldPawn())
                    return;
                // A carried pawn leaves (or is kidnapped) together with its carrier.
                if (pawn.ParentHolder is Pawn_CarryTracker)
                    return;
                if (pawn.Spawned)
                {
                    ReleaseIfHeld(pawn);
                    Faction captor = pawn.Downed && pawn.RaceProps.Humanlike && !PawnUtility.IsFactionLeader(pawn) ? Captor(pawn) : null;
                    if (captor != null)
                        captor.kidnapped.Kidnap(pawn, null);
                    else
                        pawn.ExitMap(false, Rot4.Invalid);
                    return;
                }
            }
            thing.Destroy(mode);
        }

        /// <summary>Reads the outcome once per battle end: pawns leaving the map during the cleanup loop would change it.</summary>
        private static void EnsureOutcome(object arena)
        {
            int tick = Find.TickManager.TicksGame;
            if (outcomeArena == arena && outcomeTick == tick)
                return;
            outcomeArena = arena;
            outcomeTick = tick;
            List<Pawn> lhs = Lhs(arena) ?? new List<Pawn>();
            List<Pawn> rhs = Rhs(arena) ?? new List<Pawn>();
            bool attackersDown = !lhs.Any(Standing);
            bool defendersDown = !rhs.Any(Standing);
            if (attackersDown == defendersDown)
            {
                losers = null;
                winner = null;
            }
            else
            {
                losers = attackersDown ? lhs : rhs;
                winner = attackersDown ? Arena.DefenderFaction(arena) : Arena.AttackerFaction(arena);
            }
        }

        /// <summary>The faction that takes the pawn prisoner if it fought on the losing side, otherwise null.</summary>
        private static Faction Captor(Pawn pawn)
        {
            if (winner == null || winner.defeated || pawn.Faction == winner || losers == null || !losers.Contains(pawn))
                return null;
            return winner;
        }

        /// <summary>Takes a pawn that is out fighting off every captor's list: it has escaped.</summary>
        public static void ReleaseIfHeld(Pawn pawn)
        {
            foreach (Faction f in Find.FactionManager.AllFactionsListForReading)
            {
                if (f.kidnapped != null && f.kidnapped.KidnappedPawnsListForReading.Contains(pawn))
                    f.kidnapped.RemoveKidnappedPawn(pawn);
            }
        }

        private static bool Standing(Pawn pawn) => pawn != null && !pawn.Dead && !pawn.Downed && pawn.Spawned;

        public static void DrawSetting(Listing_Standard listing)
        {
            listing.Gap(4f);
            TaggedString label = "DDAF_KeepSurvivors".Translate();
            string tooltip = "DDAF_KeepSurvivorsDesc".Translate();
            SettingsWarnings.WarnIfNoBattles(ref label, ref tooltip);
            listing.CheckboxLabeled(label, ref Enabled, tooltip);
        }
    }

    [HarmonyPatch]
    public static class Patch_MapParentNPCArena_Tick_Survivors
    {
        private static readonly MethodInfo Destroy = AccessTools.Method(typeof(Thing), nameof(Thing.Destroy));
        private static readonly MethodInfo Replacement = AccessTools.Method(typeof(ArenaSurvivors), nameof(ArenaSurvivors.DestroyOrRelease));

        public static bool Prepare() => Arena.ArenaType != null;

        public static MethodBase TargetMethod() => AccessTools.Method(Arena.ArenaType, "Tick");

        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            int replaced = 0;
            foreach (CodeInstruction code in instructions)
            {
                if (code.Calls(Destroy))
                {
                    // Pass the battle site along so the replacement can tell winners from losers.
                    yield return new CodeInstruction(OpCodes.Ldarg_0);
                    code.opcode = OpCodes.Call;
                    code.operand = Replacement;
                    replaced++;
                }
                yield return code;
            }
            if (replaced == 0)
                Log.Warning("[DD Fixes & Tweaks] Fighter cleanup not found in the battle site tick; survivors are still removed.");
        }
    }

    /// <summary>
    /// Fighters spawned for a battle that are still on a captor's list (vanilla reuses a held faction leader for leader
    /// kinds) are taken off it as they join, so they are not prisoners and fighters at once.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_SpawnPawnSet_ReleaseCaptives
    {
        public static bool Prepare() => TargetMethod() != null;

        public static MethodBase TargetMethod() =>
            Arena.ConquestType == null ? null : AccessTools.Method(Arena.ConquestType, "SpawnPawnSet");

        public static void Postfix(List<Pawn> __result)
        {
            if (__result == null)
                return;
            foreach (Pawn pawn in __result)
            {
                if (pawn != null && PawnUtility.IsKidnappedPawn(pawn))
                    ArenaSurvivors.ReleaseIfHeld(pawn);
            }
        }
    }
}
