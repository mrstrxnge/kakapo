using System.Collections.Generic;
using UnityEngine.TestTools;
using System.Collections;
using Alpha.Contract;
using Alpha.Runtime;
using NUnit.Framework;
using UnityEngine;

namespace Alpha.Tests.PlayMode
{
    public sealed class PhaseCInteractionTests
    {
        private SmallRoom.Refs room;
        private SingleCubeInteraction adapter;
        [SetUp] public void Setup()
        {
            room = SmallRoom.Build(true);
            adapter = (SingleCubeInteraction)room.Body.Interaction;
        }
        [TearDown] public void Cleanup()
        {
            if (room != null && room.Root != null) Object.DestroyImmediate(room.Root);
        }

        private void Aim(Vector3 feet, Vector3 target)
        {
            room.Rig.PlaceAt(feet, 0f);
            var d = target - room.Rig.Eye.position;
            room.Rig.HeadYawDeg = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
            room.Rig.HeadPitchDeg = Mathf.Clamp(Mathf.Atan2(d.y, new Vector2(d.x, d.z).magnitude) * Mathf.Rad2Deg, -45f, 45f);
            room.Rig.Measure(room.World.Clock.SimMs);
            Physics.SyncTransforms();
        }
        private CommandOutcome Interact()
        {
            Assert.IsTrue(room.Body.TryStart(BodyCommand.Interact(), out var err), err);
            room.World.StepOnce();
            Assert.IsTrue(room.Body.TryTakeOutcome(out var result));
            return result;
        }
        private void Pickup()
        {
            Aim(new Vector3(0, 0, 1.15f), adapter.InitialPosition);
            var result = Interact();
            Assert.AreEqual("applied", result.Status);
            Assert.AreEqual(true, result.Contact);
            Assert.IsTrue(adapter.Held);
        }

        [Test] public void DistantOrWrongGazeHasNoEffect()
        {
            var initial = adapter.Movable.transform.position;
            Assert.AreEqual("no_effect", Interact().Status);
            Aim(new Vector3(0, 0, 1.15f), new Vector3(0, 1.6f, -5));
            Assert.AreEqual("no_effect", Interact().Status);
            Assert.AreEqual(initial, adapter.Movable.transform.position);
            Assert.IsFalse(adapter.Held);
        }

        [Test] public void FixedComparisonHasContactButNoEffect()
        {
            Aim(new Vector3(0.35f, 0, 1.15f), adapter.FixedComparison.transform.position);
            var result = Interact();
            Assert.AreEqual("no_effect", result.Status);
            Assert.AreEqual(true, result.Contact);
            Assert.IsFalse(adapter.Held);
        }

        [Test] public void PickupCarryTurnWalkAndPlace()
        {
            Pickup();
            Assert.AreEqual(room.Rig.transform, adapter.Movable.transform.parent);
            Assert.IsFalse(adapter.Movable.enabled);
            Assert.IsTrue(adapter.TrySense(out var sensed, out var error), error);
            Assert.AreEqual("present", sensed.Load);
            // Real turn motor, not a teleport.
            Assert.IsTrue(room.Body.TryStart(BodyCommand.Turn(180), out error), error);
            for (int i = 0; i < 120 && room.Body.HasActiveCommand; i++) room.World.StepOnce();
            Assert.IsTrue(room.Body.TryTakeOutcome(out var turn));
            Assert.AreEqual("applied", turn.Status);
            Assert.IsTrue(room.Body.TryStart(BodyCommand.Go(0.4f), out error), error);
            for (int i = 0; i < 60 && room.Body.HasActiveCommand; i++) room.World.StepOnce();
            Assert.IsTrue(room.Body.TryTakeOutcome(out var walk));
            Assert.AreEqual("applied", walk.Status);
            Assert.Less(Vector3.Distance(adapter.Movable.transform.position, room.Rig.transform.TransformPoint(SingleCubeInteraction.CarryLocal)), 0.001f);
            var expected = SingleCubeInteraction.PlacementPoint(room.Rig.transform.position, room.Rig.BodyYawDeg);
            Assert.AreEqual("applied", Interact().Status);
            Assert.IsFalse(adapter.Held);
            Assert.IsTrue(adapter.Movable.enabled);
            Assert.Less(Vector3.Distance(expected, adapter.Movable.transform.position), 0.001f);
            Assert.IsTrue(adapter.TrySense(out sensed, out error), error);
            Assert.AreEqual("none", sensed.Load);
            // The very same dropped object remains a real visible reachable object.
            Assert.AreEqual("applied", Interact().Status);
            Assert.IsTrue(adapter.Held);
        }

        [Test] public void UnsupportedOrOccupiedDestinationKeepsLoad()
        {
            Pickup();
            // The table is in the placement volume, add a real blocking collider.
            var point = SingleCubeInteraction.PlacementPoint(room.Rig.transform.position, room.Rig.BodyYawDeg);
            SmallRoom.MakeBox(room.Root.transform, "Block", point, Vector3.one * 0.2f, Color.gray, AlphaLayers.World);
            Physics.SyncTransforms();
            Assert.AreEqual("no_effect", Interact().Status);
            Assert.IsTrue(adapter.Held);
        }

