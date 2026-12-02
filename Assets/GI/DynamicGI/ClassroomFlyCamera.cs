using UnityEngine;

namespace Collection.Lighting
{
    [RequireComponent(typeof(Camera)), DisallowMultipleComponent]
    public sealed class ClassroomFlyCamera : MonoBehaviour
    {
        [SerializeField, Min(0f)] private float moveSpeed = 2.5f;
        [SerializeField, Min(0f)] private float mouseSensitivity = 2f;
        private bool looking;
        private ClassroomLightingPanel lightingPanel;

        private void Awake() => TryGetComponent(out lightingPanel);

        private void Update()
        {
            if (lightingPanel == null)
                TryGetComponent(out lightingPanel);
            if (Input.GetMouseButton(1) && (looking || lightingPanel == null || !lightingPanel.CapturesPointer))
            {
                looking = true;
                Cursor.lockState = CursorLockMode.Locked;
                Cursor.visible = false;
                var euler = transform.eulerAngles;
                float pitch = Mathf.Clamp(Mathf.DeltaAngle(0f, euler.x) -
                    Input.GetAxisRaw("Mouse Y") * mouseSensitivity, -89f, 89f);
                transform.rotation = Quaternion.Euler(pitch, euler.y +
                    Input.GetAxisRaw("Mouse X") * mouseSensitivity, 0f);
            }
            else
            {
                ReleasePointer();
            }

            float forward = (Input.GetKey(KeyCode.W) ? 1f : 0f) - (Input.GetKey(KeyCode.S) ? 1f : 0f);
            float sideways = (Input.GetKey(KeyCode.D) ? 1f : 0f) - (Input.GetKey(KeyCode.A) ? 1f : 0f);
            float vertical = (Input.GetKey(KeyCode.E) ? 1f : 0f) - (Input.GetKey(KeyCode.Q) ? 1f : 0f);
            var yaw = Quaternion.Euler(0f, transform.eulerAngles.y, 0f);
            transform.position += yaw * Vector3.ClampMagnitude(new Vector3(sideways, vertical, forward), 1f) *
                (moveSpeed * Time.unscaledDeltaTime);
        }

        private void OnDisable() => ReleasePointer();

        private void ReleasePointer()
        {
            if (!looking)
                return;
            looking = false;
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }
}

