using System.Collections.Generic;
using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>Recorded walked path (F3 diagnostics, observer only).</summary>
    public sealed class PathTrail : MonoBehaviour
    {
        public LineRenderer Line;
        public bool Visible = true;
        public int MaxPoints = 2048;

        private readonly List<Vector3> _points = new List<Vector3>();

        public IReadOnlyList<Vector3> Points => _points;
        public float WalkedDistance { get; private set; }

        public void ResetTrail()
        {
            _points.Clear();
            WalkedDistance = 0f;
            UpdateLine();
        }

        public void Record(Vector3 position)
        {
            if (_points.Count > 0)
            {
                Vector3 a = _points[_points.Count - 1];
                Vector3 b = position;
                a.y = 0f;
                b.y = 0f;
                float d = Vector3.Distance(a, b);
                if (d < 0.004f) return;
                WalkedDistance += d;
            }
            if (_points.Count >= MaxPoints) _points.RemoveAt(0);
            _points.Add(position);
            UpdateLine();
        }

        public void SetVisible(bool visible)
        {
            Visible = visible;
            UpdateLine();
        }

        public void ToggleVisible()
        {
            SetVisible(!Visible);
        }

        private void UpdateLine()
        {
            if (Line == null) return;
            Line.positionCount = _points.Count;
            for (int i = 0; i < _points.Count; i++) Line.SetPosition(i, _points[i]);
            Line.enabled = Visible && _points.Count >= 2;
        }
    }
}
