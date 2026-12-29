using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    // The truck must already be in the loading aisle. World-space checks use
    // the cab's heading, not the prefab rotation or the bay's facing direction.
    internal struct Approach
    {
        private float3 origin;
        private float2 forward;
        private float length;

        private float Along(float2 d) => math.dot(forward, d);
        private float Across(float2 d) => math.abs(forward.x * d.y - forward.y * d.x);

        public const float HandoffDistance = 2.5f, HandoffSpeed = 4.2f;
        public static float FinalSpeed(bool finger, float distanceSq) =>
            finger && distanceSq <= 1.6f * 1.6f ? 5.5f : HandoffSpeed;
        public static bool TryCreate(float3 cab, float3 heading, float3 bay, float speedSq, out Approach a,
                                     bool straightFinger=false, bool atStop=false, bool handoff=false)
        {
            a = new Approach { origin = cab, forward = math.normalizesafe(heading.xz) };
            float3 delta = bay - cab;
            a.length = a.Along(delta.xz);
            // At the back of a queue require a near stop. Only trucks at the
            // actual position can use the original rolling arrival speed.
            float limit = handoff && math.lengthsq(delta) <= HandoffDistance * HandoffDistance ?
                FinalSpeed(straightFinger, math.lengthsq(delta)) :
                atStop && a.length <= 1.6f ? 3.6f :
                a.length <= 6f ? 2.2f : a.length <= 12f ? (straightFinger ? 1.9f : 1.25f) : 0.65f;
            return math.abs(heading.y) < 0.25f && math.lengthsq(a.forward) > 0.99f &&
                a.length >= 0f && a.length <= 20f && a.Across(delta.xz) <= 1.6f &&
                math.abs(delta.y) <= 1.5f && speedSq >= 0f && speedSq <= limit * limit;
        }

        public bool Near => length <= 6f;

        // Find the real preceding stop in the same 24 m row. This prevents
        // starting service on the entry bend before the first loading point.
        public bool BetweenStops(float3 previous)
        {
            float3 d = previous - origin;
            float back = -Along(d.xz);
            return back >= 0f && length + back >= 20f && length + back <= 26f &&
                Across(d.xz) <= 1.8f && math.abs(d.y) <= 1.5f;
        }

        // Check the four control points of the traversed part of each Bezier.
        // Convexity keeps the entire curve in the strip. Do not inspect the
        // unused part after the bay, which can bend into the exit.
        public bool Segment(float3 a, float3 b, float3 c, float3 d)
        {
            float progress = -2f;
            return Point(a, ref progress) && Point(b, ref progress) &&
                   Point(c, ref progress) && Point(d, ref progress);
        }

        private bool Point(float3 pos, ref float progress)
        {
            float3 d = pos - origin;
            float at = Along(d.xz);
            if (!(at >= progress - 0.3f && at <= length + 1.6f &&
                  Across(d.xz) <= 1.8f && math.abs(d.y) <= 1.5f)) return false;
            progress = math.max(at, progress);
            return true;
        }
    }

    // Full, oriented prefab bounds of each cab and each trailer. The safety
    // margin is applied once per pair. It does not change game colliders.
    internal struct Footprint
    {
        public float3 Centre;
        public float2 Forward, Right;
        public float3 Half;

        public static bool TryCreate(float3 pos, quaternion rotation, float3 min, float3 max, out Footprint box)
        {
            box = default;
            var half = (max - min) * 0.5f;
            if (!math.all(half > 0f) || !(math.abs(math.lengthsq(rotation.value) - 1f) < 0.01f)) return false;
            box.Centre = pos + math.rotate(rotation, (max + min) * 0.5f);
            var axes = new float3x3(rotation);
            box.Forward = math.normalizesafe(axes.c2.xz);
            box.Right = new float2(box.Forward.y, -box.Forward.x);
            // Enclose the pitched/rolled model in a horizontal oriented box.
            var inverse = math.transpose(axes);
            box.Half = new float3(
                math.dot(half, math.abs(math.mul(inverse, new float3(box.Right.x, 0, box.Right.y)))),
                math.dot(half, math.abs(math.mul(inverse, new float3(0, 1, 0)))),
                math.dot(half, math.abs(math.mul(inverse, new float3(box.Forward.x, 0, box.Forward.y)))));
            return math.all(math.isfinite(box.Centre)) && math.all(box.Half > 0f) &&
                   math.all(math.isfinite(box.Half)) && math.lengthsq(box.Forward) > 0.99f;
        }

        private float Radius(float2 axis) => math.abs(math.dot(axis, Right)) * Half.x +
                                                math.abs(math.dot(axis, Forward)) * Half.z;

        private bool Apart(in Footprint other, float2 axis, float margin) =>
            math.abs(math.dot(Centre.xz - other.Centre.xz, axis)) >= Radius(axis) + other.Radius(axis) + margin;

        public bool ClearOf(in Footprint other, float margin = 0.25f) =>
            math.abs(Centre.y - other.Centre.y) >= Half.y + other.Half.y + margin ||
            Apart(other, Forward, margin) || Apart(other, Right, margin) ||
            Apart(other, other.Forward, margin) || Apart(other, other.Right, margin);
    }
}
