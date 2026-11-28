using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using Verse.AI.Group;

namespace DDOverflowFix
{
    /// <summary>
    /// At a heavily defended settlement (a settlement map with BigBaseTurrets or more of the defender's turrets), pirates
    /// hostile to both sides drop in on the defenders by drop pod half of the time, with half of Dynamic Diplomacy's
    /// threat points, so such battles are not decided before they start. Measured battles (tests ddsiege / ddbigsiege /
    /// ddbigpirates, Custom Base Framework defaults) split cleanly: open-field armies are the same size by construction,
    /// settlements with 0-3 turrets fell to the attacker, while those with 16-46 turrets held in about 5 of 6 battles at
    /// 5000 points and in about half once pirates came. The pirates are a third party: they are in neither fighter list,
    /// so the outcome check ignores them, and they only attack the defenders, so they can only help the attackers win.
    /// They are hostile to the player too, so when the player is there (a caravan on the tile, which is what generates a
    /// semi-sim map, or pawns on the map) a threat letter points at where they land.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_InitArenaMap_Pirates
    {
        public const int BigBaseTurrets = 10;
        public const float DropChance = 0.5f;
        public const float PointsShare = 0.5f;

        public static bool Enabled = true;

        // Test hook: drop the pirates on any battle map, whatever the chance.
        public static bool Forced;

        private static readonly AccessTools.FieldRef<object, List<Pawn>> Rhs =
            Arena.ArenaType == null ? null : AccessTools.FieldRefAccess<List<Pawn>>(Arena.ArenaType, "rhs");

        public static bool Prepare() => Arena.InitArenaMap != null && Arena.GenerateGroup != null && Rhs != null;

        public static MethodBase TargetMethod() => Arena.InitArenaMap;

        [HarmonyPriority(Priority.Low)]
        public static void Postfix(MapParent mapParent, Faction baseAttacker, Faction baseDefender)
        {
            try
            {
                Map map = mapParent?.Map;
                if (map == null || baseAttacker == null || baseDefender == null || !Enabled)
                    return;
                List<Pawn> defenders = Rhs(mapParent);
                if (defenders == null)
                    return;
                if (!Forced && !(BigBase(map, baseDefender) && Rand.Chance(DropChance)))
                    return;
                DropIn(map, defenders, baseAttacker, baseDefender, Arena.Points * PointsShare);
            }
            catch (Exception e)
            {
                Exception cause = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                Log.Warning("[DD Fixes & Tweaks] Could not add pirates to the battle: " + cause);
            }
        }

        /// <summary>A settlement map whose defender has BigBaseTurrets or more turrets.</summary>
        public static bool BigBase(Map map, Faction defender) =>
            BaseSiege.IsBaseSiegeMap(map) && Turrets(map, defender) >= BigBaseTurrets;

        public static int Turrets(Map map, Faction defender) =>
            map.listerBuildings.allBuildingsNonColonist.Count(b => b.Faction == defender && b.def.building?.IsTurret == true);

        public static float Power(List<Pawn> side) =>
            side.Where(p => p != null && p.Spawned && !p.Dead && !p.Downed).Sum(p => p.kindDef.combatPower);

        private static void DropIn(Map map, List<Pawn> defenders, Faction attacker, Faction defender, float points)
        {
            // Industrial or later, so arriving by drop pod fits.
            Faction pirates = Find.FactionManager.AllFactionsListForReading
                .Where(f => f.def.permanentEnemy && !f.IsPlayer && !f.defeated && !f.def.hidden && f.def.humanlikeFaction
                    && f.def.techLevel >= TechLevel.Industrial && f != attacker && f != defender
                    && f.HostileTo(attacker) && f.HostileTo(defender))
                .RandomElementWithFallback();
            if (pirates == null)
                return;
            var kinds = (List<PawnKindDef>)Arena.GenerateGroup.Invoke(null, new object[] { pirates, points });
            if (kinds == null || kinds.Count == 0)
                return;
            List<Pawn> pawns = kinds.Select(k => PawnGenerator.GeneratePawn(k, pirates)).ToList();

            // Land among the defenders, away from the attackers coming in from the edge.
            Pawn target = defenders.Where(p => p != null && p.Spawned && p.Map == map && !p.Dead).RandomElementWithFallback();
            IntVec3 near = target != null ? target.Position : map.Center;
            if (!DropCellFinder.TryFindDropSpotNear(near, map, out IntVec3 spot, allowFogged: true, canRoofPunch: false))
                spot = DropCellFinder.RandomDropSpot(map);
            DropPodUtility.DropThingsNear(spot, map, pawns.Cast<Thing>(), forbid: false, allowFogged: true, faction: pirates);
            LordMaker.MakeNewLord(pirates, new LordJobRaidFactionFirstFlee(pirates, defender), map, pawns);
            if (PlayerThere(map))
                Find.LetterStack.ReceiveLetter("DDAF_PiratesLetter".Translate(),
                    "DDAF_PiratesLetterDesc".Translate(pirates.Name, pawns.Count, defender.Name),
                    LetterDefOf.ThreatBig, new LookTargets(new TargetInfo(spot, map)), pirates);
        }

        public static bool PlayerThere(Map map) =>
            map.mapPawns.PawnsInFaction(Faction.OfPlayer).Any()
            || Find.WorldObjects.Caravans.Any(c => c.IsPlayerControlled && c.Tile == map.Tile);

        public static void DrawSetting(Listing_Standard listing)
        {
            listing.Gap(4f);
            TaggedString label = "DDAF_Pirates".Translate();
            string tooltip = "DDAF_PiratesDesc".Translate();
            SettingsWarnings.WarnIfNoBattles(ref label, ref tooltip);
            listing.CheckboxLabeled(label, ref Enabled, tooltip);
        }
    }
}
