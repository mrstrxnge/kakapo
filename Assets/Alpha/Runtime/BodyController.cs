using UnityEngine;

namespace Alpha.Runtime
{
    public enum BodyCommandKind
    {
        None,
        Glance,
        Turn,
        Go,
        Interact,
    }

    /// <summary>A body proposal after validation (relative quantities only, handoff chapter 6/7).</summary>
    public struct BodyCommand
    {
        public BodyCommandKind Kind;
        public float YawDeg;
        public float PitchDeg;
        public float Degrees;
        public float DistanceM;

        public static BodyCommand Glance(float yawDeg, float pitchDeg)
        {
            return new BodyCommand { Kind = BodyCommandKind.Glance, YawDeg = yawDeg, PitchDeg = pitchDeg };
        }

        public static BodyCommand Turn(float degrees)
        {
            return new BodyCommand { Kind = BodyCommandKind.Turn, Degrees = degrees };
        }

        public static BodyCommand Go(float distanceM)
        {
            return new BodyCommand { Kind = BodyCommandKind.Go, DistanceM = distanceM };
        }

        public static BodyCommand Interact()
        {
            return new BodyCommand { Kind = BodyCommandKind.Interact };
        }

        public float Requested
        {
            get
            {
                switch (Kind)
                {
                    case BodyCommandKind.Glance: return Mathf.Sqrt(YawDeg * YawDeg + PitchDeg * PitchDeg);
                    case BodyCommandKind.Turn: return Mathf.Abs(Degrees);
                    case BodyCommandKind.Go: return Mathf.Abs(DistanceM);
                    default: return 0f;
                }
            }
        }
    }

    public sealed class CommandOutcome
    {
        public BodyCommandKind Kind;
        public string Status;   // applied | no_effect | aborted
        public float Requested; // requested magnitude (deg / m)
        public float Achieved;  // measured magnitude
        public string Reason;   // reached | blocked | pause | stop | interrupt
        public long SimMs;
        public long PoseSeq;
        public int Steps;
        public bool? Contact;
    }

