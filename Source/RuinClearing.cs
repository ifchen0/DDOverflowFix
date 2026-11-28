using System.Collections.Generic;
using System.Linq;
using RimWorld.Planet;
using Verse;

namespace DDOverflowFix
{
    /// <summary>
    /// Dynamic Diplomacy's "clear ruins" option removes every ruin on each raze, which leaves roads that led to them
    /// ending in empty land. Ruins on a road are kept instead, by priority road end > junction > mid-road: a road end
    /// always stays, a junction stays unless a road-end ruin is nearby, and a mid-road ruin stays only with no other ruin
    /// nearby (checked one ruin at a time, so a mid-road cluster keeps one). Ruins off the road network are cleared.
    /// </summary>
    public static class RuinClearing
    {
        public const float NearbyTiles = 5f;

        public static bool Keep(DestroyedSettlement ruin)
        {
            int roads = RoadLinks(ruin.Tile);
            if (roads == 0)
                return false;
            if (roads == 1)
                return true;
            bool junction = roads > 2;
            List<DestroyedSettlement> ruins = Find.WorldObjects.DestroyedSettlements;
            for (int i = 0; i < ruins.Count; i++)
            {
                DestroyedSettlement other = ruins[i];
                if (other == ruin || !other.Spawned || other.Tile.Layer != ruin.Tile.Layer
                    || Find.WorldGrid.ApproxDistanceInTiles(other.Tile, ruin.Tile) > NearbyTiles)
                    continue;
                // Off-road ruins are cleared in the same pass, so they do not count as neighbours.
                int otherRoads = RoadLinks(other.Tile);
                if (otherRoads == 0)
                    continue;
                if (!junction || otherRoads == 1)
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Judges every ruin without a map in one go, like Dynamic Diplomacy's clear step but in priority order: off-road
        /// ruins first (always cleared), then road ends, junctions and mid-road ruins, so a ruin is never kept because a
        /// neighbour judged later goes, or cleared because of one that goes afterwards. Returns the ruins kept.
        /// </summary>
        public static HashSet<DestroyedSettlement> ClearPass()
        {
            List<DestroyedSettlement> ruins = Find.WorldObjects.DestroyedSettlements.Where(d => d.Spawned && d.Map == null).ToList();
            foreach (DestroyedSettlement ruin in ruins.Where(r => RoadLinks(r.Tile) == 0).ToList())
            {
                ruin.Destroy();
                ruins.Remove(ruin);
            }
            var kept = new HashSet<DestroyedSettlement>();
            foreach (DestroyedSettlement ruin in ruins.OrderBy(r => Priority(RoadLinks(r.Tile))))
            {
                if (Keep(ruin))
                    kept.Add(ruin);
                else
                    ruin.Destroy();
            }
            return kept;
        }

        // Road end 0, junction 1, mid-road 2.
        private static int Priority(int roads) => roads == 1 ? 0 : roads > 2 ? 1 : 2;

        public static int RoadLinks(PlanetTile tile) =>
            tile.Valid && Find.WorldGrid[tile] is SurfaceTile surface ? surface.potentialRoads?.Count ?? 0 : 0;
    }
}
