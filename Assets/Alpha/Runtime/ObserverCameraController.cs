using UnityEngine;

namespace Alpha.Runtime
{
    /// <summary>
    /// Free observer camera (WASD + mouse, handoff chapter 13). Camera input never moves the body.
    /// P toggles pause, F3 toggles the walked path, Escape releases the cursor.
    /// </summary>
    public sealed class ObserverCameraController : MonoBehaviour
    {
        public Camera Cam;
        public WorldController World;
        public float MoveSpeed = 3.0f;
        public float FastMultiplier = 2.0f;
        public float LookSensitivity = 2.0f;

        /// <summary>True while a chat field owns the keyboard; camera and shortcuts stay silent.</summary>
        public bool TextInputActive;

        public bool CursorCaptured { get; private set; }

        private float _yaw;
        private float _pitch;

        private void OnEnable()
        {
            Vector3 e = transform.eulerAngles;
            _yaw = e.y;
            _pitch = e.x > 180f ? e.x - 360f : e.x;
        }

        private void Update()
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                ReleaseCursor();
                return;
            }
            if (TextInputActive) return;

            if (Input.GetKeyDown(KeyCode.P) && World != null) World.TogglePause();
            if (Input.GetKeyDown(KeyCode.F3) && World != null && World.Trail != null) World.Trail.ToggleVisible();

            if (Input.GetMouseButtonDown(1)) CaptureCursor();
            if (Input.GetMouseButtonUp(1)) ReleaseCursor();

            float speed = MoveSpeed * (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift) ? FastMultiplier : 1f);
            Vector3 move = Vector3.zero;
            if (Input.GetKey(KeyCode.W)) move += transform.forward;
            if (Input.GetKey(KeyCode.S)) move -= transform.forward;
            if (Input.GetKey(KeyCode.D)) move += transform.right;
            if (Input.GetKey(KeyCode.A)) move -= transform.right;
            if (Input.GetKey(KeyCode.E)) move += Vector3.up;
            if (Input.GetKey(KeyCode.Q)) move -= Vector3.up;
            if (move.sqrMagnitude > 1e-6f)
            {
                transform.position += move.normalized * (speed * Time.unscaledDeltaTime);
            }

            if (CursorCaptured)
            {
                _yaw += Input.GetAxis("Mouse X") * LookSensitivity;
                _pitch = Mathf.Clamp(_pitch - Input.GetAxis("Mouse Y") * LookSensitivity, -85f, 85f);
                transform.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
            }
        }

        private void CaptureCursor()
        {
            CursorCaptured = true;
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }

        private void ReleaseCursor()
        {
            CursorCaptured = false;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }
}