    /// <summary>
    /// The single motor for the body (handoff chapter 6): executes one accepted command at a time
    /// on the fixed simulation step, measures real progress and reports the achieved state.
    /// A command never jumps to a target; it moves through the CharacterController.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class BodyController : MonoBehaviour
    {
        public BodyRig Rig;
        public InteractionAdapter Interaction;

        [Header("Bewegungsgrenzen")]
        public float WalkSpeedMetersPerSecond = 0.8f;
        public float TurnSpeedDegPerSecond = 90f;
        public float GlanceSpeedDegPerSecond = 90f;
        public float Gravity = 9.81f;
        [Range(0f, 1f)] public float BlockedStepRatio = 0.25f;
        public int BlockedStepsToAbort = 3;
        public float MinEffectiveChange = 0.01f;

        private bool _active;
        private BodyCommand _cmd;
        private float _requested;
        private float _achieved;
        private int _blockedSteps;
        private int _steps;
        private float _verticalSpeed;
        private long _simMs;

        private float _targetBodyYawDeg;
        private float _targetHeadYawDeg;
        private float _targetHeadPitchDeg;

        private CommandOutcome _lastOutcome;
        private bool _outcomeNeedsMeasure;

        public bool HasActiveCommand => _active;
        public BodyCommandKind ActiveKind => _active ? _cmd.Kind : BodyCommandKind.None;
        public float ActiveRequested => _requested;
        public float ActiveAchieved => _achieved;
        public bool HasOutcome => _lastOutcome != null;

        public bool TryTakeOutcome(out CommandOutcome outcome)
        {
            outcome = _lastOutcome;
            _lastOutcome = null;
            return outcome != null;
        }

        public bool TryStart(BodyCommand cmd, out string error)
        {
            error = null;
            if (Rig == null) { error = "body rig missing"; return false; }
            if (Rig.Controller == null) { error = "body controller requires a CharacterController; direct transform fallback is disabled"; return false; }
            if (_active) { error = "body is already executing " + _cmd.Kind; return false; }

            switch (cmd.Kind)
            {
                case BodyCommandKind.Glance:
                    if (float.IsNaN(cmd.YawDeg) || float.IsNaN(cmd.PitchDeg) || float.IsInfinity(cmd.YawDeg) || float.IsInfinity(cmd.PitchDeg))
                    {
                        error = "glance values must be finite";
                        return false;
                    }
                    if (Mathf.Abs(cmd.YawDeg) > 60f + 1e-4f || Mathf.Abs(cmd.PitchDeg) > 30f + 1e-4f)
                    {
                        error = "glance out of bounds";
                        return false;
                    }
                    if (Mathf.Abs(cmd.YawDeg) < 1e-6f && Mathf.Abs(cmd.PitchDeg) < 1e-6f)
                    {
                        error = "glance does not change the view";
                        return false;
                    }
                    _targetHeadYawDeg = Mathf.Clamp(Rig.HeadYawDeg + cmd.YawDeg, -Rig.HeadYawLimitDeg, Rig.HeadYawLimitDeg);
                    _targetHeadPitchDeg = Mathf.Clamp(Rig.HeadPitchDeg + cmd.PitchDeg, -Rig.HeadPitchLimitDeg, Rig.HeadPitchLimitDeg);
                    break;

                case BodyCommandKind.Turn:
                    if (float.IsNaN(cmd.Degrees) || Mathf.Abs(cmd.Degrees) < 0.5f || Mathf.Abs(cmd.Degrees) > 180f)
                    {
                        error = "turn out of bounds";
                        return false;
                    }
                    // Preserve conventional signed physical heading. The target stays
                    // unwrapped for this one relative command, so crossing ±180°
                    // cannot change the direction or measured angular distance.
                    Rig.BodyYawDeg = BodyRig.NormalizeYaw(Rig.BodyYawDeg);
                    _targetBodyYawDeg = Rig.BodyYawDeg + cmd.Degrees;
                    break;

                case BodyCommandKind.Go:
                    if (float.IsNaN(cmd.DistanceM) || cmd.DistanceM < 0.05f || cmd.DistanceM > 2.0f)
                    {
                        error = "go out of bounds";
                        return false;
                    }
                    break;

                case BodyCommandKind.Interact:
                    if (Interaction == null || !Interaction.isActiveAndEnabled) { error = "no active interaction adapter"; return false; }
                    break;

                default:
                    error = "unknown command kind";
                    return false;
            }

            _cmd = cmd;
            _active = true;
            _requested = cmd.Requested;
            _achieved = 0f;
            _blockedSteps = 0;
            _steps = 0;
            return true;
        }

        /// <summary>Ends the running command now (pause/stop): only the measured part counts.</summary>
        public void Interrupt(string reason)
        {
            if (!_active) return;
            Finish(_achieved >= MinEffectiveChange ? "aborted" : "no_effect", reason);
        }

        /// <summary>
        /// Called by the world after the step's final pose measurement: the outcome of a command that
        /// ended during this step refers to the pose measured after physics, not the one before it.
        /// </summary>
        public void AfterMeasure(PoseSample pose)
        {
            if (!_outcomeNeedsMeasure || pose == null || _lastOutcome == null) return;
            _lastOutcome.PoseSeq = pose.PoseSeq;
            _lastOutcome.SimMs = pose.SimMs;
            _outcomeNeedsMeasure = false;
        }

        /// <summary>One fixed simulation step (only called while the simulation is running).</summary>
        public void Step(float dt, long simMs)
        {
            _simMs = simMs;
            if (Rig == null) return;
            if (!_active)
            {
                ApplyGravity(dt);
                return;
            }

            _steps++;
            switch (_cmd.Kind)
            {
                case BodyCommandKind.Glance: StepGlance(dt); break;
                case BodyCommandKind.Turn: StepTurn(dt); break;
                case BodyCommandKind.Go: StepGo(dt); break;
                case BodyCommandKind.Interact:
                    try
                    {
                        bool applied = Interaction.Interact(out bool contact);
                        Finish(applied ? "applied" : "no_effect", applied ? "interaction" : "no_effect");
                        _lastOutcome.Contact = contact;
                    }
                    catch (System.Exception ex)
                    {
                        // An adapter fault is not an ordinary unsuccessful attempt.
                        // WorldLink refuses this uncommittable outcome and locks.
                        Debug.LogWarning("INTERACTION_FAULT: " + ex.Message);
                        Finish("invalid", "adapter_fault");
                    }
                    break;
                default: Finish("no_effect", "unsupported"); break;
            }
        }

        private void StepGlance(float dt)
        {
            float maxDelta = GlanceSpeedDegPerSecond * dt;
            float y0 = Rig.HeadYawDeg;
            float p0 = Rig.HeadPitchDeg;
            Rig.HeadYawDeg = Mathf.MoveTowards(y0, _targetHeadYawDeg, maxDelta);
            Rig.HeadPitchDeg = Mathf.MoveTowards(p0, _targetHeadPitchDeg, maxDelta);
            float dy = Rig.HeadYawDeg - y0;
            float dp = Rig.HeadPitchDeg - p0;
            _achieved += Mathf.Sqrt(dy * dy + dp * dp);
            if (Mathf.Abs(Rig.HeadYawDeg - _targetHeadYawDeg) < 1e-4f &&
                Mathf.Abs(Rig.HeadPitchDeg - _targetHeadPitchDeg) < 1e-4f)
            {
                Finish(_achieved >= MinEffectiveChange ? "applied" : "no_effect", "reached");
            }
        }

        private void StepTurn(float dt)
        {
            float y0 = Rig.BodyYawDeg;
            Rig.BodyYawDeg = Mathf.MoveTowards(y0, _targetBodyYawDeg, TurnSpeedDegPerSecond * dt);
            _achieved += Mathf.Abs(Rig.BodyYawDeg - y0);
            if (Mathf.Abs(Rig.BodyYawDeg - _targetBodyYawDeg) < 1e-4f)
            {
                Finish(_achieved >= MinEffectiveChange ? "applied" : "no_effect", "reached");
            }
        }

        private void StepGo(float dt)
        {
            float remaining = Mathf.Max(0f, _requested - _achieved);
            float stepLen = Mathf.Min(WalkSpeedMetersPerSecond * dt, remaining);
            var forward = Quaternion.Euler(0f, Rig.BodyYawDeg, 0f) * Vector3.forward;
            var rigTransform = Rig.transform;
            Vector3 p0 = rigTransform.position;

            _verticalSpeed -= Gravity * dt;
            if (Rig.Controller.isGrounded && _verticalSpeed < 0f) _verticalSpeed = -1f;
            Vector3 motion = forward * stepLen + Vector3.up * (_verticalSpeed * dt);
            Rig.Controller.Move(motion);

            Vector3 p1 = rigTransform.position;
            float actual = Vector3.Dot(new Vector3(p1.x - p0.x, 0f, p1.z - p0.z), forward);
            actual = Mathf.Clamp(actual, 0f, stepLen);

            if (stepLen > 1e-5f && actual < stepLen * BlockedStepRatio) _blockedSteps++;
            else _blockedSteps = 0;

            _achieved += actual;
            remaining = Mathf.Max(0f, _requested - _achieved);

            if (remaining <= 1e-3f)
            {
                Finish("applied", "reached");
                return;
            }
            if (_blockedSteps >= BlockedStepsToAbort)
            {
                Finish(_achieved >= 0.02f ? "aborted" : "no_effect", "blocked");
            }
        }

        private void ApplyGravity(float dt)
        {
            if (Rig.Controller == null) return;
            if (Rig.Controller.isGrounded) _verticalSpeed = -1f;
            else _verticalSpeed -= Gravity * dt;
            Rig.Controller.Move(Vector3.up * (_verticalSpeed * dt));
        }

        private void Finish(string status, string reason)
        {
            if (_cmd.Kind == BodyCommandKind.Turn && Rig != null)
                Rig.BodyYawDeg = BodyRig.NormalizeYaw(Rig.BodyYawDeg);
            _active = false;
            _outcomeNeedsMeasure = true;
            _lastOutcome = new CommandOutcome
            {
                Kind = _cmd.Kind,
                Status = status,
                Requested = _requested,
                Achieved = _achieved,
                Reason = reason,
                SimMs = _simMs,
                PoseSeq = Rig != null ? Rig.PoseSeq : 0,
                Steps = _steps,
            };
        }
    }
}
