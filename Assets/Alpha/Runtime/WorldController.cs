using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>
    /// Phase B world orchestration: deterministic simulation clock, start/pause/stop,
    /// tick persistence counter, temporary pose checkpoint (measured pose only, no goal),
    /// path trail. The world contract gate is attached in a later phase.
    /// All simulation relevant physics is stepped from here (Physics.simulationMode = Script),
    /// so a pause really freezes the whole world, not only this component's FixedUpdate.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class WorldController : MonoBehaviour
    {
        /// <summary>Every 5 fixed steps (100 ms) one time tick is persisted (gets a new world seq).</summary>
        public const int TickEverySteps = 5;

        /// <summary>A body below this height has left the walkable world (fall guard).</summary>
        public const float FallLimitMeters = -2f;

        public BodyRig Rig;
        public BodyController Body;
        public EyeSensor Eyes;
        public ObserverCameraController Observer;
        public PathTrail Trail;
        public WorldLink Link;
        private bool Linked => Link != null && Link.Active;

        public string WorldId = "alpha01";
        public string LineId = "b1";
        public string CheckpointPath;

        public SimClock Clock { get; } = new SimClock();
        public bool Running { get; private set; }
        public bool Paused { get; private set; }
        public bool Stopped { get; private set; }
        public bool Started { get; private set; }
        public bool FallDetected { get; private set; }

        /// <summary>Last persisted world event sequence (starts at -1; seq 0 is the start tick at sim_ms 0).</summary>
        private long _worldSeq = -1;
        public long WorldSeq => Linked && Link.Gate != null ? Link.Gate.LastSeq : _worldSeq;

        public int StepsExecuted { get; private set; }

        /// <summary>Fired at the end of every fixed step, after the step's final pose measurement.</summary>
        public event Action StepCompleted;

        private void Awake()
        {
            if (string.IsNullOrEmpty(CheckpointPath))
            {
                CheckpointPath = Path.Combine(Application.temporaryCachePath, "alpha_pose_checkpoint.json");
            }
            // Own the physics step: no automatic physics while paused, fixed step from SimClock.
            Physics.simulationMode = SimulationMode.Script;
        }

        private void OnDestroy()
        {
            Physics.simulationMode = SimulationMode.FixedUpdate;
        }

        private void FixedUpdate()
        {
            if (!Running) return;
            StepOnce();
        }

        /// <summary>One fixed simulation step (also callable directly by tests).</summary>
        public void StepOnce()
        {
            if (Linked && !Link.CanStep) return;
            Clock.Advance();
            if (!Linked && Clock.Step % TickEverySteps == 0) _worldSeq++;
            if (Body != null) Body.Step(SimClock.FixedDt, Clock.SimMs);
            Physics.Simulate(SimClock.FixedDt);
            if (Rig != null)
            {
                Rig.Measure(Clock.SimMs);
                if (Body != null) Body.AfterMeasure(Rig.LastPose);
                if (Rig.LastPose.Feet.y < FallLimitMeters)
                {
                    FallDetected = true;
                    Pause();
                }
            }
            if (Trail != null && Rig != null) Trail.Record(Rig.transform.position);
            StepsExecuted++;
            StepCompleted?.Invoke();
        }

        public void StartSimulation()
        {
            if (Linked) { Link.RequestResume(); return; }
            StartLocal();
        }

        internal void StartLocal()
        {
            if (Running || Stopped) return;
            if (!Started)
            {
                Started = true;
                _worldSeq = 0; // start tick at sim_ms 0
                if (Rig != null && Rig.LastPose == null) Rig.Measure(0);
            }
            Paused = false;
            Running = true;
        }

        public void Pause()
        {
            if (Linked) { Link.RequestPause(); return; }
            PauseLocal();
        }

        internal void PauseLocal()
        {
            if (!Running) return;
            Running = false;
            Paused = true;
            if (Body != null) Body.Interrupt("pause");
            if (Eyes != null) Eyes.CancelPending();
            if (Rig != null)
            {
                Rig.Measure(Clock.SimMs);
                if (Body != null) Body.AfterMeasure(Rig.LastPose);
            }
        }

        public void ResumeFromPause()
        {
            if (Linked) { Link.RequestResume(); return; }
            ResumeLocal();
        }

        internal void ResumeLocal()
        {
            if (!Paused || Stopped) return;
            Paused = false;
            Running = true;
        }

        public void TogglePause()
        {
            if (Linked)
            {
                if (Running) Link.RequestPause(); else Link.RequestResume();
                return;
            }
            if (Running) Pause();
            else if (Paused) ResumeFromPause();
            else if (!Started) StartSimulation();
        }

        /// <summary>Ordered stop: no further acceptance, record the actual pose, write the checkpoint.</summary>
        public string Stop()
        {
            if (Linked) { Link.RequestStop(); return Link.RunDirectory; }
            StopLocal();
            return SaveCheckpoint();
        }

        internal void StopLocal()
        {
            if (Stopped) return;
            Running = false;
            Paused = false;
            Stopped = true;
            if (Body != null) Body.Interrupt("stop");
            if (Eyes != null) Eyes.CancelPending();
            if (Rig != null)
            {
                Rig.Measure(Clock.SimMs);
                if (Body != null) Body.AfterMeasure(Rig.LastPose);
            }
        }

        /// <summary>
        /// Writes the checkpoint atomically: unique temp file, flushed to disk, then renamed over
        /// the target; the previous intact file is kept as .bak. No other instance shares the temp name.
        /// </summary>
        public string SaveCheckpoint()
        {
            if (Linked) throw new InvalidOperationException("linked world is restored only from its durable journal");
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
            string tmp = CheckpointPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            byte[] bytes = new UTF8Encoding(false).GetBytes(cp.ToJson());
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(bytes, 0, bytes.Length);
                fs.Flush(true);
            }
            string backup = CheckpointPath + ".bak";
            if (File.Exists(CheckpointPath))
            {
                try
                {
                    File.Replace(tmp, CheckpointPath, backup, true);
                    return CheckpointPath;
                }
                catch (Exception)
                {
                    // Runtime without File.Replace on this platform: copy the old state to .bak, then swap.
                    try { File.Copy(CheckpointPath, backup, true); } catch (Exception) { }
                    File.Delete(CheckpointPath);
                }
            }
            File.Move(tmp, CheckpointPath);
            return CheckpointPath;
        }

        private bool HasGroundBelow(Vector3 feet)
        {
            if (Rig == null || Rig.Controller == null) return true;
            bool was = Rig.Controller.enabled;
            Rig.Controller.enabled = false;
            try
            {
                Physics.SyncTransforms();
                RaycastHit hit;
                return Physics.Raycast(feet + Vector3.up * 0.25f, Vector3.down, out hit, 0.6f, AlphaLayers.EyeMask, QueryTriggerInteraction.Ignore);
            }
            finally
            {
                Rig.Controller.enabled = was;
                Physics.SyncTransforms();
            }
        }

        public bool LoadCheckpoint(out string error)
        {
            error = null;
            if (Linked) { error = "linked world restores only from its durable journal"; return false; }
            if (string.IsNullOrEmpty(CheckpointPath) || !File.Exists(CheckpointPath))
            {
                error = "checkpoint not found";
                return false;
            }
            PoseCheckpoint cp;
            if (!PoseCheckpoint.TryParse(File.ReadAllText(CheckpointPath), out cp, out error)) return false;
            if (cp.World != WorldId || cp.Line != LineId)
            {
                error = "checkpoint belongs to another world or line";
                return false;
            }
            if (cp.Seq < 0 || cp.PoseSeq <= 0)
            {
                error = "checkpoint has an invalid sequence";
                return false;
            }
            if (cp.SimMs % SimClock.StepMs != 0)
            {
                error = "sim_ms is not aligned to the fixed step";
                return false;
            }
            if (Body != null && Body.HasActiveCommand)
            {
                error = "cannot load a checkpoint while a body command is active";
                return false;
            }
            if (!HasGroundBelow(cp.Feet))
            {
                error = "checkpoint pose has no walkable ground";
                return false;
            }
            if (Rig != null)
            {
                // The eye pose is rebuilt from the actually restored rig (body yaw included).
                Rig.RestorePose(new PoseSample
                {
                    PoseSeq = cp.PoseSeq,
                    SimMs = cp.SimMs,
                    Feet = cp.Feet,
                    BodyYawDeg = cp.BodyYawDeg,
                    HeadYawDeg = cp.HeadYawDeg,
                    HeadPitchDeg = cp.HeadPitchDeg,
                });
            }
            Clock.SetStep(cp.SimMs / SimClock.StepMs);
            _worldSeq = cp.Seq;
            return true;
        }

        internal bool RestoreLinkedState(Alpha.Contract.WorldMessage record, out string error)
        {
            error = null;
            if (Running || Stopped || Rig == null || Rig.Controller == null || record == null ||
                record.Pose == null || record.PoseSeq <= 0 || record.SimMs % SimClock.StepMs != 0 ||
                (Body != null && Body.HasActiveCommand))
            {
                error = "no complete, stopped and aligned durable pose";
                return false;
            }
            var p = record.Pose;
            var feet = new Vector3((float)p.X, (float)p.Y, (float)p.Z);
            if (!HasGroundBelow(feet)) { error = "durable pose has no ground in this scene"; return false; }
            Rig.RestorePose(new PoseSample
            {
                PoseSeq = record.PoseSeq, SimMs = record.SimMs, Feet = feet,
                BodyYawDeg = (float)p.BodyYawDeg, HeadYawDeg = (float)p.HeadYawDeg,
                HeadPitchDeg = (float)p.HeadPitchDeg
            });
            Clock.SetStep(record.SimMs / SimClock.StepMs);
            _worldSeq = record.Seq;
            Started = true;
            Paused = true;
            return true;
        }

        public void ResetTrail()
        {
            if (Trail != null) Trail.ResetTrail();
        }
    }
}
