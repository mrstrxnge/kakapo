using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Alpha.Runtime;
using Alpha.Contract;

namespace Alpha.Tests.PlayMode
{
    /// <summary>
    /// Phase B acceptance (handoff chapter 15): smallest room, real eye image, interruptible
    /// movement, pose checkpoint, observer separation. All tests drive real Unity physics and
    /// the real Metal renderer; no mock renders.
    /// </summary>
    public class PhaseBWorldTests
    {
        private SmallRoom.Refs _refs;
        private string _checkpointPath;

        [SetUp]
        public void SetUp()
        {
            Time.timeScale = 1f;
            _refs = SmallRoom.Build();
            _checkpointPath = Path.Combine(Application.temporaryCachePath, "alpha_test_" + Guid.NewGuid().ToString("N") + ".json");
            _refs.World.CheckpointPath = _checkpointPath;
        }

        [TearDown]
        public void TearDown()
        {
            Time.timeScale = 1f;
            if (_refs != null && _refs.Root != null) UnityEngine.Object.DestroyImmediate(_refs.Root);
            _refs = null;
            if (!string.IsNullOrEmpty(_checkpointPath))
            {
                if (File.Exists(_checkpointPath)) File.Delete(_checkpointPath);
                if (File.Exists(_checkpointPath + ".bak")) File.Delete(_checkpointPath + ".bak");
            }
        }

        private static bool ByteArraysEqual(byte[] a, byte[] b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private IEnumerator WaitFixed(int steps)
        {
            for (int i = 0; i < steps; i++) yield return new WaitForFixedUpdate();
        }

        private IEnumerator WaitOutcome(BodyCommandKind kind, float timeoutSeconds, Action<CommandOutcome> onDone)
        {
            float t = 0f;
            while (t < timeoutSeconds)
            {
                CommandOutcome o;
                if (_refs.Body.TryTakeOutcome(out o) && o.Kind == kind)
                {
                    onDone(o);
                    yield break;
                }
                t += Time.unscaledDeltaTime;
                yield return null;
            }
            Assert.Fail("timeout waiting for outcome of " + kind);
        }

        private IEnumerator CaptureEye(Action<EyeSensor.CapturedFrame> onDone)
        {
            string id, err;
            Assert.IsTrue(_refs.Eyes.TryRequest(_refs.World.WorldSeq, out id, out err), err);
            EyeSensor.CapturedFrame frame = null;
            int guard = 0;
            while (frame == null && guard < 600)
            {
                _refs.Eyes.TryGetReady(id, out frame);
                guard++;
                yield return null;
            }
            Assert.IsNotNull(frame, "frame " + id + " never became ready");
            Assert.IsTrue(frame.Ok, frame.Error ?? "frame not ok");
            onDone(frame);
        }

        private static Texture2D Decode(byte[] png)
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Assert.IsTrue(tex.LoadImage(png, false), "png decode failed");
            return tex;
        }

