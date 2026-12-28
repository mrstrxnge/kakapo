using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>Layer contract: eyes only see the world (Default); observer sees body and debug layers too.</summary>
    public static class AlphaLayers
    {
        public const int Default = 0;
        public const int Body = 8;
        public const int ObserverDebug = 9;

        public const int EyeMask = 1 << Default;
        public const int ObserverMask = ~0;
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
