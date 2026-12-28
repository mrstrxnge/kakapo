using UnityEngine;
using UnityEngine.InputSystem;

namespace Alpha.Runtime
{
    /// <summary>
    /// First-person observer for the human (handoff chapter 13): stands on the floor and walks
    /// with WASD, looks around with the mouse, sprints with Shift. Built on Unity's standard pieces:
    /// a CharacterController (the same motor component the agent body uses) for collision and
    /// gravity, and the Input System's default project actions (Move / Look / Sprint from the
    /// package-provided DefaultInputActions, the documented default of com.unity.inputsystem).
    /// Observer input never changes the agent body, the eye camera or the simulation.
    /// P pauses, F3 toggles the walked path, Escape releases the cursor, left click captures it again.
    /// </summary>
    [RequireComponent(typeof(CharacterController))]
    public sealed class ObserverCameraController : MonoBehaviour
    {
        public Camera Cam;
        /// <summary>Child transform at eye height that carries the pitch; the camera sits on it.</summary>
        public Transform View;
        public WorldController World;

        public float MoveSpeed = 3.0f;
        public float SprintMultiplier = 2.0f;
        /// <summary>Degrees per mouse pixel (Input System Look reports pointer delta in pixels).</summary>
        public float LookSensitivity = 0.12f;
        public float EyeHeight = 1.65f;
        public float Gravity = -9.81f;
        public float PitchClamp = 89f;

        /// <summary>True while a chat field owns the keyboard; camera and shortcuts stay silent.</summary>
        public bool TextInputActive;

        public bool CursorCaptured { get; private set; }
        public float YawDeg => _yaw;
        public float PitchDeg => _pitch;

        private CharacterController _cc;
        private InputActionMap _playerMap;
        private InputAction _moveAction;
        private InputAction _lookAction;
        private InputAction _sprintAction;
        private float _yaw;
        private float _pitch;
        private float _verticalSpeed;
        private Vector3 _spawnFeet;
        private float _spawnYaw;
        private float _spawnPitch;

        private void Awake()
        {
            _cc = GetComponent<CharacterController>();
            _spawnFeet = transform.position;
            _yaw = transform.eulerAngles.y;
            _pitch = View != null ? NormalizePitch(View.eulerAngles.x) : 0f;
            _spawnYaw = _yaw;
            _spawnPitch = _pitch;
        }

        private void OnEnable()
        {
            // Official Input System API (Quickstart): read the project-wide actions asset that
            // AssetDatabase/Project Settings own (Assets/InputSystem_Actions.inputactions,
            // "Player" map with Move / Look / Jump / Sprint / ...).
            _playerMap = null;
            _moveAction = null;
            _lookAction = null;
            _sprintAction = null;
            var actions = InputSystem.actions;
            if (actions != null)
            {
                _playerMap = actions.FindActionMap("Player", false);
                _moveAction = actions.FindAction("Move", false);
                _lookAction = actions.FindAction("Look", false);
                _sprintAction = actions.FindAction("Sprint", false);
                if (_playerMap != null) _playerMap.Enable();
            }
            CaptureCursor();
        }

        private void OnDisable()
        {
            if (_playerMap != null) _playerMap.Disable();
            _playerMap = null;
            _moveAction = null;
            _lookAction = null;
            _sprintAction = null;
            ReleaseCursor();
        }

        private static float NormalizePitch(float eulerX)
        {
            return eulerX > 180f ? eulerX - 360f : eulerX;
        }

        private void Update()
        {
            var kb = Keyboard.current;
            if (kb != null)
            {
                if (kb.escapeKey.wasPressedThisFrame)
                {
                    ReleaseCursor();
                    return;
                }
                if (kb.pKey.wasPressedThisFrame && World != null) World.TogglePause();
                if (kb.f3Key.wasPressedThisFrame && World != null && World.Trail != null) World.Trail.ToggleVisible();
            }
            var mouse = Mouse.current;
            if (mouse != null && !CursorCaptured && !TextInputActive && mouse.leftButton.wasPressedThisFrame)
            {
                CaptureCursor();
            }
            if (TextInputActive || _playerMap == null) return;

            if (CursorCaptured && _lookAction != null)
            {
                MoveLook(_lookAction.ReadValue<Vector2>());
            }
            Vector2 move = _moveAction != null ? _moveAction.ReadValue<Vector2>() : Vector2.zero;
            bool sprint = _sprintAction != null && _sprintAction.IsPressed();
            MoveFor(Time.unscaledDeltaTime, move, sprint);
        }

        /// <summary>
        /// One first-person step, callable directly (tests): move.x = strafe, move.y = forward,
        /// both in -1..1, relative to the current yaw; gravity keeps the feet on the floor.
        /// </summary>
        public void MoveFor(float dt, Vector2 moveInput, bool sprint)
        {
            if (_cc == null) _cc = GetComponent<CharacterController>();
            if (!_cc.enabled || dt <= 0f) return;

            Quaternion yawRot = Quaternion.Euler(0f, _yaw, 0f);
            Vector3 planar = yawRot * new Vector3(Mathf.Clamp(moveInput.x, -1f, 1f), 0f, Mathf.Clamp(moveInput.y, -1f, 1f));
            if (planar.sqrMagnitude > 1f) planar.Normalize();
            float speed = MoveSpeed * (sprint ? SprintMultiplier : 1f);

            if (_cc.isGrounded && _verticalSpeed < 0f) _verticalSpeed = -2f; // stick to the floor
            _verticalSpeed += Gravity * dt;
            Vector3 motion = planar * (speed * dt) + Vector3.up * (_verticalSpeed * dt);
            _cc.Move(motion);

            if (transform.position.y < -2f) Respawn();
        }

        /// <summary>Applies a mouse delta in pixels (Look action) to yaw and clamped pitch.</summary>
        public void MoveLook(Vector2 deltaPixels)
        {
            _yaw += deltaPixels.x * LookSensitivity;
            _pitch = Mathf.Clamp(_pitch - deltaPixels.y * LookSensitivity, -PitchClamp, PitchClamp);
            ApplyLook();
        }

        public void SetLook(float yawDeg, float pitchDeg)
        {
            _yaw = yawDeg;
            _pitch = Mathf.Clamp(pitchDeg, -PitchClamp, PitchClamp);
            ApplyLook();
        }

        public void ApplyLook()
        {
            transform.rotation = Quaternion.Euler(0f, _yaw, 0f);
            if (View != null) View.rotation = Quaternion.Euler(_pitch, _yaw, 0f);
        }

        public void Teleport(Vector3 feet)
        {
            if (_cc != null)
            {
                bool was = _cc.enabled;
                _cc.enabled = false;
                transform.position = feet;
                _cc.enabled = was;
            }
            else
            {
                transform.position = feet;
            }
            _verticalSpeed = 0f;
        }

        public void Respawn()
        {
            Teleport(_spawnFeet);
            SetLook(_spawnYaw, _spawnPitch);
        }

        public void CaptureCursor()
        {
            CursorCaptured = true;
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }

        public void ReleaseCursor()
        {
            CursorCaptured = false;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }
}
