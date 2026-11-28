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
    /// The stronger the defenders are than the attackers, the likelier a pirate faction hostile to both sides drops in on
    /// the defenders by drop pod, so battles at well-defended bases are not decided before they start. The gap
    /// 1 - attacker power / defender power (pawns' combat power) is doubled into both the chance (up to certain) and the
    /// pirates' share of Dynamic Diplomacy's threat points (up to half); at single strength large bases still held in
    /// about 7 of 10 measured battles, mostly because the pirates rarely came. On a settlement map the defender counts as its garrison x 1.8
    /// plus 70 per turret: measured battles (tests ddsiege / ddbigsiege) showed garrisons inside a base holding against
    /// about 1.2x their own power with turrets left standing, while open-field armies are the same size by construction
    /// and never bring pirates. The pirates are a third party: they are in neither fighter list, so the
    /// outcome check ignores them, and they only attack the defenders, so they can only help the attackers win. Pirates
    /// still standing when the battle ends plunder (see ArenaSurvivors). They are hostile to the player too, so when the
    /// player is there (a caravan on the tile, which is what generates a semi-sim map, or pawns on the map) a threat
    /// letter points at where they land.
    /// </summary>
    [HarmonyPatch]
    public static class Patch_InitArenaMap_Pirates
    {
        private const float MaxPointsShare = 0.5f;
        // Chance and pirates' share of the threat points per unit of gap.
        private const float PerGap = 2f;
        // Settlement-map garrisons fight from inside their base.
        public const float GarrisonFactor = 1.8f;
        public const float TurretPower = 70f;

        public static bool Enabled = true;

        // Test hook: drop the pirates whatever the chance.
        public static bool Forced;

        private static readonly AccessTools.FieldRef<object, List<Pawn>> Lhs =
            Arena.ArenaType == null ? null : AccessTools.FieldRefAccess<List<Pawn>>(Arena.ArenaType, "lhs");
        private static readonly AccessTools.FieldRef<object, List<Pawn>> Rhs =
            Arena.ArenaType == null ? null : AccessTools.FieldRefAccess<List<Pawn>>(Arena.ArenaType, "rhs");

        public static bool Prepare() => Arena.InitArenaMap != null && Arena.GenerateGroup != null && Lhs != null && Rhs != null;

        public static MethodBase TargetMethod() => Arena.InitArenaMap;

        // After the allies, so their strength counts.
        [HarmonyPriority(Priority.Low)]
        public static void Postfix(MapParent mapParent, Faction baseAttacker, Faction baseDefender)
        {
            try
            {
                Map map = mapParent?.Map;
                if (map == null || baseAttacker == null || baseDefender == null || !Enabled)
                    return;
                List<Pawn> attackers = Lhs(mapParent);
                List<Pawn> defenders = Rhs(mapParent);
                if (attackers == null || defenders == null)
                    return;
                float gap = Chance(attackers, defenders, map, baseDefender);
                if (gap <= 0f || !(Forced || Rand.Chance(DropChance(gap))))
                    return;
                DropIn(map, defenders, baseAttacker, baseDefender, Arena.Points * Share(gap));
            }
            catch (Exception e)
            {
                Exception cause = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
                Log.Warning("[DD Fixes & Tweaks] Could not add pirates to the battle: " + cause);
            }
        }

        public static float Chance(List<Pawn> attackers, List<Pawn> defenders, Map map = null, Faction defender = null)
        {
            float defence = Defence(defenders, map, defender);
            return defence <= 0f ? 0f : Mathf.Max(0f, 1f - Power(attackers) / defence);
        }

        /// <summary>Pirates' share of the threat points for a gap.</summary>
        public static float Share(float gap) => Mathf.Min(MaxPointsShare, gap * PerGap);

        /// <summary>Chance that pirates drop in for a gap.</summary>
        public static float DropChance(float gap) => Mathf.Min(1f, gap * PerGap);

        /// <summary>The defenders' strength; on a settlement map the garrison fights from its base and the turrets count.</summary>
        public static float Defence(List<Pawn> defenders, Map map, Faction defender)
        {
            float power = Power(defenders);
            if (map == null || defender == null || !BaseSiege.IsBaseSiegeMap(map))
                return power;
            int turrets = map.listerBuildings.allBuildingsNonColonist.Count(b => b.Faction == defender && b.def.building?.IsTurret == true);
            return power * GarrisonFactor + turrets * TurretPower;
        }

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
