using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    // One navigation step, with fixed orientations and linear motion.
    // The caller chooses right of way and filters opposing traffic.
    internal static class SweptClearance
    {
        private const float Step = 16f / 60f;

        private static float Extent(in Footprint box, float2 axis) =>
            math.abs(math.dot(axis, box.Right)) * box.Half.x +
            math.abs(math.dot(axis, box.Forward)) * box.Half.z;

        private static bool Clip(in Footprint cab, in Footprint other, float2 axis,
                                 float2 delta, float2 otherVelocity, float desired, float horizon,
                                 ref float start, ref float end, ref float safe)
        {
            float d = math.dot(delta, axis);
            if (d < 0f) { axis = -axis; d = -d; }
            float radius = Extent(cab, axis) + Extent(other, axis);
            float gap = d - radius;
            float forward = math.dot(cab.Forward, axis);
            float lead = math.dot(otherVelocity, axis);
            float closing = desired * forward - lead;

            // Intersect |d - closing*t| < radius with the running time window.
            if (math.abs(closing) < 0.00001f) return gap < 0f;
            float a = gap / closing;
            float b = (d + radius) / closing;
            start = math.max(start, math.min(a, b));
            end = math.min(end, math.max(a, b));
            if (!(start < end)) return false;

            // Keeping just one initially separated axis clear suffices. Retain
            // the least restrictive cap, including when a crossing enters late.
            if (gap >= 0f && forward > 0.0001f)
            {
                float limit = (lead + math.max(0f, gap - 0.01f) / horizon) / forward;
                if (limit >= 0f) safe = math.max(safe, limit);
            }
            return true;
        }

        public static float SafeSpeed(in Footprint cab, in Footprint other, float2 otherVelocity, float desired,
                                      bool anticipate = false)
        {
            if (!(desired > 0f) || !math.isfinite(desired) || !math.all(math.isfinite(otherVelocity)) ||
                math.abs(cab.Centre.y - other.Centre.y) >= cab.Half.y + other.Half.y) return desired;

            float2 delta = other.Centre.xz - cab.Centre.xz;
            float horizon = anticipate ? 1.5f * Step : Step;
            float start = 0f, end = horizon, safe = -1f;
            if (!Clip(cab, other, cab.Forward, delta, otherVelocity, desired, horizon, ref start, ref end, ref safe) ||
                !Clip(cab, other, cab.Right, delta, otherVelocity, desired, horizon, ref start, ref end, ref safe) ||
                !Clip(cab, other, other.Forward, delta, otherVelocity, desired, horizon, ref start, ref end, ref safe) ||
                !Clip(cab, other, other.Right, delta, otherVelocity, desired, horizon, ref start, ref end, ref safe))
                return desired;

            // When rigs already overlap or braking cannot keep them apart,
            // do not pin either truck in place.
            return safe < 0f ? desired : math.min(desired, safe);
        }
    }
}