        [Test] public void OcclusionPreventsPickup()
        {
            Aim(new Vector3(0, 0, 1.15f), adapter.InitialPosition);
            var mid = (room.Rig.Eye.position + adapter.InitialPosition)*0.5f;
            SmallRoom.MakeBox(room.Root.transform, "Occluder", mid, Vector3.one * 0.4f, Color.gray, AlphaLayers.World);
            Physics.SyncTransforms();
            Assert.AreEqual("no_effect", Interact().Status);
            Assert.IsFalse(adapter.Held);
        }

        private Texture2D Capture()
        {
            room.Eyes.ForceSynchronousReadback = true;
            Assert.IsTrue(room.Eyes.TryRequest(room.World.WorldSeq, out var id, out var err), err);
            Assert.IsTrue(room.Eyes.TryGetReady(id, out var frame));
            Assert.IsTrue(frame.Ok, frame.Error);
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            Assert.IsTrue(tex.LoadImage(frame.Png));
            return tex;
        }

        private int RedNear(Texture2D tex, Vector3 position)
        {
            Vector3 view = room.Rig.EyeCamera.WorldToViewportPoint(position);
            int cx = Mathf.RoundToInt(view.x * tex.width), cy = Mathf.RoundToInt(view.y * tex.height);
            int count = 0;
            for (int y = Mathf.Max(0, cy-14); y < Mathf.Min(tex.height, cy+15); y++)
            for (int x = Mathf.Max(0, cx-14); x < Mathf.Min(tex.width, cx+15); x++)
            {
                var pixel = tex.GetPixel(x, y);
                if (pixel.r > 0.22f && pixel.r > 1.6f * pixel.g && pixel.r > 1.6f * pixel.b) count++;
            }
            return count;
        }

        [UnityTest] public IEnumerator ActualPovShowsPickupInsteadOfAnUnchangedObject()
        {
            Aim(new Vector3(0, 0, 1.15f), adapter.InitialPosition);
            yield return null;
            var before = Capture();
            var originalRed = RedNear(before, adapter.InitialPosition);
            Object.DestroyImmediate(before);
            Assert.Greater(originalRed, 15, "real object not visible in own POV");
            Assert.AreEqual("applied", Interact().Status);
            yield return null;
            var after = Capture();
            var tableRed = RedNear(after, adapter.InitialPosition);
            var carriedRed = RedNear(after, adapter.Movable.transform.position);
            Object.DestroyImmediate(after);
            Debug.Log("PHASE_C_PIXELS table_before=" + originalRed + " table_after=" + tableRed + " carried=" + carriedRed);
            Assert.Less(tableRed, originalRed / 3, "old table position still visibly contains the movable cube");
            Assert.Greater(carriedRed, 8, "carried cube not visible in own POV");
        }

        private static WorldMessage Accept(string kind) => new WorldMessage { Kind = MessageKind.Accept, Action = new ActionSpec { Kind = kind } };
        private static WorldMessage Result(string load, float z, float yaw=0, string status="applied") =>
            new WorldMessage { Kind = MessageKind.Result, Status = status, Sensed = new Sensed { Load = load, Contact = true }, Pose = new PoseFact { Z = z, BodyYawDeg = yaw } };

        [Test] public void RestoreHeldAndPlacedFromSameDurableFacts()
        {
            var records = new List<WorldMessage> { Accept("interagieren"), Result("present", 1.15f) };
            Assert.IsTrue(adapter.TryRestore(records, out var err), err);
            Assert.IsTrue(adapter.Held);
            Assert.AreEqual(room.Rig.transform, adapter.Movable.transform.parent);
            records.Add(Accept("interagieren"));
            records.Add(Result("none", 0.75f, 180f));
            Assert.IsTrue(adapter.TryRestore(records, out err), err);
            Assert.IsFalse(adapter.Held);
            Assert.Less(Vector3.Distance(adapter.Movable.transform.position, SingleCubeInteraction.PlacementPoint(new Vector3(0,0,0.75f),180)), 0.001f);
        }

        [Test] public void RestoreRefusesImpossibleTransitionAndUnfinishedOperation()
        {
            Assert.IsFalse(adapter.TryRestore(new[] { Accept("gehen"), Result("present", 0) }, out _));
            Assert.IsFalse(adapter.TryRestore(new[] { Accept("interagieren"), Result("none", 0) }, out _));
            Assert.IsFalse(adapter.TryRestore(new[] { Accept("interagieren") }, out _));
            Assert.IsFalse(adapter.Held);
        }

        [Test] public void MovedColliderDetectedInsteadOfInventingLoad()
        {
            adapter.Movable.transform.position += Vector3.right * 0.1f;
            Assert.IsFalse(adapter.TrySense(out _, out _));
        }
    }
}
