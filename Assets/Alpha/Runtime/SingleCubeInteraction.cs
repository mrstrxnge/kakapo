using System.Collections.Generic;
using Alpha.Contract;
using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>
    /// r2 deliberately has one constrained movable item, not unrestricted rigidbody
    /// dynamics. Its world state is a projection of already committed result facts:
    /// applied interagieren + load present means carry; load none means place at the
    /// deterministic floor point of the SAME measured result pose. No second journal.
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class SingleCubeInteraction : InteractionAdapter
    {
        public override string WorldRevision => "r2";
        public BodyRig Rig;
        public BoxCollider Movable;
        public BoxCollider FixedComparison;
        public Vector3 InitialPosition;
        public Vector3 FixedPosition;
        public const float CubeHalf = 0.06f;
        public const float PlaceDistance = 0.7f;
        public static readonly Vector3 CarryLocal = new Vector3(0.12f, 1.35f, 0.15f);
        private const float Epsilon = 0.001f;
        private bool _held;
        private bool _initialized;
        private Vector3 _rest;
        private Transform _environment;
        public bool Held => _held;

        private bool Init(out string error)
        {
            error = null;
            if (_initialized) return true;
            if (Rig == null || Rig.EyeCamera == null || Movable == null || FixedComparison == null ||
                Movable == FixedComparison || Movable.transform.parent == null ||
                Movable.attachedRigidbody != null || FixedComparison.attachedRigidbody != null)
            { error = "r2 interaction scene not correctly wired"; return false; }
            if (!ValidRig() || !ValidShape(Movable) || !ValidShape(FixedComparison))
            { error = "r2 cube/body geometry incompatible with authored revision"; return false; }
            _environment = Movable.transform.parent;
            _rest = InitialPosition;
            _initialized = true;
            return true;
        }

        public static Vector3 PlacementPoint(Vector3 feet, float yaw)
        {
            var point = feet + Quaternion.Euler(0, BodyRig.NormalizeYaw(yaw), 0) * Vector3.forward * PlaceDistance;
            point.y = CubeHalf; // authored r2 floor is y=0, no arbitrary elevation
            return point;
        }

        private bool ValidRig() =>
            Rig != null && Rig.EyeCamera != null && Rig.Controller != null && Rig.Controller.enabled &&
            Mathf.Abs(Rig.Controller.radius - 0.30f) < Epsilon &&
            Mathf.Abs(Rig.Controller.height - 1.70f) < Epsilon &&
            Vector3.Distance(Rig.Controller.center, Vector3.up * 0.85f) < Epsilon &&
            Vector3.Distance(Rig.transform.lossyScale, Vector3.one) < Epsilon;

        private static bool ValidShape(BoxCollider item) =>
            item != null && item.gameObject.activeInHierarchy && item.gameObject.layer == AlphaLayers.Interactable &&
            !item.isTrigger && item.attachedRigidbody == null &&
            Vector3.Distance(item.center, Vector3.zero) < Epsilon &&
            Vector3.Distance(item.size, Vector3.one) < Epsilon &&
            Vector3.Distance(item.transform.lossyScale, Vector3.one * (2 * CubeHalf)) < Epsilon;

        private bool ValidState(out string error)
        {
            if (!Init(out error)) return false;
            if (!ValidRig() || !ValidShape(Movable) || !ValidShape(FixedComparison) || _environment == null)
            { error = "r2 required body/cube geometry missing or changed"; return false; }
            var expected = _held ? Rig.transform.TransformPoint(CarryLocal) : _rest;
            var rotation = _held ? Rig.transform.rotation : Quaternion.identity;
            if (Movable.transform.parent != (_held ? Rig.transform : _environment) ||
                Movable.enabled == _held ||
                Vector3.Distance(Movable.transform.position, expected) > Epsilon ||
                Quaternion.Angle(Movable.transform.rotation, rotation) > 0.1f ||
                !FixedComparison.enabled || !ValidShape(Movable) || !ValidShape(FixedComparison) ||
                Vector3.Distance(FixedComparison.transform.position, FixedPosition) > Epsilon ||
                Quaternion.Angle(FixedComparison.transform.rotation, Quaternion.identity) > 0.1f)
            { error = "r2 cube state does not match the physical projection"; return false; }
            return true;
        }

        public override bool TrySense(out Sensed sensed, out string error)
        {
            sensed = null;
            if (!ValidState(out error)) return false;
            sensed = new Sensed { Load = _held ? "present" : "none" };
            return true;
        }

        private void SetState(bool held, Vector3 rest)
        {
            _held = held;
            _rest = rest;
            // Carried cube is entirely inside the body's collision envelope. It is
            // a visible, attached kinematic load; no ghost dynamic body or force.
            Movable.enabled = false;
            Movable.transform.SetParent(held ? Rig.transform : _environment, true);
            if (held)
            {
                Movable.transform.localPosition = CarryLocal;
                Movable.transform.localRotation = Quaternion.identity;
            }
            else
            {
                Movable.transform.SetPositionAndRotation(rest, Quaternion.identity);
                Movable.enabled = true;
            }
            Physics.SyncTransforms();
        }

        private float VisibleAngle(BoxCollider item)
        {
            var eye = Rig.EyeCamera.transform;
            Vector3 center = item.bounds.center;
            // A real reachable point in the agent's field of view, not an object ID
            // provided by a decision adapter. Eye ray must hit the candidate first.
            if (Vector3.Distance(Rig.transform.position + Vector3.up * 0.85f, center) > Rig.ReachMeters)
                return float.PositiveInfinity;
            Vector3 to = center - eye.position;
            float angle = Vector3.Angle(eye.forward, to);
            Vector3 viewport = Rig.EyeCamera.WorldToViewportPoint(center);
            if (angle > 28f || viewport.z <= 0f || viewport.x < 0f || viewport.x > 1f || viewport.y < 0f || viewport.y > 1f)
                return float.PositiveInfinity;
            if (!Physics.Raycast(eye.position, to.normalized, out var hit, to.magnitude + CubeHalf,
                    AlphaLayers.EyeMask, QueryTriggerInteraction.Ignore) || hit.collider != item)
                return float.PositiveInfinity;
            return angle;
        }

        private bool CanPlace(Vector3 point)
        {
            // Fixed floor placement, supported at all four corners, no overlaps.
            // Not a general-purpose solver; arbitrary heights need versioned facts.
            foreach (float x in new[] {-CubeHalf * 0.9f, CubeHalf * 0.9f})
            foreach (float z in new[] {-CubeHalf * 0.9f, CubeHalf * 0.9f})
            {
                Vector3 origin = point + new Vector3(x, 0.08f, z);
                if (!Physics.Raycast(origin, Vector3.down, out var hit, 0.15f,
                    AlphaLayers.EyeMask, QueryTriggerInteraction.Ignore) ||
                    hit.collider == Movable || Mathf.Abs(hit.point.y) > Epsilon ||
                    hit.normal.y < 0.99f) return false;
            }
            foreach (var hit in Physics.OverlapBox(point, Vector3.one * (CubeHalf - Epsilon),
                Quaternion.identity, AlphaLayers.EyeMask, QueryTriggerInteraction.Ignore))
                if (hit != Movable) return false;
            return true;
        }

        public override bool Interact(out bool contact)
        {
            contact = false;
            if (!ValidState(out string error)) throw new System.InvalidOperationException(error);
            Rig.ApplyPose();
            Physics.SyncTransforms();
            if (_held)
            {
                Vector3 destination = PlacementPoint(Rig.transform.position, Rig.BodyYawDeg);
                if (!CanPlace(destination)) return false;
                SetState(false, destination);
                contact = true;
                return true;
            }
            float movable = VisibleAngle(Movable), fixedAngle = VisibleAngle(FixedComparison);
            if (float.IsPositiveInfinity(movable) && float.IsPositiveInfinity(fixedAngle)) return false;
            contact = true;
            // Fixed comparison: actual visible reachable object, no effect.
            if (fixedAngle <= movable) return false;
            SetState(true, _rest);
            return true;
        }

        public override bool TryRestore(IReadOnlyList<WorldMessage> records, out string error)
        {
            if (!Init(out error)) return false;
            bool held = false;
            Vector3 rest = InitialPosition;
            ActionSpec action = null;
            foreach (var record in records)
            {
                if (record.Kind == MessageKind.Accept) { action = record.Action; continue; }
                if (record.Kind != MessageKind.Result && record.Kind != MessageKind.Progress) continue;
                if (record.Sensed == null || (record.Sensed.Load != "none" && record.Sensed.Load != "present"))
                { error = "r2 missing load fact at seq " + record.Seq; return false; }
                if (record.Kind == MessageKind.Result)
                {
                    if (action == null || record.Pose == null)
                    { error = "r2 missing reserved action/pose"; return false; }
                    if (action.Kind == "interagieren" && record.Status == "applied")
                    {
                        if (record.Sensed.Contact != true)
                        { error = "r2 applied interaction without contact"; return false; }
                        held = !held;
                        if (!held)
                        {
                            var p = record.Pose;
                            rest = PlacementPoint(new Vector3((float)p.X, (float)p.Y, (float)p.Z), (float)p.BodyYawDeg);
                        }
                    }
                    action = null;
                }
                if ((record.Sensed.Load == "present") != held)
                { error = "r2 impossible load transition at seq " + record.Seq; return false; }
            }
            if (action != null) { error = "r2 unfinished operation"; return false; }
            if (records.Count == 0) return ValidState(out error);
            // Validate destination before mutating; the physical state is reconstructed
            // only from the accepted journal, never from a stale independent file.
            if (!held && Vector3.Distance(rest, InitialPosition) > Epsilon && !CanPlace(rest))
            { error = "r2 committed floor point no longer supported/free"; return false; }
            SetState(held, rest);
            return ValidState(out error);
        }
    }
}