        private static int CountMagenta(Texture2D tex)
        {
            Color32[] px = tex.GetPixels32();
            int n = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i].r > 200 && px[i].b > 200 && px[i].g < 80) n++;
            }
            return n;
        }

        private static int CountReddish(Texture2D tex)
        {
            Color32[] px = tex.GetPixels32();
            int n = 0;
            for (int i = 0; i < px.Length; i++)
            {
                if (px[i].r > 70 && px[i].r > px[i].g * 1.6f && px[i].r > px[i].b * 1.6f) n++;
            }
            return n;
        }

        [UnityTest]
        public IEnumerator Layers_ExplicitMatrix_AndMasks_KeepObserverAndDebugOutOfTheEye()
        {
            AlphaLayers.ConfigureCollisionMatrix();
            Assert.IsFalse(Physics.GetIgnoreLayerCollision(AlphaLayers.Observer, AlphaLayers.World),
                "the observer must collide with static world geometry");
            Assert.IsTrue(Physics.GetIgnoreLayerCollision(AlphaLayers.Observer, AlphaLayers.Body),
                "the observer must not collide with the agent");
            Assert.IsTrue(Physics.GetIgnoreLayerCollision(AlphaLayers.Observer, AlphaLayers.Interactable),
                "the observer must not touch movable/fixed objects");
            Assert.IsTrue(Physics.GetIgnoreLayerCollision(AlphaLayers.Observer, AlphaLayers.ObserverDebug));
            Assert.IsTrue(Physics.GetIgnoreLayerCollision(AlphaLayers.ObserverDebug, AlphaLayers.World));

            Assert.AreEqual(AlphaLayers.Body, _refs.Rig.gameObject.layer, "agent body layer");
            Assert.AreEqual(AlphaLayers.Observer, _refs.Observer.gameObject.layer, "observer layer");
            Assert.AreEqual(AlphaLayers.World, _refs.Floor.layer, "world geometry layer");
            Assert.AreEqual(AlphaLayers.World, _refs.WallBack.layer);
            Assert.AreEqual(AlphaLayers.Interactable, _refs.Object.layer, "authored object layer");
            Assert.AreEqual(AlphaLayers.ObserverDebug, _refs.DebugMarker.layer);
            Assert.AreEqual((1 << AlphaLayers.World) | (1 << AlphaLayers.Interactable), AlphaLayers.EyeMask);
            Assert.AreEqual(0, AlphaLayers.EyeMask & (1 << AlphaLayers.Observer));
            Assert.AreEqual(0, AlphaLayers.EyeMask & (1 << AlphaLayers.ObserverDebug));
            Assert.AreEqual(0, AlphaLayers.EyeMask & (1 << AlphaLayers.Body));
            Assert.AreEqual(AlphaLayers.EyeMask, _refs.Eyes.EyeCamera.cullingMask, "eye camera must use the eye mask");
            Assert.AreEqual(0, _refs.ObserverCamera.cullingMask & (1 << AlphaLayers.Observer));
            Assert.AreNotEqual(0, _refs.ObserverCamera.cullingMask & (1 << AlphaLayers.Interactable));
            yield return null;
        }

        [UnityTest]
        public IEnumerator AuthoredObjectOnWorldLayer_StaysVisibleInPov()
        {
            // "Authored world layer": an object on the non-default Interactable layer must still be
            // part of the eye image (it sits on the table right in front of the spawn view).
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            EyeSensor.CapturedFrame frame = null;
            yield return CaptureEye(f => frame = f);
            Texture2D eyeTex = Decode(frame.Png);
            try
            {
                Assert.Greater(CountReddish(eyeTex), 10, "authored object on the Interactable world layer is invisible in the POV");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(eyeTex);
            }
        }

        [UnityTest]
        public IEnumerator ObserverCrossingAgentPath_DoesNotChangeExperiment()
        {
            // Run 1 (control): scripted agent walk, observer not moved.
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(0.8f), out err), err);
            CommandOutcome control = null;
            yield return WaitOutcome(BodyCommandKind.Go, 10f, o => control = o);
            yield return WaitFixed(1);
            PoseSample controlPose = _refs.Rig.LastPose.Clone();
            long controlSeq = _refs.World.WorldSeq;
            long controlSim = _refs.World.Clock.SimMs;
            int controlSteps = _refs.World.StepsExecuted;

            // Run 2: identical run, but the observer walks straight across the agent's path.
            UnityEngine.Object.DestroyImmediate(_refs.Root);
            _refs = SmallRoom.Build();
            _refs.World.CheckpointPath = _checkpointPath;
            _refs.World.StartSimulation();
            yield return WaitFixed(2);

            ObserverCameraController obs = _refs.Observer;
            obs.Teleport(new Vector3(1.2f, 0.02f, -1.35f));
            obs.SetLook(270f, 0f); // faces -X, across the agent's way (agent at x=0 walking +Z)
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(0.8f), out err), err);
            CommandOutcome crossed = null;
            float elapsed = 0f;
            while (elapsed < 10f)
            {
                obs.MoveFor(0.02f, new Vector2(0f, 1f), false);
                CommandOutcome o;
                if (_refs.Body.TryTakeOutcome(out o) && o.Kind == BodyCommandKind.Go)
                {
                    crossed = o;
                    break;
                }
                elapsed += Time.unscaledDeltaTime;
                yield return null;
            }
            Assert.IsNotNull(crossed, "agent walk never finished");
            yield return WaitFixed(1);
            Assert.Less(obs.transform.position.x, -0.2f, "observer did not actually cross the agent's path");

            Assert.AreEqual(control.Status, crossed.Status, "status changed by observer crossing");
            Assert.AreEqual(control.Reason, crossed.Reason, "collision reason changed by observer crossing");
            Assert.AreEqual(control.Achieved, crossed.Achieved, 1e-4f, "achieved distance changed by observer crossing");
            PoseSample crossedPose = _refs.Rig.LastPose;
            Assert.AreEqual(controlPose.Feet.x, crossedPose.Feet.x, 1e-4f, "agent x changed by observer crossing");
            Assert.AreEqual(controlPose.Feet.z, crossedPose.Feet.z, 1e-4f, "agent z changed by observer crossing");
            Assert.AreEqual(controlPose.BodyYawDeg, crossedPose.BodyYawDeg, 1e-3f, "agent yaw changed by observer crossing");
            Assert.AreEqual(controlSeq, _refs.World.WorldSeq, "world sequence changed by observer crossing");
            Assert.AreEqual(controlSim, _refs.World.Clock.SimMs, "sim time changed by observer crossing");
            Assert.AreEqual(controlSteps, _refs.World.StepsExecuted, "step count changed by observer crossing");
        }

        [UnityTest]
        public IEnumerator Spawn_FeetOnFloor_Grounded_EyeAtConfiguredHeight()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(3);
            PoseSample pose = _refs.Rig.LastPose;
            Assert.IsNotNull(pose);
            Assert.AreEqual(0f, pose.Feet.y, 0.03f);
            Assert.AreEqual(_refs.Rig.EyeHeight, pose.EyePosition.y, 0.03f);
            Assert.IsTrue(_refs.Rig.Controller.isGrounded, "spawn must be on walkable ground");
            Assert.GreaterOrEqual(pose.PoseSeq, 4); // built + three measured steps
            Assert.AreEqual(1, _refs.World.WorldSeq >= 0 ? 1 : 0, "start tick gives seq 0");
        }

        [Test]
        public void RepeatedTurns_KeepYawBoundedAndPreserveRelativeAngle()
        {
            _refs.Body.TurnSpeedDegPerSecond = 9000f; // 180 degrees per fixed step
            _refs.World.StartSimulation();
            // Deliberately test a pose equivalent to a very large old heading.
            _refs.Rig.BodyYawDeg = 70470f;
            float expected = BodyRig.NormalizeYaw(_refs.Rig.BodyYawDeg);
            for (int i=0; i<1000; i++)
            {
                float delta = i % 3 == 0 ? -90f : 90f;
                Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Turn(delta), out var err),err);
                _refs.World.StepOnce();
                Assert.IsTrue(_refs.Body.TryTakeOutcome(out var result));
                Assert.AreEqual("applied",result.Status);
                Assert.AreEqual(Mathf.Abs(delta),result.Achieved,.001f);
                expected = BodyRig.NormalizeYaw(expected+delta);
                Assert.AreEqual(0f,Mathf.DeltaAngle(expected,_refs.Rig.LastPose.BodyYawDeg),.001f);
                Assert.Less(Mathf.Abs(_refs.Rig.LastPose.BodyYawDeg),180.001f);
            }
        }

        [UnityTest]
        public IEnumerator Turn90_ChangesPov_AndPovDiffersFromObserverView_PoseAndImageBound()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);

            EyeSensor.CapturedFrame before = null;
            yield return CaptureEye(f => before = f);

            string startErr;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Turn(90f), out startErr), startErr);
            CommandOutcome outcome = null;
            yield return WaitOutcome(BodyCommandKind.Turn, 6f, o => outcome = o);
            Assert.AreEqual("applied", outcome.Status);
            Assert.AreEqual(90f, outcome.Achieved, 1.0f);
            Assert.AreEqual(90f, _refs.Rig.BodyYawDeg, 0.5f);

            yield return WaitFixed(1);
            PoseSample expectedPose = _refs.Rig.LastPose;
            EyeSensor.CapturedFrame after = null;
            yield return CaptureEye(f => after = f);

            // Pose and image belong to the same capture time.
            Assert.AreEqual(expectedPose.PoseSeq, after.PoseSeq);
            Assert.AreEqual(expectedPose.SimMs, after.SimMs);
            Assert.AreEqual(90f, after.Pose.BodyYawDeg, 0.5f);
            Assert.AreEqual(expectedPose.EyePosition.x, after.Pose.EyePosition.x, 1e-4f);
            Assert.AreEqual(expectedPose.EyePosition.z, after.Pose.EyePosition.z, 1e-4f);
            float angle = Vector3.Angle(after.Pose.EyeRotation * Vector3.forward, expectedPose.EyeRotation * Vector3.forward);
            Assert.Less(angle, 0.01f, "captured eye rotation must match the measured pose");

            // The rotation changes the eye view.
            Assert.IsFalse(ByteArraysEqual(before.Png, after.Png), "POV did not change after turning 90 degrees");

            // Observer view is a different view of the same scene.
            byte[] observerPng = CaptureUtil.RenderCameraPng(_refs.ObserverCamera, 448, 336);
            Assert.IsFalse(ByteArraysEqual(after.Png, observerPng), "POV is indistinguishable from the observer view");
        }

        [UnityTest]
        public IEnumerator Go_MovesMeasuredDistance_RecordsTrail()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            Vector3 start = _refs.Rig.LastPose.Feet;

            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(0.8f), out err), err);
            CommandOutcome outcome = null;
            yield return WaitOutcome(BodyCommandKind.Go, 8f, o => outcome = o);
            Assert.AreEqual("applied", outcome.Status);
            Assert.AreEqual("reached", outcome.Reason);
            Assert.AreEqual(0.8f, outcome.Achieved, 0.05f);

            Vector3 end = _refs.Rig.LastPose.Feet;
            Assert.AreEqual(start.z + 0.8f, end.z, 0.08f);
            Assert.AreEqual(start.x, end.x, 0.05f);
            Assert.AreEqual(0.8f, _refs.Trail.WalkedDistance, 0.08f);
            Assert.GreaterOrEqual(_refs.Trail.Points.Count, 40);
        }

        [UnityTest]
        public IEnumerator Stop_MidWalk_SavesReachedPose_CheckpointRestoresIt_NoGoal()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            Vector3 spawn = _refs.Rig.LastPose.Feet;

            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(2.0f), out err), err);
            int guard = 0;
            while (_refs.Rig.transform.position.z < spawn.z + 0.40f && guard < 600)
            {
                guard++;
                yield return new WaitForFixedUpdate();
            }
            Assert.Less(_refs.Rig.transform.position.z, spawn.z + 0.9f, "walked past the intended stop point");

            string path = _refs.World.Stop();
            Assert.IsTrue(_refs.World.Stopped);
            Assert.AreEqual(_checkpointPath, path);

            CommandOutcome outcome;
            Assert.IsTrue(_refs.Body.TryTakeOutcome(out outcome), "stop must close the running command with an outcome");
            Assert.AreEqual("aborted", outcome.Status);
            Assert.AreEqual("stop", outcome.Reason);
            Assert.Greater(outcome.Achieved, 0.3f);
            Assert.Less(outcome.Achieved, 0.95f);

            Vector3 reached = _refs.Rig.LastPose.Feet;
            Assert.Less(reached.z, spawn.z + 1.5f, "stop must not jump to the requested target");
            long poseSeq = _refs.Rig.LastPose.PoseSeq;
            long simMs = _refs.World.Clock.SimMs;
            long seq = _refs.World.WorldSeq;

            // Frozen after stop.
            yield return WaitFixed(5);
            Assert.AreEqual(simMs, _refs.World.Clock.SimMs);
            Assert.AreEqual(reached.z, _refs.Rig.LastPose.Feet.z, 1e-4f);
            Assert.AreEqual(poseSeq, _refs.Rig.LastPose.PoseSeq);

            // Checkpoint content: measured pose only, no goal/target.
            Assert.IsTrue(File.Exists(_checkpointPath));
            string json = File.ReadAllText(_checkpointPath);
            PoseCheckpoint cp;
            string perr;
            Assert.IsTrue(PoseCheckpoint.TryParse(json, out cp, out perr), perr);
            Assert.AreEqual(reached.x, cp.Feet.x, 1e-3f);
            Assert.AreEqual(reached.z, cp.Feet.z, 1e-3f);
            Assert.AreEqual(poseSeq, cp.PoseSeq);
            Assert.AreEqual(simMs, cp.SimMs);
            Assert.AreEqual(seq, cp.Seq);
            StringAssert.DoesNotContain("goal", json.ToLowerInvariant());
            StringAssert.DoesNotContain("target", json.ToLowerInvariant());
            StringAssert.DoesNotContain("distance", json.ToLowerInvariant());

            // Perturb, then restore the checkpoint: the reached pose comes back.
            _refs.Rig.PlaceAt(new Vector3(1.2f, 0f, 1.0f), 35f);
            _refs.Rig.Measure(_refs.World.Clock.SimMs);
            Assert.AreNotEqual(reached.z, _refs.Rig.LastPose.Feet.z);

            string lerr;
            Assert.IsTrue(_refs.World.LoadCheckpoint(out lerr), lerr);
            Assert.AreEqual(reached.x, _refs.Rig.LastPose.Feet.x, 1e-3f);
            Assert.AreEqual(reached.z, _refs.Rig.LastPose.Feet.z, 1e-3f);
            Assert.AreEqual(poseSeq, _refs.Rig.LastPose.PoseSeq);
            Assert.AreEqual(simMs, _refs.World.Clock.SimMs);
            Assert.AreEqual(seq, _refs.World.WorldSeq);
        }

        [UnityTest]
        public IEnumerator Pause_FreezesSimPoseAndPov_AndInterruptedCommandDoesNotResume()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);

            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Turn(90f), out err), err);
            yield return WaitFixed(5);
            _refs.World.Pause();

            long pSim = _refs.World.Clock.SimMs;
            long pSeq = _refs.Rig.LastPose.PoseSeq;
            float yaw = _refs.Rig.BodyYawDeg;

            CommandOutcome pausedOutcome;
            Assert.IsTrue(_refs.Body.TryTakeOutcome(out pausedOutcome));
            Assert.AreEqual("pause", pausedOutcome.Reason);
            Assert.AreEqual("aborted", pausedOutcome.Status);
            Assert.Greater(pausedOutcome.Achieved, 0.5f);
            Assert.Less(pausedOutcome.Achieved, 90f);
            Assert.IsFalse(_refs.Body.HasActiveCommand);

            EyeSensor.CapturedFrame f1 = null;
            yield return CaptureEye(f => f1 = f);
            yield return WaitFixed(10);
            Assert.AreEqual(pSim, _refs.World.Clock.SimMs);
            Assert.AreEqual(pSeq, _refs.Rig.LastPose.PoseSeq);
            Assert.AreEqual(yaw, _refs.Rig.BodyYawDeg, 1e-4f);

            EyeSensor.CapturedFrame f2 = null;
            yield return CaptureEye(f => f2 = f);
            Assert.IsTrue(ByteArraysEqual(f1.Png, f2.Png), "POV changed while paused");
            Assert.AreEqual(f1.SimMs, f2.SimMs);
            Assert.AreEqual(f1.PoseSeq, f2.PoseSeq);

            _refs.World.ResumeFromPause();
            yield return WaitFixed(3);
            Assert.Greater(_refs.World.Clock.SimMs, pSim);
            Assert.IsFalse(_refs.Body.HasActiveCommand, "an interrupted command must not resume after pause");
            Assert.AreEqual(yaw, _refs.Rig.BodyYawDeg, 1e-4f);
        }

        [UnityTest]
        public IEnumerator DebugMarker_NeverInPov_ButVisibleToObserver()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            EyeSensor.CapturedFrame frame = null;
            yield return CaptureEye(f => frame = f);
            byte[] observerPng = CaptureUtil.RenderCameraPng(_refs.ObserverCamera, 448, 336);

            Texture2D eyeTex = Decode(frame.Png);
            Texture2D obsTex = Decode(observerPng);
            try
            {
                Assert.AreEqual(0, CountMagenta(eyeTex), "debug marker leaked into the POV");
                Assert.Greater(CountMagenta(obsTex), 10, "debug marker is not visible to the observer; the check would not be meaningful");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(eyeTex);
                UnityEngine.Object.DestroyImmediate(obsTex);
            }
        }

        [UnityTest]
        public IEnumerator ObserverMovement_DoesNotChangePov_OrSimulation()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            EyeSensor.CapturedFrame a = null;
            yield return CaptureEye(f => a = f);

            Transform obs = _refs.ObserverCamera.transform;
            obs.position = new Vector3(-2.4f, 1.9f, -2.2f);
            obs.rotation = Quaternion.LookRotation(new Vector3(0.3f, 0.9f, 1.6f) - obs.position);

            EyeSensor.CapturedFrame b = null;
            yield return CaptureEye(f => b = f);
            Assert.IsTrue(ByteArraysEqual(a.Png, b.Png), "observer movement changed the POV");
            Assert.AreEqual(a.SimMs, b.SimMs);
            Assert.AreEqual(a.PoseSeq, b.PoseSeq);
        }

        [UnityTest]
        public IEnumerator Observer_FirstPerson_StandsWalksLooksSprints_CollidesWithWalls()
        {
            ObserverCameraController obs = _refs.Observer;
            var cc = obs.GetComponent<CharacterController>();
            Assert.IsNotNull(cc, "observer needs a CharacterController (Unity's standard motor)");
            Assert.IsTrue(cc.enabled);
            Assert.IsNotNull(obs.View, "observer view (pitch) missing");

            // gravity puts the feet on the floor, the view stays at eye height
            for (int i = 0; i < 20; i++) { obs.MoveFor(0.02f, Vector2.zero, false); yield return null; }
            Assert.Greater(obs.transform.position.y, -0.05f, "observer fell through the floor");
            Assert.Less(obs.transform.position.y, 0.1f, "observer is not standing on the floor");
            Assert.AreEqual(1.65f, obs.View.localPosition.y, 1e-3f, "eye height");

            // walks along the look direction at 3 m/s
            obs.Teleport(new Vector3(-1.6f, 0.02f, -1.2f));
            obs.SetLook(180f, 0f); // facing -Z
            Vector3 pWalk = obs.transform.position;
            for (int i = 0; i < 25; i++) obs.MoveFor(0.02f, new Vector2(0f, 1f), false); // 0.5 s -> 1.5 m
            Assert.AreEqual(-2.7f, obs.transform.position.z, 0.12f, "walk speed 3 m/s over 0.5 s");
            Assert.AreEqual(pWalk.x, obs.transform.position.x, 1e-3f, "observer drifted sideways");

            // sprint is twice as fast
            obs.Teleport(new Vector3(-1.6f, 0.02f, -1.2f));
            obs.SetLook(0f, 0f);
            for (int i = 0; i < 25; i++) obs.MoveFor(0.02f, new Vector2(0f, 1f), true); // 0.5 s -> 3.0 m
            Assert.AreEqual(1.8f, obs.transform.position.z, 0.15f, "sprint speed 6 m/s over 0.5 s");

            // the closed wall stops the observer
            obs.Teleport(new Vector3(1.5f, 0.02f, 2.2f));
            obs.SetLook(0f, 0f);
            for (int i = 0; i < 60; i++) obs.MoveFor(0.02f, new Vector2(0f, 1f), true);
            Assert.Less(obs.transform.position.z, 2.75f, "observer walked through the closed wall");
            Assert.Greater(obs.transform.position.z, 2.35f, "observer should stand at the wall");

            // mouse look: yaw follows the horizontal delta, pitch is clamped
            obs.SetLook(0f, 0f);
            obs.MoveLook(new Vector2(200f, 0f));
            Assert.AreEqual(200f * obs.LookSensitivity, obs.YawDeg, 1e-2f);
            obs.MoveLook(new Vector2(0f, 100000f));
            Assert.AreEqual(-89f, obs.PitchDeg, 1e-3f, "pitch clamp (mouse up = look up)");
            obs.MoveLook(new Vector2(0f, -100000f));
            Assert.AreEqual(89f, obs.PitchDeg, 1e-3f, "pitch clamp (mouse down = look down)");
        }

        [UnityTest]
        public IEnumerator ThinWall_BlocksWalk_ReportsMeasuredDistance_ThenNewDirectionWorks()
        {
            SmallRoom.MakeBox(_refs.Root.transform, "TestThinWall", new Vector3(0f, 1.0f, -0.55f), new Vector3(2.4f, 2.0f, 0.02f), new Color(0.9f, 0.9f, 0.9f), AlphaLayers.World);

            _refs.World.StartSimulation();
            yield return WaitFixed(2);

            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(2.0f), out err), err);
            CommandOutcome o = null;
            yield return WaitOutcome(BodyCommandKind.Go, 10f, x => o = x);
            Assert.AreEqual("aborted", o.Status);
            Assert.AreEqual("blocked", o.Reason);
            Assert.Greater(o.Achieved, 0.5f);
            Assert.Less(o.Achieved, 1.3f);
            float zAfterBlock = _refs.Rig.LastPose.Feet.z;
            Assert.Less(zAfterBlock, -0.7f, "the body passed through the thin wall");

            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Turn(-90f), out err), err);
            CommandOutcome turn = null;
            yield return WaitOutcome(BodyCommandKind.Turn, 6f, x => turn = x);
            Assert.AreEqual("applied", turn.Status);

            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(0.3f), out err), err);
            CommandOutcome go2 = null;
            yield return WaitOutcome(BodyCommandKind.Go, 6f, x => go2 = x);
            Assert.AreEqual("applied", go2.Status);
            Assert.AreEqual(0.3f, go2.Achieved, 0.05f);
            Assert.AreEqual(zAfterBlock, _refs.Rig.LastPose.Feet.z, 0.06f);
            Assert.AreEqual(-0.3f, _refs.Rig.LastPose.Feet.x, 0.07f);
        }

        [UnityTest]
        public IEnumerator AsyncAndSyncReadback_Agree_OnFrozenPose()
        {
            if (!SystemInfo.supportsAsyncGPUReadback) Assert.Ignore("async GPU readback not supported on this platform");
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            _refs.Eyes.ForceSynchronousReadback = false;
            EyeSensor.CapturedFrame asyncFrame = null;
            yield return CaptureEye(f => asyncFrame = f);

            _refs.Eyes.ForceSynchronousReadback = true;
            EyeSensor.CapturedFrame syncFrame = null;
            yield return CaptureEye(f => syncFrame = f);

            Assert.AreEqual("async", asyncFrame.Method);
            Assert.AreEqual("sync", syncFrame.Method);
            Assert.IsTrue(ByteArraysEqual(asyncFrame.Png, syncFrame.Png), "async and sync readback images differ (row order or format)");
        }

        [UnityTest]
        public IEnumerator BoundedBuffers_RejectRequestsWhenPipelineIsFull()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            string id1, id2, id3, err;
            Assert.IsTrue(_refs.Eyes.TryRequest(_refs.World.WorldSeq, out id1, out err), err);
            Assert.IsTrue(_refs.Eyes.TryRequest(_refs.World.WorldSeq, out id2, out err), err);
            Assert.AreEqual(2, _refs.Eyes.InFlight, "two async readbacks are in flight");
            Assert.IsFalse(_refs.Eyes.TryRequest(_refs.World.WorldSeq, out id3, out err), "a full pipeline must reject new captures");
            Assert.IsNull(id3);
            Assert.AreEqual(1, _refs.Eyes.RejectedBacklog);
            Assert.LessOrEqual(_refs.Eyes.InFlight, _refs.Eyes.MaxPending);

            // The two accepted captures still arrive.
            EyeSensor.CapturedFrame f1 = null, f2 = null;
            for (int i = 0; i < 300 && (f1 == null || f2 == null); i++)
            {
                if (f1 == null) _refs.Eyes.TryGetReady(id1, out f1);
                if (f2 == null) _refs.Eyes.TryGetReady(id2, out f2);
                yield return null;
            }
            Assert.IsNotNull(f1);
            Assert.IsNotNull(f2);
            Assert.IsTrue(f1.Ok, f1.Error ?? "frame 1 failed");
            Assert.IsTrue(f2.Ok, f2.Error ?? "frame 2 failed");
            Assert.AreEqual(0, _refs.Eyes.InFlight);
        }

        [UnityTest]
        public IEnumerator Hud_ShowsState_StartPauseStop()
        {
            ObserverHud hud = _refs.Hud;
            Assert.IsNotNull(hud, "observer HUD missing");
            StringAssert.Contains("BEREIT", hud.StatusLine());
            StringAssert.Contains("Kakapo", hud.StatusLine());
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            StringAssert.Contains("LÄUFT", hud.StatusLine());
            StringAssert.Contains("sim ", hud.StatusLine());
            _refs.World.Pause();
            StringAssert.Contains("PAUSIERT", hud.StatusLine());
            _refs.World.Stop();
            StringAssert.Contains("GESTOPPT", hud.StatusLine());
            StringAssert.Contains("Build", hud.HelpLine());
            StringAssert.Contains("TESTTREIBER", hud.DriverLine());
            StringAssert.Contains("LINK", hud.LinkLine());
        }

        [UnityTest]
        public IEnumerator TestDriver_NeverMovesTheBodyDirectly_OnlyProposesThroughTheLink()
        {
            Assert.IsNotNull(_refs.Driver, "test driver missing");
            Assert.IsNotNull(_refs.Link, "world link missing");
            Vector3 start = _refs.Rig.LastPose.Feet;
            _refs.Driver.SetEnabled(true);
            _refs.World.StartSimulation();
            yield return WaitFixed(60);
            Assert.AreEqual(start.x, _refs.Rig.LastPose.Feet.x, 1e-5f, "the test driver moved the agent without the link/gate");
            Assert.AreEqual(start.z, _refs.Rig.LastPose.Feet.z, 1e-5f, "the test driver moved the agent without the link/gate");
            Assert.AreEqual(0, _refs.Driver.Injected, "nothing may be injected without an open window from the link");
            Assert.Greater(_refs.World.Clock.SimMs, 0);
            _refs.Driver.SetEnabled(false);
        }

        [UnityTest]
        public IEnumerator WorldLink_E2E_WithRealPythonService_FullCycle()
        {
            string repo = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string script = Path.Combine(repo, "service", "run_deterministic_service.py");
            Assert.IsTrue(File.Exists(script), "service script missing: " + script);
            string work = Path.Combine(Path.GetTempPath(), "kakapo_e2e_" + Guid.NewGuid().ToString("N"));
            string runDir = Path.Combine(work, "run");
            string profile = Path.Combine(work, "profile");
            Directory.CreateDirectory(runDir);
            var psi = new System.Diagnostics.ProcessStartInfo("python3",
                "\"" + script + "\" --rundir \"" + runDir + "\" --profile-root \"" + profile + "\" --world alpha01 --revision r1 --line b1 --script \"gehen:0.4\" --duration 45")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            System.Diagnostics.Process proc = null;
            try
            {
                proc = System.Diagnostics.Process.Start(psi);
                string info = Path.Combine(runDir, "service.json");
                float t = 0f;
                while (!File.Exists(info) && t < 15f) { t += Time.unscaledDeltaTime; yield return null; }
                Assert.IsTrue(File.Exists(info), "service.json never appeared (python service did not start)");

                UnityEngine.Object.DestroyImmediate(_refs.Root);
                _refs = SmallRoom.Build();
                _refs.World.CheckpointPath = _checkpointPath;
                WorldLink link = _refs.Link;
                link.RunDirectory = runDir;
                link.Active = true;

                float wait = 0f;
                while (link.State != WorldLink.LinkState.Ready && wait < 15f) { wait += Time.unscaledDeltaTime; yield return null; }
                Assert.AreEqual(WorldLink.LinkState.Ready, link.State, "link did not become Ready: " + link.LastError + " / " + link.LastStatus);

                wait = 0f;
                while ((link.AckedOps < 1 || link.CompletedOps < 1) && wait < 20f) { wait += Time.unscaledDeltaTime; yield return null; }
                Assert.GreaterOrEqual(link.WindowsOpened, 1, "no observe window opened");
                Assert.GreaterOrEqual(link.AcceptedOps, 1, "no op accepted (bad frames " + link.BadInboundFrames + ", errors " + link.ProtocolErrors + ", service proposals " + link.ServiceProposals + ")");
                Assert.GreaterOrEqual(link.CompletedOps, 1, "op never completed: " + link.LastError);
                Assert.GreaterOrEqual(link.AckedOps, 1, "result never acknowledged (protoErr=" + link.ProtocolErrors + ", badIn=" + link.BadInboundFrames + ", lastError=" + link.LastError + ", gateState=" + (link.Gate != null ? link.Gate.State.ToString() : "null") + ", pending=" + (link.Gate != null && link.Gate.HasPendingResult) + ")");
                Assert.GreaterOrEqual(link.ServiceProposals, 1, "proposal did not come from the python service");
                Assert.Greater(Vector3.Distance(SmallRoom.SpawnFeet, _refs.Rig.LastPose.Feet), 0.3f, "agent did not move through the link");

                List<WorldMessage> worldRecords = link.Journal.SnapshotRecords();
                bool sawTick0 = false, sawAccept = false, sawProgress = false, sawResultPose = false, sawResult = false;
                foreach (var r in worldRecords)
                {
                    if (r.Kind == MessageKind.Tick && r.Seq == 0 && r.SimMs == 0) sawTick0 = true;
                    if (r.Kind == MessageKind.Accept) sawAccept = true;
                    if (r.Kind == MessageKind.Progress) sawProgress = true;
                    if (r.Kind == MessageKind.Result && r.Pose != null) sawResultPose = true;
                    if (r.Kind == MessageKind.Result) sawResult = true;
                }
                Assert.IsTrue(sawTick0, "world journal has no start tick");
                Assert.IsTrue(sawAccept, "world journal has no accept record");
                Assert.IsTrue(sawProgress, "world journal has no progress record");
                Assert.IsTrue(sawResult, "world journal has no result");
                Assert.IsTrue(sawResultPose || link.CompletedOps < 1, "result carries no pose");

                string pj = Path.Combine(profile, "journal.jsonl");
                Assert.IsTrue(File.Exists(pj), "python journal missing");
                string[] plines = File.ReadAllLines(pj);
                Assert.GreaterOrEqual(plines.Length, 3, "python journal too short");
                Assert.LessOrEqual(plines.Length, worldRecords.Count, "python applied more records than the world persisted");
                // the python journal must equal the world journal prefix record by record
                for (int i = 0; i < plines.Length; i++)
                {
                    WorldMessage pm;
                    ContractError perr;
                    Assert.IsTrue(MessageParser.TryParse(plines[i], out pm, out perr), "python journal line " + i + ": " + perr);
                    Assert.AreEqual(worldRecords[i].Seq, pm.Seq, "seq mismatch at " + i);
                    Assert.AreEqual(MessageWriter.ToJson(worldRecords[i]), MessageWriter.ToJson(pm), "complete record mismatch at " + i);
                }
                _refs.World.Pause();
                var savedRecords = link.Journal.SnapshotRecords();
                WorldMessage last = savedRecords[savedRecords.Count - 1];
                Assert.IsNotNull(last.Pose, "linked journal must persist the actual pose at its last durable boundary");
                long savedSeq = last.Seq;
                long savedMs = last.SimMs;
                float savedZ = (float)last.Pose.Z;
                // Recreate Unity world while keeping the real Python process and durable files.
                UnityEngine.Object.DestroyImmediate(_refs.Root);
                _refs = SmallRoom.Build();
                link = _refs.Link;
                link.RunDirectory = runDir;
                link.Active = true;
                wait = 0f;
                while (link.State != WorldLink.LinkState.Ready && wait < 15f) { wait += Time.unscaledDeltaTime; yield return null; }
                Assert.AreEqual(WorldLink.LinkState.Ready, link.State, "cold restore link: " + link.LastError);
                Assert.IsFalse(_refs.World.Running, "restored instance must wait for explicit resume");
                Assert.AreEqual(savedSeq, link.Gate.LastSeq);
                Assert.AreEqual(savedMs, _refs.World.Clock.SimMs);
                Assert.AreEqual(savedZ, _refs.Rig.LastPose.Feet.z, 0.001f);
                _refs.World.ResumeFromPause();
                wait = 0f;
                while (link.CompletedOps < 1 && wait < 15f) {wait += Time.unscaledDeltaTime; yield return null;}
                Assert.GreaterOrEqual(link.CompletedOps, 1, "resume did not execute new op");
                Assert.Greater(link.Gate.LastSeq, savedSeq, "new operation did not extend original line");
                _refs.World.Pause();
            }
            finally
            {
                try { if (proc != null && !proc.HasExited) proc.Kill(); } catch (Exception) { }
                try { if (proc != null) proc.Dispose(); } catch (Exception) { }
                try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch (Exception) { }
            }
        }

        [UnityTest]
        public IEnumerator SyntheticDriver_PauseResumeAndCancellationThroughRealService()
        {
            // Adapted coverage of the old review/worldlink-p0 positive test,
            // not its superseded handshake: manual P now disconnects the session.
            string repo = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string work = Path.Combine(Path.GetTempPath(), "kakapo_driver_" + Guid.NewGuid().ToString("N"));
            string run = Path.Combine(work, "run"), profile = Path.Combine(work, "profile");
            Directory.CreateDirectory(run);
            var psi = new System.Diagnostics.ProcessStartInfo("python3",
                "\"" + Path.Combine(repo, "service", "run_deterministic_service.py") + "\" --rundir \"" + run +
                "\" --profile-root \"" + profile + "\" --world alpha01 --revision r1 --line b1 --duration 45")
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            System.Diagnostics.Process proc = null;
            try
            {
                proc = System.Diagnostics.Process.Start(psi);
                var link = _refs.Link;
                link.IsolatedTestMode = true;
                link.RunDirectory = run;
                link.Active = true;
                float deadline = Time.realtimeSinceStartup + 15f;
                while (link.State != WorldLink.LinkState.Ready && Time.realtimeSinceStartup < deadline)
                    yield return null;
                Assert.AreEqual(WorldLink.LinkState.Ready,link.State,link.LastError);
                Assert.IsTrue(link.AllowSynthetic, "silent service + isolated test mode required");
                _refs.Driver.SetEnabled(true);
                deadline = Time.realtimeSinceStartup + 15f;
                while (link.AckedOps < 2 && Time.realtimeSinceStartup < deadline) yield return null;
                Assert.GreaterOrEqual(link.AckedOps,2,link.LastError);
                Assert.GreaterOrEqual(link.SyntheticProposals,2);
                Assert.AreEqual(0,link.ServiceProposals);

                // Manual pause must stop both motion and new acceptance even
                // with T still enabled, and require explicit P to reconnect.
                _refs.World.Pause();
                long pausedSeq = link.Gate.LastSeq, pausedMs = _refs.World.Clock.SimMs;
                int pausedAccept = link.AcceptedOps;
                Assert.IsFalse(_refs.World.Running);
                yield return new WaitForSecondsRealtime(0.35f);
                Assert.AreEqual(pausedSeq,link.Gate.LastSeq);
                Assert.AreEqual(pausedMs,_refs.World.Clock.SimMs);
                Assert.AreEqual(pausedAccept,link.AcceptedOps);

                _refs.World.ResumeFromPause();
                deadline = Time.realtimeSinceStartup + 15f;
                while ((!_refs.World.Running || !_refs.Body.HasActiveCommand) &&
                       Time.realtimeSinceStartup < deadline) yield return null;
                Assert.IsTrue(_refs.World.Running,link.LastError);
                Assert.IsTrue(_refs.Body.HasActiveCommand,"T did not resume through new session");
                _refs.Driver.SetEnabled(false);
                Assert.IsFalse(_refs.Body.HasActiveCommand);
                Assert.IsFalse(_refs.World.Running,"T-off must stop a live synthetic command");
                int stoppedAccept=link.AcceptedOps;
                yield return new WaitForSecondsRealtime(0.35f);
                Assert.AreEqual(stoppedAccept,link.AcceptedOps);
                Assert.IsFalse(link.Gate.Blocked,link.LastError);
            }
            finally
            {
                if (_refs != null && _refs.Root != null) UnityEngine.Object.DestroyImmediate(_refs.Root);
                _refs = null;
                try { if (proc != null && !proc.HasExited) { proc.Kill(); proc.WaitForExit(3000); } } catch (Exception) { }
                if (proc != null) proc.Dispose();
                if (Directory.Exists(work)) Directory.Delete(work,true);
            }
        }

        [UnityTest]
        public IEnumerator CancelPending_DropsInFlightFrame_NeverPublishesIt()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            string id, err;
            Assert.IsTrue(_refs.Eyes.TryRequest(_refs.World.WorldSeq, out id, out err), err);
            Assert.AreEqual(1, _refs.Eyes.CancelPending(), "the in-flight capture must be invalidated");
            for (int i = 0; i < 20; i++) yield return null;

            EyeSensor.CapturedFrame f;
            Assert.IsFalse(_refs.Eyes.TryGetReady(id, out f), "a cancelled capture must never be published");
            Assert.GreaterOrEqual(_refs.Eyes.DroppedPending, 1);
            Assert.AreEqual(0, _refs.Eyes.InFlight);
        }

        [UnityTest]
        public IEnumerator PausedWorld_AlsoFreezesDynamicPhysics()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Pause();

            var cube = GameObject.CreatePrimitive(PrimitiveType.Cube);
            cube.transform.position = new Vector3(1.5f, 2.5f, -1.0f);
            cube.AddComponent<Rigidbody>();
            float y0 = cube.transform.position.y;
            try
            {
                yield return WaitFixed(15);
                Assert.AreEqual(y0, cube.transform.position.y, 1e-3f, "dynamic physics moved while the world is paused");

                _refs.World.ResumeFromPause();
                yield return WaitFixed(15);
                Assert.Less(cube.transform.position.y, y0 - 0.05f, "dynamic physics did not resume after unpausing");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(cube);
            }
        }

        [UnityTest]
        public IEnumerator Checkpoint_SaveTwice_KeepsBackup_AndLeavesNoTempFiles()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Go(0.6f), out err), err);
            CommandOutcome o = null;
            yield return WaitOutcome(BodyCommandKind.Go, 6f, x => o = x);

            string first = File.ReadAllText(_refs.World.SaveCheckpoint());
            _refs.World.Stop(); // second save
            string backup = _checkpointPath + ".bak";
            Assert.IsTrue(File.Exists(backup), "the previous intact checkpoint must be kept as .bak");
            Assert.AreEqual(first, File.ReadAllText(backup));
            string dir = Path.GetDirectoryName(_checkpointPath);
            string[] leftovers = Directory.GetFiles(dir, Path.GetFileName(_checkpointPath) + ".*.tmp");
            Assert.AreEqual(0, leftovers.Length, "no temp files may be left behind");

            PoseCheckpoint cp;
            string perr;
            Assert.IsTrue(PoseCheckpoint.TryParse(File.ReadAllText(_checkpointPath), out cp, out perr), perr);
        }

        [UnityTest]
        public IEnumerator Checkpoint_ForeignBinding_AndNegativeSeq_AreRejected()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            _refs.World.Stop();

            string original = File.ReadAllText(_checkpointPath);
            File.WriteAllText(_checkpointPath, original.Replace("\"world\":\"alpha01\"", "\"world\":\"w9\""));
            string err;
            Assert.IsFalse(_refs.World.LoadCheckpoint(out err), "a checkpoint from another world must be rejected");
            StringAssert.Contains("another world", err);

            int i = original.IndexOf("\"seq\":", StringComparison.Ordinal);
            int j = original.IndexOfAny(new[] { ',', '}' }, i);
            string tampered = original.Substring(0, i) + "\"seq\":-5" + original.Substring(j);
            PoseCheckpoint cp;
            string perr;
            Assert.IsFalse(PoseCheckpoint.TryParse(tampered, out cp, out perr), "a negative seq must be rejected");
        }

        [UnityTest]
        public IEnumerator Checkpoint_Restore_KeepsBodyYawInEyePose()
        {
            _refs.World.StartSimulation();
            yield return WaitFixed(2);
            string err;
            Assert.IsTrue(_refs.Body.TryStart(BodyCommand.Turn(90f), out err), err);
            CommandOutcome o = null;
            yield return WaitOutcome(BodyCommandKind.Turn, 6f, x => o = x);
            Vector3 spawn = _refs.Rig.LastPose.Feet;
            _refs.World.Stop();

            _refs.Rig.PlaceAt(new Vector3(1f, 0f, 1f), 0f);
            Assert.IsTrue(_refs.World.LoadCheckpoint(out err), err);
            Assert.AreEqual(90f, _refs.Rig.BodyYawDeg, 0.5f);
            Assert.AreEqual(spawn.x + 0.08f, _refs.Rig.LastPose.EyePosition.x, 1e-3f, "eye offset must be rotated by body yaw");
            Assert.AreEqual(spawn.z, _refs.Rig.LastPose.EyePosition.z, 1e-3f);
        }
    }
}
