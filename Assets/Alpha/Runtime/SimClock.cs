using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>
    /// Layer contract of the Alpha world. Dedicated layers with an explicitly configured collision
    /// matrix (applied in SmallRoom.Build via ConfigureCollisionMatrix):
    ///   World (6)         static world geometry the observer and the agent collide with
    ///   Body (8)          the agent body (never in its own eye image)
    ///   ObserverDebug (9) trail + debug marker (observer camera only, no physics interaction)
    ///   Interactable (10) movable/fixed world objects (visible to the eye, ignored by the observer)
    ///   Observer (11)     the human first-person walker (collides with World only)
    /// The eye camera renders World + Interactable only: authored objects are visible regardless of
    /// which world layer they sit on, while the observer and all debug helpers stay invisible in
    /// the eye image (perception channel).
    /// </summary>
    public static class AlphaLayers
    {
        public const int Default = 0;
        public const int World = 6;
        public const int Body = 8;
        public const int ObserverDebug = 9;
        public const int Interactable = 10;
        public const int Observer = 11;

        public const int EyeMask = (1 << World) | (1 << Interactable);
        public const int ObserverMask = (1 << World) | (1 << Body) | (1 << Interactable) | (1 << ObserverDebug);

        /// <summary>Explicit collision matrix rows: { layerA, layerB, collide (0/1) }.</summary>
        private static readonly int[][] Rules =
        {
            new[] { Observer, World, 1 },
            new[] { Observer, Body, 0 },
            new[] { Observer, Interactable, 0 },
            new[] { Observer, ObserverDebug, 0 },
            new[] { Observer, Observer, 0 },
            new[] { ObserverDebug, World, 0 },
            new[] { ObserverDebug, Body, 0 },
            new[] { ObserverDebug, Interactable, 0 },
            new[] { ObserverDebug, ObserverDebug, 0 },
        };

        /// <summary>Applies the explicit matrix at runtime (idempotent; called by the factory).</summary>
        public static void ConfigureCollisionMatrix()
        {
            for (int i = 0; i < Rules.Length; i++)
            {
                int[] rule = Rules[i];
                Physics.IgnoreLayerCollision(rule[0], rule[1], rule[2] == 0);
            }
        }

        public static bool MatrixSaysCollide(int layerA, int layerB)
        {
            for (int i = 0; i < Rules.Length; i++)
            {
                int[] rule = Rules[i];
                if ((rule[0] == layerA && rule[1] == layerB) || (rule[0] == layerB && rule[1] == layerA))
                {
                    return rule[2] == 1;
                }
            }
            return !Physics.GetIgnoreLayerCollision(layerA, layerB);
        }
    }

    /// <summary>Deterministic simulation clock: one tick per fixed physics step (50 Hz).</summary>
    public sealed class SimClock
    {
        public const int StepMs = 20;
        public const float FixedDt = 0.02f;

        public long Step { get; private set; }
        public long SimMs { get; private set; }

        public void Advance()
        {
            Step++;
            SimMs = Step * StepMs;
        }

        public void SetStep(long step)
        {
            if (step < 0) step = 0;
            Step = step;
            SimMs = step * StepMs;
        }
    }

    public sealed class PoseSample
    {
        public long PoseSeq;
        public long SimMs;
        public Vector3 Feet;
        public float BodyYawDeg;
        public float HeadYawDeg;
        public float HeadPitchDeg;
        public Vector3 EyePosition;
        public Quaternion EyeRotation = Quaternion.identity;

        public PoseSample Clone()
        {
            return (PoseSample)MemberwiseClone();
        }
    }
}
