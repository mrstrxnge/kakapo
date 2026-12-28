using System.IO;
using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>
    /// Phase B world orchestration: deterministic simulation clock, start/pause/stop,
    /// tick persistence counter, temporary pose checkpoint (measured pose only, no goal),
    /// path trail. The world contract gate is attached in a later phase.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class WorldController : MonoBehaviour
    {
        /// <summary>Every 5 fixed steps (100 ms) one time tick is persisted (gets a new world seq).</summary>
        public const int TickEverySteps = 5;

        public BodyRig Rig;
        public BodyController Body;
        public EyeSensor Eyes;
        public ObserverCameraController Observer;
        public PathTrail Trail;

        public string WorldId = "alpha01";
        public string LineId = "b1";
        public string CheckpointPath;

        public SimClock Clock { get; } = new SimClock();
        public bool Running { get; private set; }
        public bool Paused { get; private set; }
        public bool Stopped { get; private set; }
        public bool Started { get; private set; }

        /// <summary>Last persisted world event sequence (starts at -1; seq 0 is the start tick at sim_ms 0).</summary>
        public long WorldSeq { get; private set; } = -1;

        public int StepsExecuted { get; private set; }

        private void Awake()
        {
            if (string.IsNullOrEmpty(CheckpointPath))
            {
                CheckpointPath = Path.Combine(Application.temporaryCachePath, "alpha_pose_checkpoint.json");
            }
        }

        private void FixedUpdate()
        {
            if (!Running) return;
            StepOnce();
        }

        /// <summary>One fixed simulation step (also callable directly by tests).</summary>
        public void StepOnce()
        {
            Clock.Advance();
            if (Clock.Step % TickEverySteps == 0) WorldSeq++;
            if (Body != null) Body.Step(SimClock.FixedDt, Clock.SimMs);
            if (Rig != null) Rig.Measure(Clock.SimMs);
            if (Trail != null && Rig != null) Trail.Record(Rig.transform.position);
            StepsExecuted++;
        }

        public void StartSimulation()
        {
            if (Running || Stopped) return;
            if (!Started)
            {
                Started = true;
                WorldSeq = 0; // start tick at sim_ms 0
                if (Rig != null && Rig.LastPose == null) Rig.Measure(0);
            }
            Paused = false;
            Running = true;
        }

        public void Pause()
        {
            if (!Running) return;
            Running = false;
            Paused = true;
            if (Body != null) Body.Interrupt("pause");
            if (Rig != null) Rig.Measure(Clock.SimMs);
        }

        public void ResumeFromPause()
        {
            if (!Paused || Stopped) return;
            Paused = false;
            Running = true;
        }

        public void TogglePause()
        {
            if (Running) Pause();
            else if (Paused) ResumeFromPause();
            else if (!Started) StartSimulation();
        }

        /// <summary>Ordered stop: no further acceptance, record the actual pose, write the checkpoint.</summary>
        public string Stop()
        {
            if (Stopped) return CheckpointPath;
            Running = false;
            Paused = false;
            Stopped = true;
            if (Body != null) Body.Interrupt("stop");
            if (Rig != null) Rig.Measure(Clock.SimMs);
            return SaveCheckpoint();
        }

        public string SaveCheckpoint()
        {
            var pose = Rig != null ? Rig.LastPose : null;
            var cp = new PoseCheckpoint
            {
                World = WorldId,
                Line = LineId,
                SimMs = Clock.SimMs,
                Seq = WorldSeq,
                PoseSeq = pose != null ? pose.PoseSeq : 0,
                Feet = pose != null ? pose.Feet : Vector3.zero,
                BodyYawDeg = pose != null ? pose.BodyYawDeg : 0f,
                HeadYawDeg = pose != null ? pose.HeadYawDeg : 0f,
                HeadPitchDeg = pose != null ? pose.HeadPitchDeg : 0f,
            };
            string dir = Path.GetDirectoryName(CheckpointPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            string tmp = CheckpointPath + ".tmp";
            File.WriteAllText(tmp, cp.ToJson());
            if (File.Exists(CheckpointPath)) File.Delete(CheckpointPath);
            File.Move(tmp, CheckpointPath);
            return CheckpointPath;
        }

        public bool LoadCheckpoint(out string error)
        {
            error = null;
            if (string.IsNullOrEmpty(CheckpointPath) || !File.Exists(CheckpointPath))
            {
                error = "checkpoint not found";
                return false;
            }
            PoseCheckpoint cp;
            if (!PoseCheckpoint.TryParse(File.ReadAllText(CheckpointPath), out cp, out error)) return false;
            if (cp.SimMs % SimClock.StepMs != 0)
            {
                error = "sim_ms is not aligned to the fixed step";
                return false;
            }
            if (Rig != null)
            {
                Rig.RestorePose(new PoseSample
                {
                    PoseSeq = cp.PoseSeq,
                    SimMs = cp.SimMs,
                    Feet = cp.Feet,
                    BodyYawDeg = cp.BodyYawDeg,
                    HeadYawDeg = cp.HeadYawDeg,
                    HeadPitchDeg = cp.HeadPitchDeg,
                    EyePosition = cp.Feet + new Vector3(0f, Rig.EyeHeight, Rig.EyeForward),
                    EyeRotation = Quaternion.Euler(-cp.HeadPitchDeg, cp.BodyYawDeg + cp.HeadYawDeg, 0f),
                });
            }
            Clock.SetStep(cp.SimMs / SimClock.StepMs);
            WorldSeq = cp.Seq;
            return true;
        }

        public void ResetTrail()
        {
            if (Trail != null) Trail.ResetTrail();
        }
    }
}
