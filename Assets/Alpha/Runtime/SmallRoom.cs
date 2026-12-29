using UnityEngine;
using UnityEngine.Rendering;

namespace Alpha.Runtime
{
    /// <summary>
    /// Builds the smallest Alpha room (handoff chapter 5/6): floor, two walls, an open side,
    /// a low table with a small object, the agent body with its eye camera, a separate observer
    /// camera, light, an observer-only debug marker and the path trail. Used by the editor scene
    /// builder and by PlayMode tests.
    /// </summary>
    public static class SmallRoom
    {
        public const string WorldId = "alpha01";
        public const string LineId = "b1";
        public const float TableTopY = 0.45f;
        public static readonly Vector3 SpawnFeet = new Vector3(0f, 0f, -1.8f);
        public const float SpawnYawDeg = 0f;

        public sealed class Refs
        {
            public GameObject Root;
            public WorldController World;
            public BodyRig Rig;
            public BodyController Body;
            public EyeSensor Eyes;
            public ObserverCameraController Observer;
            public Camera ObserverCamera;
            public ObserverHud Hud;
            public TestDriver Driver;
            public WorldLink Link;
            public PathTrail Trail;
            public GameObject Floor;
            public GameObject WallBack;
            public GameObject WallLeft;
            public GameObject WallRight;
            public GameObject Table;
            public GameObject Object;
            public GameObject DebugMarker;
            public Light Sun;
        }

