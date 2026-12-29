using Game.Vehicles;
using Unity.Entities;
using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    internal static class PassRules
    {
        public static bool Forward(float speed) => math.isfinite(speed) && (math.asuint(speed)&0x80000000u)==0;
        // A queue whose head cannot move has no space to receive more trucks.
        public static bool Rolling(float3 velocity)
        {
            float speedSq = math.lengthsq(velocity);
            return math.isfinite(speedSq) && speedSq >= 0.25f;
        }
        public static bool Candidate(Entity self, Blocker block) => block.m_Blocker!=Entity.Null &&
            block.m_Blocker!=self && (block.m_Type==BlockerType.Continuing || block.m_Type==BlockerType.Crossing);
        public static bool Available(CarLaneFlags flags) =>
            (flags & (CarLaneFlags.IgnoreBlocker | CarLaneFlags.IsBlocked))==0;
        public static bool Through(CarLaneFlags flags) =>
            (flags & (CarLaneFlags.EnteringRoad|CarLaneFlags.Connection|CarLaneFlags.ResetSpeed|
                CarLaneFlags.EndOfPath|CarLaneFlags.TransformTarget|CarLaneFlags.ParkingSpace|
                CarLaneFlags.Interruption|CarLaneFlags.Obsolete|CarLaneFlags.Area|CarLaneFlags.Waypoint|
                CarLaneFlags.Queue|CarLaneFlags.QueueReached|CarLaneFlags.EndReached|CarLaneFlags.IsBlocked|
                CarLaneFlags.Roundabout|CarLaneFlags.ClearedForPathfind))==0;
        public static CarLaneFlags Change(CarLaneFlags flags, bool restore) =>
            restore ? flags & ~CarLaneFlags.IgnoreBlocker : flags | CarLaneFlags.IgnoreBlocker;
    }
}
