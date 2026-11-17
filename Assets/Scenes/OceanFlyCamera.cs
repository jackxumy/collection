using UnityEngine;

namespace Water
{
    [DisallowMultipleComponent]
    [RequireComponent(typeof(Camera))]
    public sealed class OceanFlyCamera : MonoBehaviour
    {
        [SerializeField, Min(0f)] private float moveSpeed = 15f;
        [SerializeField, Min(1f)] private float sprintMultiplier = 4f;
        [SerializeField, Min(0f)] private float lookSensitivity = 2f;

        private float yaw;
        private float pitch;
        private bool looking;
        private CursorLockMode previousLock;
        private bool previousVisibility;

        private void OnEnable()
        {
            if (Application.isPlaying) EnvironmentDebugPanel.EnsureForScene();
            Vector3 angles = transform.eulerAngles;
            yaw = angles.y;
            pitch = Mathf.DeltaAngle(0f, angles.x);
        }

        private void Update()
        {
            if (!Application.isFocused)
                return;

            if (EnvironmentDebugPanel.CapturesPointer)
            {
                StopLooking();
                return;
            }

            if (Input.GetMouseButtonUp(1) || Input.GetKeyDown(KeyCode.Escape))
                StopLooking();
            else if (Input.GetMouseButtonDown(1))
                StartLooking();

            if (looking)
            {
                yaw = Mathf.Repeat(yaw + Input.GetAxisRaw("Mouse X") * lookSensitivity, 360f);
                pitch = Mathf.Clamp(pitch - Input.GetAxisRaw("Mouse Y") * lookSensitivity, -89f, 89f);
                transform.rotation = Quaternion.Euler(pitch, yaw, 0f);
            }

            var movement = new Vector3(
                ReadKeys(KeyCode.D, KeyCode.A),
                ReadKeys(KeyCode.E, KeyCode.Q),
                ReadKeys(KeyCode.W, KeyCode.S));
            bool sprint = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            float speed = moveSpeed * (sprint ? sprintMultiplier : 1f);
            transform.position += Quaternion.Euler(0f, yaw, 0f) * Vector3.ClampMagnitude(movement, 1f)
                * (speed * Time.unscaledDeltaTime);
        }

        private static float ReadKeys(KeyCode positive, KeyCode negative)
        {
            return (Input.GetKey(positive) ? 1f : 0f) - (Input.GetKey(negative) ? 1f : 0f);
        }

        private void StartLooking()
        {
            previousLock = Cursor.lockState;
            previousVisibility = Cursor.visible;
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
            looking = true;
        }

        public void ReleaseLookForUI() => StopLooking();

        private void StopLooking()
        {
            if (!looking)
                return;

            Cursor.lockState = previousLock;
            Cursor.visible = previousVisibility;
            looking = false;
        }

        private void OnApplicationFocus(bool focused)
        {
            if (!focused)
                StopLooking();
        }

        private void OnDisable()
        {
            StopLooking();
        }
    }
}
