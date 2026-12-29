using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>
    /// Body configuration and measured pose (handoff chapter 6: one metric, feet on ground,
    /// eye height, reach and head limits come from the same body configuration).
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BodyRig : MonoBehaviour
    {
        [Header("Körperkonfiguration (Alpha 0.0.1, Einheit = Meter)")]
        public float Height = 1.70f;
        public float Radius = 0.30f;
        public float EyeHeight = 1.60f;
        public float EyeForward = 0.08f;
        public float ReachMeters = 1.10f;
        public float HeadYawLimitDeg = 70f;
        public float HeadPitchLimitDeg = 45f;

        [Header("Verdrahtung")]
        public CharacterController Controller;
        public Transform Eye;
        public Camera EyeCamera;

        [Header("Gemessener Zustand")]
        public float BodyYawDeg;
        public float HeadYawDeg;
        public float HeadPitchDeg;

        public long PoseSeq { get; private set; }
        public PoseSample LastPose { get; private set; }

        /// <summary>Equivalent signed angle, independent of how many turns were executed.</summary>
        public static float NormalizeYaw(float yaw) => Mathf.Repeat(yaw + 180f, 360f) - 180f;

        /// <summary>Writes the pose fields onto the transforms (body yaw + head yaw/pitch, eye anchor).</summary>
        public void ApplyPose()
        {
            transform.rotation = Quaternion.Euler(0f, BodyYawDeg, 0f);
            if (Eye != null)
            {
                Eye.localPosition = new Vector3(0f, EyeHeight, EyeForward);
                Eye.localRotation = Quaternion.Euler(-HeadPitchDeg, HeadYawDeg, 0f);
            }
        }

        /// <summary>Measures the actual pose after a physics step and bumps pose_seq.</summary>
        public PoseSample Measure(long simMs)
        {
            ApplyPose();
            PoseSeq++;
            var eyePos = Eye != null ? Eye.position : transform.position + Vector3.up * EyeHeight;
            var eyeRot = Eye != null ? Eye.rotation : transform.rotation;
            LastPose = new PoseSample
            {
                PoseSeq = PoseSeq,
                SimMs = simMs,
                Feet = transform.position,
                BodyYawDeg = BodyYawDeg,
                HeadYawDeg = HeadYawDeg,
                HeadPitchDeg = HeadPitchDeg,
                EyePosition = eyePos,
                EyeRotation = eyeRot,
            };
            return LastPose;
        }

        /// <summary>Restores a previously measured pose (checkpoint). Does not invent a new pose_seq.</summary>
        public void RestorePose(PoseSample pose)
        {
            if (pose == null) return;
            BodyYawDeg = NormalizeYaw(pose.BodyYawDeg);
            HeadYawDeg = pose.HeadYawDeg;
            HeadPitchDeg = pose.HeadPitchDeg;
            if (Controller != null)
            {
                bool was = Controller.enabled;
                Controller.enabled = false;
                transform.position = pose.Feet;
                ApplyPose();
                Controller.enabled = was;
            }
            else
            {
                transform.position = pose.Feet;
                ApplyPose();
            }
            Physics.SyncTransforms();
            PoseSeq = pose.PoseSeq;
            // Rebuild the eye pose from the actually restored rig (body yaw turns the forward eye offset).
            LastPose = new PoseSample
            {
                PoseSeq = pose.PoseSeq,
                SimMs = pose.SimMs,
                Feet = transform.position,
                BodyYawDeg = BodyYawDeg,
                HeadYawDeg = HeadYawDeg,
                HeadPitchDeg = HeadPitchDeg,
                EyePosition = Eye != null ? Eye.position : transform.position + Vector3.up * EyeHeight,
                EyeRotation = Eye != null ? Eye.rotation : transform.rotation,
            };
        }

        /// <summary>Teleports the feet to a ground position and clears the head (start/reset).</summary>
        public void PlaceAt(Vector3 feet, float bodyYawDeg)
        {
            BodyYawDeg = NormalizeYaw(bodyYawDeg);
            HeadYawDeg = 0f;
            HeadPitchDeg = 0f;
            transform.position = feet;
            ApplyPose();
            Physics.SyncTransforms();
        }
    }
}
