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
    /// Pirates (ArenaPirates.cs) still standing at that point plunder before the map goes: they fill their inventories
    /// with the most valuable items on the map, take a share of the downed losers (standing pirates / (standing pirates +
    /// standing winners); all downed fighters when both sides fell) and leave as world pawns. The map is temporary, so the
    /// loot changes nothing else; without this their plunder duty never runs, as DD removes the map right after the end.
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
        private static readonly Dictionary<Pawn, Faction> pirateCaptives = new Dictionary<Pawn, Faction>();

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

        /// <summary>
        /// Reads the outcome once per battle end (pawns leaving the map during the cleanup loop would change it) and lets
        /// standing pirates plunder.
        /// </summary>
        private static void EnsureOutcome(object arena)
        {
            int tick = Find.TickManager.TicksGame;
            if (outcomeArena == arena && outcomeTick == tick)
                return;
            outcomeArena = arena;
            outcomeTick = tick;
            pirateCaptives.Clear();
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
            Map map = (arena as MapParent)?.Map;
            if (map != null)
                PiratesPlunder(arena, map, lhs, rhs, attackersDown ? rhs : lhs);
        }

        /// <summary>The faction that takes the pawn prisoner if it fought on the losing side, otherwise null.</summary>
        private static Faction Captor(Pawn pawn)
        {
            if (pirateCaptives.TryGetValue(pawn, out Faction pirates) && !pirates.defeated)
                return pirates;
            if (winner == null || winner.defeated || pawn.Faction == winner || losers == null || !losers.Contains(pawn))
                return null;
            return winner;
        }

        private static void PiratesPlunder(object arena, Map map, List<Pawn> lhs, List<Pawn> rhs, List<Pawn> winners)
        {
            var fighters = new HashSet<Pawn>(lhs.Concat(rhs).Where(p => p != null));
            Faction attacker = Arena.AttackerFaction(arena), defender = Arena.DefenderFaction(arena);
            List<Pawn> pirates = map.lordManager.lords
                .Where(l => l.LordJob is LordJobRaidFactionFirstFlee && l.faction != null && l.faction != attacker && l.faction != defender)
                .SelectMany(l => l.ownedPawns)
                .Where(p => Standing(p) && !fighters.Contains(p))
                .ToList();
            if (pirates.Count == 0)
                return;

            // A share of the downed losers, or of everyone downed when nobody won.
            IEnumerable<Pawn> downed = (winner == null ? lhs.Concat(rhs) : losers)
                .Where(p => p != null && p.Spawned && !p.Dead && p.Downed && p.RaceProps.Humanlike);
            int standingWinners = winner == null ? 0 : winners.Count(Standing);
            float share = pirates.Count / (float)(pirates.Count + standingWinners);
            foreach (Pawn p in downed)
            {
                if (!PawnUtility.IsFactionLeader(p) && Rand.Chance(share))
                    pirateCaptives[p] = pirates.RandomElement().Faction;
            }

            List<Thing> loot = map.listerThings.AllThings
                .Where(t => t.Spawned && t.def.EverHaulable && !(t is Pawn) && !(t is Corpse))
                .OrderByDescending(t => t.MarketValue * t.stackCount)
                .ToList();
            foreach (Pawn pirate in pirates)
            {
                if (pirate.inventory != null)
                    FillInventory(pirate, loot);
                pirate.ExitMap(false, Rot4.Invalid);
            }
        }

        private static void FillInventory(Pawn pawn, List<Thing> loot)
        {
            float free = MassUtility.FreeSpace(pawn);
            foreach (Thing t in loot)
            {
                if (free <= 0.01f)
                    return;
                if (!t.Spawned)
                    continue;
                float mass = t.GetStatValue(StatDefOf.Mass);
                int count = mass <= 0f ? t.stackCount : System.Math.Min(t.stackCount, (int)(free / mass));
                if (count <= 0)
                    continue;
                Thing taken;
                if (count >= t.stackCount)
                {
                    t.DeSpawn();
                    taken = t;
                }
                else
                    taken = t.SplitOff(count);
                if (!pawn.inventory.innerContainer.TryAdd(taken))
                    taken.Destroy();
                free -= mass * count;
            }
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
