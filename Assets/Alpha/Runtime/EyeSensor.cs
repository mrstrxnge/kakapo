using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Alpha.Runtime
{
    /// <summary>
    /// Eye camera sensor (handoff chapter 6): renders the eye view into a private RenderTexture
    /// per capture, binds frame id + pose_seq + sim_ms + world seq at request time and never
    /// relabels delayed images. Bounded buffers; a failed readback is an error, not a dark scene.
    /// </summary>
    public sealed class EyeSensor : MonoBehaviour
    {
        public Camera EyeCamera;
        public BodyRig Rig;
        public int Width = 448;
        public int Height = 336;

        [Tooltip("Use the synchronous ReadPixels path (fallback for platforms without async readback, or for measurement comparisons).")]
        public bool ForceSynchronousReadback = false;

        public int MaxPending = 2;
        public int MaxReady = 4;

        public sealed class CapturedFrame
        {
            public string FrameId;
            public long PoseSeq;
            public long SimMs;
            public long Seq;
            public PoseSample Pose;
            public byte[] Png;
            public int Width;
            public int Height;
            public string Method; // async | sync
            public string Error;
            public bool Ok => Error == null && Png != null;
        }

        private sealed class Pending
        {
            public CapturedFrame Frame;
            public RenderTexture Rt;
            public bool Cancelled;
        }

        private readonly List<Pending> _pending = new List<Pending>();
        private readonly Dictionary<string, CapturedFrame> _ready = new Dictionary<string, CapturedFrame>();
        private readonly List<string> _readyOrder = new List<string>();
        private long _frameCounter;
        private int _inFlight;

        public int PendingCount => _pending.Count;
        public int InFlight => _inFlight;
        public int ReadyCount => _ready.Count;
        public int DroppedPending { get; private set; }
        public int DroppedReady { get; private set; }
        public int FailedReadbacks { get; private set; }
        public int RejectedBacklog { get; private set; }
        public long RequestedCount { get; private set; }

        private RenderTexture _idleTarget;

        private void EnsureIdleTarget()
        {
            if (EyeCamera.targetTexture == null)
            {
                if (_idleTarget == null) _idleTarget = new RenderTexture(16, 16, 16, RenderTextureFormat.ARGB32);
                EyeCamera.targetTexture = _idleTarget;
            }
            if (!EyeCamera.enabled) EyeCamera.enabled = true;
        }

        private void OnDestroy()
        {
            CancelPending();
            foreach (var p in _pending)
            {
                if (p.Rt != null) { p.Rt.Release(); Destroy(p.Rt); p.Rt = null; }
            }
            _pending.Clear();
            if (_idleTarget != null)
            {
                Destroy(_idleTarget);
                _idleTarget = null;
            }
        }

        private void OnDisable()
        {
            // In-flight readbacks are only released in their callback; until then they are
            // invalidated here so a delayed image can never be published.
            CancelPending();
        }

        /// <summary>Invalidates all in-flight captures (pause/stop/disable). Their images are dropped when the callback arrives.</summary>
        public int CancelPending()
        {
            int n = 0;
            foreach (var p in _pending)
            {
                if (!p.Cancelled) { p.Cancelled = true; n++; }
            }
            return n;
        }

        public bool TryRequest(long worldSeq, out string frameId, out string error)
        {
            frameId = null;
            error = null;
            if (EyeCamera == null) { error = "eye camera missing"; return false; }
            if (Rig == null) { error = "body rig missing"; return false; }
            var pose = Rig.LastPose;
            if (pose == null) { error = "no measured pose yet"; return false; }
            if (Width < 16 || Height < 16 || Width > 4096 || Height > 4096) { error = "image size out of range"; return false; }

            bool useAsync = SystemInfo.supportsAsyncGPUReadback && !ForceSynchronousReadback;
            if (useAsync && _inFlight >= Mathf.Max(1, MaxPending))
            {
                // Bounded pipeline: refuse new work instead of letting GPU captures pile up.
                RejectedBacklog++;
                error = "frame pipeline full (" + _inFlight + " readbacks in flight)";
                return false;
            }

            _frameCounter++;
            frameId = "f" + _frameCounter;
            var frame = new CapturedFrame
            {
                FrameId = frameId,
                PoseSeq = pose.PoseSeq,
                SimMs = pose.SimMs,
                Seq = worldSeq,
                Pose = pose.Clone(),
                Width = Width,
                Height = Height,
                Method = useAsync ? "async" : "sync",
            };

            var rt = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32);
            rt.antiAliasing = 1;
            rt.name = "AlphaEye_" + frameId;
            rt.Create();

            // Render exactly the pose bound to this frame request.
            EyeCamera.transform.position = pose.EyePosition;
            EyeCamera.transform.rotation = pose.EyeRotation;
            EnsureIdleTarget();
            var previousTarget = EyeCamera.targetTexture;
            EyeCamera.targetTexture = rt;
            EyeCamera.Render();
            EyeCamera.targetTexture = previousTarget;

            RequestedCount++;
            if (useAsync)
            {
                var pending = new Pending { Frame = frame, Rt = rt };
                _pending.Add(pending);
                _inFlight++;
                AsyncGPUReadback.Request(rt, 0, TextureFormat.RGBA32, req => OnReadback(pending, req));
            }
            else
            {
                try
                {
                    frame.Png = CaptureUtil.ReadRenderTextureToPng(rt, Width, Height);
                }
                catch (Exception ex)
                {
                    frame.Error = "sync readback failed: " + ex.Message;
                    FailedReadbacks++;
                }
                rt.Release();
                Destroy(rt);
                Publish(frame);
            }
            return true;
        }

        private void OnReadback(Pending pending, AsyncGPUReadbackRequest request)
        {
            _pending.Remove(pending);
            if (_inFlight > 0) _inFlight--;
            var frame = pending.Frame;
            bool failed = false;
            try
            {
                if (pending.Cancelled)
                {
                    // Stale/disabled capture: never publish a delayed image.
                    DroppedPending++;
                }
                else if (request.hasError)
                {
                    failed = true;
                    frame.Error = "async readback failed";
                }
                else
                {
                    var raw = request.GetData<byte>().ToArray();
                    frame.Png = CaptureUtil.RgbaToPng(raw, frame.Width, frame.Height, flipRows: false);
                }
            }
            catch (Exception ex)
            {
                failed = true;
                frame.Error = "readback conversion failed: " + ex.Message;
            }
            finally
            {
                if (pending.Rt != null)
                {
                    pending.Rt.Release();
                    Destroy(pending.Rt);
                    pending.Rt = null;
                }
            }
            if (failed) FailedReadbacks++;
            if (!pending.Cancelled) Publish(frame);
        }

        private void Publish(CapturedFrame frame)
        {
            _ready[frame.FrameId] = frame;
            _readyOrder.Add(frame.FrameId);
            while (_readyOrder.Count > Mathf.Max(1, MaxReady))
            {
                _ready.Remove(_readyOrder[0]);
                _readyOrder.RemoveAt(0);
                DroppedReady++;
            }
        }

        public bool TryGetReady(string frameId, out CapturedFrame frame)
        {
            return _ready.TryGetValue(frameId ?? string.Empty, out frame);
        }

        public bool TryTakeOldestReady(out CapturedFrame frame)
        {
            frame = null;
            while (_readyOrder.Count > 0)
            {
                string id = _readyOrder[0];
                _readyOrder.RemoveAt(0);
                CapturedFrame f;
                if (_ready.TryGetValue(id, out f))
                {
                    _ready.Remove(id);
                    frame = f;
                    return true;
                }
            }
            return false;
        }
    }

    public static class CaptureUtil
    {
        /// <summary>Converts raw RGBA32 pixels (bottom-up or top-down) into PNG bytes.</summary>
        public static byte[] RgbaToPng(byte[] rgba, int width, int height, bool flipRows)
        {
            if (rgba == null) throw new ArgumentNullException(nameof(rgba));
            if (rgba.Length != width * height * 4) throw new ArgumentException("unexpected raw size " + rgba.Length);
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            try
            {
                byte[] source = rgba;
                if (flipRows)
                {
                    int rowBytes = width * 4;
                    source = new byte[rgba.Length];
                    for (int y = 0; y < height; y++)
                    {
                        Buffer.BlockCopy(rgba, y * rowBytes, source, (height - 1 - y) * rowBytes, rowBytes);
                    }
                }
                tex.LoadRawTextureData(source);
                tex.Apply(false, false);
                return tex.EncodeToPNG();
            }
            finally
            {
                UnityEngine.Object.Destroy(tex);
            }
        }

        public static byte[] ReadRenderTextureToPng(RenderTexture rt, int width, int height)
        {
            var previous = RenderTexture.active;
            var tex = new Texture2D(width, height, TextureFormat.RGBA32, false, false);
            try
            {
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                tex.Apply(false, false);
                return tex.EncodeToPNG();
            }
            finally
            {
                RenderTexture.active = previous;
                UnityEngine.Object.Destroy(tex);
            }
        }

        /// <summary>Renders a camera once into a temporary target and returns PNG bytes (used for the observer view).</summary>
        public static byte[] RenderCameraPng(Camera cam, int width, int height, bool restoreState = true)
        {
            var previousTarget = cam.targetTexture;
            var rt = new RenderTexture(width, height, 24, RenderTextureFormat.ARGB32);
            rt.antiAliasing = 1;
            rt.Create();
            try
            {
                cam.targetTexture = rt;
                cam.Render();
                cam.targetTexture = restoreState ? previousTarget : null;
                return ReadRenderTextureToPng(rt, width, height);
            }
            finally
            {
                cam.targetTexture = previousTarget;
                rt.Release();
                UnityEngine.Object.Destroy(rt);
            }
        }
    }
}
