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
        }

        private readonly List<Pending> _pending = new List<Pending>();
        private readonly Dictionary<string, CapturedFrame> _ready = new Dictionary<string, CapturedFrame>();
        private readonly List<string> _readyOrder = new List<string>();
        private long _frameCounter;

        public int PendingCount => _pending.Count;
        public int ReadyCount => _ready.Count;
        public int DroppedPending { get; private set; }
        public int DroppedReady { get; private set; }
        public int FailedReadbacks { get; private set; }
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
            if (_idleTarget != null)
            {
                Destroy(_idleTarget);
                _idleTarget = null;
            }
        }

        private void OnDisable()
        {
            foreach (var p in _pending)
            {
                if (p.Rt != null) { p.Rt.Release(); Destroy(p.Rt); }
            }
            _pending.Clear();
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

            while (_pending.Count >= Mathf.Max(1, MaxPending))
            {
                DropOldestPending();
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
                Method = (SystemInfo.supportsAsyncGPUReadback && !ForceSynchronousReadback) ? "async" : "sync",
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
            if (frame.Method == "async")
            {
                var pending = new Pending { Frame = frame, Rt = rt };
                _pending.Add(pending);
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
            var frame = pending.Frame;
            try
            {
                if (request.hasError)
                {
                    FailedReadbacks++;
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
                FailedReadbacks++;
                frame.Error = "readback conversion failed: " + ex.Message;
            }
            finally
            {
                if (pending.Rt != null)
                {
                    pending.Rt.Release();
                    Destroy(pending.Rt);
                }
            }
            Publish(frame);
        }

        private void Publish(CapturedFrame frame)
        {
            if (!frame.Ok) FailedReadbacks++;
            _ready[frame.FrameId] = frame;
            _readyOrder.Add(frame.FrameId);
            while (_readyOrder.Count > Mathf.Max(1, MaxReady))
            {
                _ready.Remove(_readyOrder[0]);
                _readyOrder.RemoveAt(0);
                DroppedReady++;
            }
        }

        private void DropOldestPending()
        {
            if (_pending.Count == 0) return;
            var oldest = _pending[0];
            _pending.RemoveAt(0);
            if (oldest.Rt != null)
            {
                oldest.Rt.Release();
                Destroy(oldest.Rt);
            }
            DroppedPending++;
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