        public static Refs Build(bool interactions = false)
        {
            AlphaLayers.ConfigureCollisionMatrix();
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = new Color(0.36f, 0.36f, 0.36f);
            RenderSettings.fog = false;

            var refs = new Refs();
            var root = new GameObject("AlphaWorld");
            refs.Root = root;

            var env = new GameObject("Environment");
            env.transform.SetParent(root.transform, false);

            refs.Floor = MakeBox(env.transform, "Floor", new Vector3(0f, -0.05f, 0f), new Vector3(6f, 0.1f, 6f), new Color(0.55f, 0.55f, 0.52f), AlphaLayers.World);
            refs.WallBack = MakeBox(env.transform, "WallBack", new Vector3(0f, 1.4f, 3.05f), new Vector3(6.2f, 2.8f, 0.1f), new Color(0.86f, 0.83f, 0.76f), AlphaLayers.World);
            refs.WallLeft = MakeBox(env.transform, "WallLeft", new Vector3(-3.05f, 1.4f, 0f), new Vector3(0.1f, 2.8f, 6f), new Color(0.80f, 0.78f, 0.70f), AlphaLayers.World);
            refs.WallRight = MakeBox(env.transform, "WallRight", new Vector3(3.05f, 1.4f, 0f), new Vector3(0.1f, 2.8f, 6f), new Color(0.80f, 0.78f, 0.70f), AlphaLayers.World);

            // Low table: top surface at TableTopY, stable legs on the floor.
            var table = new GameObject("LowTable");
            table.transform.SetParent(env.transform, false);
            table.transform.localPosition = new Vector3(0f, 0f, 2.0f);
            refs.Table = table;
            MakeBox(table.transform, "Top", new Vector3(0f, 0.42f, 0f), new Vector3(1.2f, 0.06f, 0.6f), new Color(0.45f, 0.30f, 0.18f), AlphaLayers.World);
            MakeBox(table.transform, "LegFL", new Vector3(-0.52f, 0.2f, 0.24f), new Vector3(0.06f, 0.4f, 0.06f), new Color(0.38f, 0.25f, 0.15f), AlphaLayers.World);
            MakeBox(table.transform, "LegFR", new Vector3(0.52f, 0.2f, 0.24f), new Vector3(0.06f, 0.4f, 0.06f), new Color(0.38f, 0.25f, 0.15f), AlphaLayers.World);
            MakeBox(table.transform, "LegBL", new Vector3(-0.52f, 0.2f, -0.24f), new Vector3(0.06f, 0.4f, 0.06f), new Color(0.38f, 0.25f, 0.15f), AlphaLayers.World);
            MakeBox(table.transform, "LegBR", new Vector3(0.52f, 0.2f, -0.24f), new Vector3(0.06f, 0.4f, 0.06f), new Color(0.38f, 0.25f, 0.15f), AlphaLayers.World);

            // Small object on the table (same appearance in movable/fixed variants; behavior comes in Phase C).
            refs.Object = MakeBox(env.transform, "SmallObject", new Vector3(0f, TableTopY + 0.06f, 2.0f), new Vector3(0.12f, 0.12f, 0.12f), new Color(0.85f, 0.15f, 0.10f), AlphaLayers.Interactable);

            // Sun
            var lightGo = new GameObject("Sun");
            lightGo.transform.SetParent(root.transform, false);
            lightGo.transform.rotation = Quaternion.Euler(50f, -35f, 0f);
            var light = lightGo.AddComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.2f;
            light.color = Color.white;
            light.shadows = LightShadows.Soft;
            refs.Sun = light;

            // Agent body
            var bodyGo = new GameObject("AgentBody");
            bodyGo.transform.SetParent(root.transform, false);
            bodyGo.transform.position = SpawnFeet;
            bodyGo.layer = AlphaLayers.Body;

            var cc = bodyGo.AddComponent<CharacterController>();
            cc.height = 1.70f;
            cc.radius = 0.30f;
            cc.center = new Vector3(0f, 0.85f, 0f);
            cc.stepOffset = 0.2f;
            cc.skinWidth = 0.02f;
            cc.minMoveDistance = 0f;

            var visual = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            visual.name = "Visual";
            var visualCollider = visual.GetComponent<Collider>();
            if (visualCollider != null)
            {
                if (Application.isPlaying) Object.Destroy(visualCollider);
                else Object.DestroyImmediate(visualCollider);
            }
            visual.transform.SetParent(bodyGo.transform, false);
            visual.transform.localPosition = new Vector3(0f, 0.85f, 0f);
            visual.transform.localScale = new Vector3(0.6f, 0.85f, 0.6f);
            visual.layer = AlphaLayers.Body;
            var visualRenderer = visual.GetComponent<Renderer>();
            if (visualRenderer != null) visualRenderer.sharedMaterial = Lit(new Color(0.25f, 0.40f, 0.75f));

            var eye = new GameObject("Eye");
            eye.transform.SetParent(bodyGo.transform, false);
            eye.transform.localPosition = new Vector3(0f, 1.60f, 0.08f);

            var eyeCamGo = new GameObject("EyeCamera");
            eyeCamGo.transform.SetParent(eye.transform, false);
            var eyeCam = eyeCamGo.AddComponent<Camera>();
            eyeCam.fieldOfView = 65f;
            eyeCam.nearClipPlane = 0.05f;
            eyeCam.farClipPlane = 60f;
            eyeCam.cullingMask = AlphaLayers.EyeMask;
            eyeCam.clearFlags = CameraClearFlags.SolidColor;
            eyeCam.backgroundColor = new Color(0.58f, 0.66f, 0.74f);
            eyeCam.depth = -10f;
            eyeCam.enabled = false; // rendered manually on capture
            eyeCam.allowHDR = false;
            eyeCam.allowMSAA = false;

            var rig = bodyGo.AddComponent<BodyRig>();
            rig.Controller = cc;
            rig.Eye = eye.transform;
            rig.EyeCamera = eyeCam;
            refs.Rig = rig;

            var body = bodyGo.AddComponent<BodyController>();
            body.Rig = rig;
            refs.Body = body;
            if (interactions)
            {
                var comparison = MakeBox(env.transform, "FixedObject", new Vector3(0.35f, TableTopY + 0.06f, 2.0f),
                    new Vector3(0.12f, 0.12f, 0.12f), new Color(0.85f, 0.15f, 0.10f), AlphaLayers.Interactable);
                var adapter = bodyGo.AddComponent<SingleCubeInteraction>();
                adapter.Rig = rig;
                adapter.Movable = refs.Object.GetComponent<BoxCollider>();
                adapter.FixedComparison = comparison.GetComponent<BoxCollider>();
                adapter.InitialPosition = refs.Object.transform.position;
                adapter.FixedPosition = comparison.transform.position;
                body.Interaction = adapter;
            }

            var sensor = bodyGo.AddComponent<EyeSensor>();
            sensor.EyeCamera = eyeCam;
            sensor.Rig = rig;
            refs.Eyes = sensor;

            // Observer: a first-person walker (CharacterController + mouse look + sprint),
            // separate from the agent's eyes. Feet stand in the room, the view child sits at eye height.
            var observerGo = new GameObject("ObserverCamera");
            observerGo.transform.SetParent(root.transform, false);
            Vector3 observerFeet = new Vector3(1.7f, 0.02f, -2.4f);
            observerGo.transform.position = observerFeet;
            observerGo.layer = AlphaLayers.Observer;
            var observerCc = observerGo.AddComponent<CharacterController>();
            observerCc.height = 1.8f;
            observerCc.radius = 0.30f;
            observerCc.center = new Vector3(0f, 0.9f, 0f);
            observerCc.stepOffset = 0.25f;
            observerCc.skinWidth = 0.02f;
            observerCc.minMoveDistance = 0f;

            var viewGo = new GameObject("ObserverView");
            viewGo.transform.SetParent(observerGo.transform, false);
            viewGo.transform.localPosition = new Vector3(0f, 1.65f, 0f);
            viewGo.layer = AlphaLayers.Observer;
            Vector3 eyePoint = observerFeet + Vector3.up * 1.65f;
            Vector3 aimPoint = new Vector3(0f, 0.7f, 1.2f);
            Vector3 aimDir = aimPoint - eyePoint;
            float observerYaw = Mathf.Atan2(aimDir.x, aimDir.z) * Mathf.Rad2Deg;
            float observerPitch = -Mathf.Atan2(aimDir.y, new Vector2(aimDir.x, aimDir.z).magnitude) * Mathf.Rad2Deg;
            observerGo.transform.rotation = Quaternion.Euler(0f, observerYaw, 0f);
            viewGo.transform.rotation = Quaternion.Euler(observerPitch, observerYaw, 0f);

            var observerCam = viewGo.AddComponent<Camera>();
            observerCam.fieldOfView = 55f;
            observerCam.nearClipPlane = 0.05f;
            observerCam.farClipPlane = 80f;
            observerCam.cullingMask = AlphaLayers.ObserverMask;
            observerCam.clearFlags = CameraClearFlags.SolidColor;
            observerCam.backgroundColor = new Color(0.05f, 0.06f, 0.08f);
            observerCam.depth = 0f;
            observerCam.allowHDR = false;
            observerCam.allowMSAA = false;
            viewGo.AddComponent<AudioListener>();
            refs.ObserverCamera = observerCam;

            var observer = observerGo.AddComponent<ObserverCameraController>();
            observer.Cam = observerCam;
            observer.View = viewGo.transform;
            refs.Observer = observer;

            // Observer-only debug marker: right in the spawn view, must never appear in the POV.
            refs.DebugMarker = MakeBox(env.transform, "DebugMarker", new Vector3(0f, 1.45f, -0.55f), new Vector3(0.18f, 0.18f, 0.18f), new Color(1f, 0f, 1f), AlphaLayers.ObserverDebug, unlit: true);
            var markerCollider = refs.DebugMarker.GetComponent<Collider>();
            if (markerCollider != null)
            {
                if (Application.isPlaying) Object.Destroy(markerCollider);
                else Object.DestroyImmediate(markerCollider);
            }

            // Walked path trail (observer only)
            var trailGo = new GameObject("PathTrail");
            trailGo.transform.SetParent(root.transform, false);
            trailGo.layer = AlphaLayers.ObserverDebug;
            var line = trailGo.AddComponent<LineRenderer>();
            line.sharedMaterial = Unlit(new Color(1f, 0.85f, 0.1f));
            line.useWorldSpace = true;
            line.startWidth = 0.025f;
            line.endWidth = 0.025f;
            line.numCapVertices = 0;
            line.numCornerVertices = 0;
            line.alignment = LineAlignment.View;
            line.shadowCastingMode = ShadowCastingMode.Off;
            line.receiveShadows = false;
            line.enabled = false;
            line.positionCount = 0;
            var trail = trailGo.AddComponent<PathTrail>();
            trail.Line = line;
            trail.Visible = true;
            refs.Trail = trail;

            // World controller
            var world = root.AddComponent<WorldController>();
            world.Rig = rig;
            world.Body = body;
            world.Eyes = sensor;
            world.Observer = observer;
            world.Trail = trail;
            world.WorldId = WorldId;
            world.LineId = LineId;
            refs.World = world;
            observer.World = world;

            var hud = observerGo.AddComponent<ObserverHud>();
            hud.World = world;
            hud.Observer = observer;
            refs.Hud = hud;

            var link = root.AddComponent<WorldLink>();
            link.World = world;
            world.Link = link;
            link.Body = body;
            link.Eyes = sensor;
            link.Rig = rig;
            link.Revision = interactions ? "r2" : "r1";
            link.RequireInteractionAdapter = interactions;
            refs.Link = link;

            var driver = root.AddComponent<TestDriver>();
            driver.Link = link;
            refs.Driver = driver;
            hud.Driver = driver;
            hud.Link = link;

            rig.BodyYawDeg = SpawnYawDeg;
            rig.HeadYawDeg = 0f;
            rig.HeadPitchDeg = 0f;
            rig.ApplyPose();
            Physics.SyncTransforms();
            rig.Measure(0);

            return refs;
        }

        public static GameObject MakeBox(Transform parent, string name, Vector3 localCenter, Vector3 size, Color color, int layer, bool unlit = false)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localCenter;
            go.transform.localScale = size;
            go.layer = layer;
            var renderer = go.GetComponent<Renderer>();
            if (renderer != null) renderer.sharedMaterial = unlit ? Unlit(color) : Lit(color);
            return go;
        }

        private static Material Lit(Color color)
        {
            var shader = Shader.Find("Standard");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            var mat = new Material(shader);
            mat.color = color;
            if (mat.HasProperty("_Glossiness")) mat.SetFloat("_Glossiness", 0f);
            if (mat.HasProperty("_Metallic")) mat.SetFloat("_Metallic", 0f);
            return mat;
        }

        private static Material Unlit(Color color)
        {
            var shader = Shader.Find("Unlit/Color");
            if (shader == null) shader = Shader.Find("Sprites/Default");
            var mat = new Material(shader);
            mat.color = color;
            return mat;
        }
    }
}
