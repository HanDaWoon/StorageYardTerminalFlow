using System;
using Unity.Mathematics;

namespace StorageYardTerminalFlow
{
    public static class SweptTests
    {
        private static Footprint Truck(float x, float z, float fx = 0f, float fz = 1f, float y = 0f)
        {
            var forward = math.normalize(new float2(fx, fz));
            return new Footprint {
                Centre = new float3(x, y, z), Forward = forward,
                Right = new float2(forward.y, -forward.x), Half = new float3(1f, 1f, 3f)
            };
        }

        public static string Run()
        {
            int checks = 0;
            void Expect(bool pass, string label)
            {
                if (!pass) throw new InvalidOperationException("Swept clearance regression: " + label);
                checks++;
            }
            var cab = Truck(0, 0);
            float Speed(Footprint other, float vx = 0f, float vz = 0f, float desired = 10f) =>
                SweptClearance.SafeSpeed(cab, other, new float2(vx, vz), desired);

            var lead = Truck(0, 7);
            Expect(math.abs(Speed(lead) - 3.7125f) < 0.001f, "stop short of a stationary truck");
            Expect(math.abs(Speed(lead, vz:2) - 5.7125f) < 0.001f, "moving lead");
            Expect(Speed(lead, vz:10) == 10f, "same speed");
            Expect(Speed(Truck(0, 6)) == 0f, "already touching and closing");
            Expect(Speed(Truck(0, 6), vz:11) == 10f, "touching and opening");
            Expect(Speed(Truck(0, 9)) == 10f, "outside the next step");
            Expect(Speed(Truck(2, 7)) == 10f, "parallel side contact");
            Expect(Speed(Truck(0, 7, y:2)) == 10f, "different levels");
            Expect(Speed(Truck(0, -7), vz:17) == 10f, "faster vehicle behind");
            Expect(Speed(Truck(0, 1)) == 10f, "do not freeze an existing overlap");
            Expect(Speed(lead, desired:0) == 0f, "native stop");
            Expect(Speed(lead, desired:-2) == -2f, "reverse instruction");
            Expect(Speed(lead, vx:float.NaN) == 10f, "invalid motion data");
            Expect(float.IsNaN(Speed(lead, desired:float.NaN)), "invalid native command");

            var crossing = Truck(5, 5, 1, 0);
            Expect(Speed(crossing, -6) < 4f, "side arrival after the forward gap closes");
            Expect(Speed(crossing, -40) < 4f, "transient crossing between samples");
            Expect(Speed(crossing, -2) == 10f, "crossing still distant");
            Expect(Speed(Truck(3.6f, 5, 1, 0), 6) == 10f, "crossing clears before arrival");
            Expect(Speed(Truck(5, 0, 1, 0), -6) == 10f, "braking cannot avoid a lateral impact");
            var trailer = Truck(0, 10);
            trailer.Half.z = 6f;
            Expect(Speed(trailer) == Speed(lead), "trailer extent");

            // Both cabs' local axes are needed to distinguish a clipped
            // corner from a clear diagonal pass.
            Expect(Speed(Truck(3.7f, 7.8f, 1, 1)) == 10f, "diagonal pass");
            float angled = Speed(Truck(3.6f, 6, 1, 1));
            Expect(angled > 4.9f && angled < 5.2f, "least restrictive separating axis");
            Expect(math.abs(angled - Speed(Truck(-3.6f, 6, -1, 1))) < 0.001f, "mirrored corner");
            float rotated = SweptClearance.SafeSpeed(Truck(0,0,1,0), Truck(6,-3.6f,1,-1), default, 10f);
            Expect(math.abs(rotated - angled) < 0.001f, "rotated corner");

            const float dt = 16f / 60f;
            foreach (float gap in new[] {0f, 0.01f, 0.1f, 0.4f, 1f, 2f, 4f})
            foreach (float desired in new[] {0.2f, 2f, 5f, 10f, 18f})
            foreach (float speed in new[] {0f, 1f, 4f, 10f, 15f})
            {
                float result = Speed(Truck(0, 6f + gap), vz:speed, desired:desired);
                Expect(result >= 0f && result <= desired && (result - speed) * dt <= gap + 0.00001f,
                    "parallel clearance");
                if ((desired - speed) * dt < gap - 0.00001f)
                    Expect(result == desired, "no braking without predicted contact");
            }
            return $"PASS: {checks} swept clearance checks. Following, crossings, rotation and overlap recovery.";
        }
    }
}
