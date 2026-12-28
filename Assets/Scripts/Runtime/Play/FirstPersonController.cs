using UnityEngine;

namespace Terraform.Play
{
    /// <summary>
    /// Minimal walking controller so terraforming is judged from eye level, where the
    /// player will actually experience it. A step looks fine from a flycam and reads
    /// completely differently when you are standing at the bottom of it.
    /// </summary>
    [RequireComponent(typeof(CharacterController))]
    public sealed class FirstPersonController : MonoBehaviour
    {
        public Transform Head;

        /// <summary>
        /// Terrain collider, referenced directly rather than raycast by layer. The
        /// controller's own capsule would otherwise intercept the ground probe below.
        /// </summary>
        public Collider TerrainCollider;

        public float WalkSpeed = 4.5f;
        public float SprintSpeed = 8.5f;
        public float JumpSpeed = 5f;
        public float Gravity = -20f;
        public float LookSensitivity = 3f;

        /// <summary>Largest rise the player is lifted over when ground is raised underfoot.</summary>
        public float MaxStandUpStep = 1.5f;

        PlayerBody _body;
        float _yaw;
        float _pitch;

        void Awake()
        {
            _body = new PlayerBody(GetComponent<CharacterController>());
        }

        /// <summary>
        /// Yaw is read on enable rather than in Awake so that disabling and re-enabling the
        /// controller around a teleport picks up the new facing. Read once at startup, a
        /// teleported player keeps looking whichever way they were pointing before.
        /// </summary>
        void OnEnable()
        {
            _yaw = transform.eulerAngles.y;
        }

        void Update()
        {
            if (Cursor.lockState == CursorLockMode.Locked) Look();
            Move();
        }

        void Look()
        {
            Vector2 look = InputCompat.LookDelta * LookSensitivity;

            _yaw += look.x;
            _pitch = Mathf.Clamp(_pitch - look.y, -89f, 89f);

            transform.rotation = Quaternion.Euler(0f, _yaw, 0f);
            if (Head != null) Head.localRotation = Quaternion.Euler(_pitch, 0f, 0f);
        }

        void Move()
        {
            Vector3 wish = transform.right * InputCompat.MoveX + transform.forward * InputCompat.MoveZ;

            _body.Speed = InputCompat.Shift ? SprintSpeed : WalkSpeed;
            _body.JumpSpeed = JumpSpeed;
            _body.Gravity = Gravity;
            _body.MaxStandUpStep = MaxStandUpStep;
            _body.Step(wish, InputCompat.Jump, TerrainCollider, Time.deltaTime);
        }
    }
}
