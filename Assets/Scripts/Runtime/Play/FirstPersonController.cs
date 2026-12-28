using UnityEngine;
using Terraform.Net;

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

        /// <summary>Told of every frame's movement once it is made. Set when a server has the final say.</summary>
        public System.Action<MoveCommand> Moved;

        /// <summary>Finds the ground's collider at a point, in place of TerrainCollider, when set.</summary>
        public System.Func<Vector3, Collider> Underfoot;

        /// <summary>Stands in for the keyboard and mouse in scripted runs.</summary>
        public System.Func<MoveCommand> Script;

        public PlayerBody Body { get { return _body; } }
        public float Yaw { get { return _yaw; } }
        public float Pitch { get { return _pitch; } }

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
            if (Script == null && Cursor.lockState == CursorLockMode.Locked) Look();
            Move();
        }

        void Look()
        {
            Vector2 look = InputCompat.LookDelta * LookSensitivity;

            _yaw += look.x;
            _pitch = Mathf.Clamp(_pitch - look.y, -89f, 89f);
            Face();
        }

        /// <summary>Turn to look at a point.</summary>
        public void LookAt(Vector3 point)
        {
            Vector3 along = point - Head.position;
            _yaw = Mathf.Atan2(along.x, along.z) * Mathf.Rad2Deg;
            _pitch = Mathf.Clamp(-Mathf.Atan2(along.y, new Vector2(along.x, along.z).magnitude) * Mathf.Rad2Deg, -89f, 89f);
            Face();
        }

        void Face()
        {
            transform.rotation = Quaternion.Euler(0f, _yaw, 0f);
            if (Head != null) Head.localRotation = Quaternion.Euler(_pitch, 0f, 0f);
        }

        void Move()
        {
            // A server will not walk anyone further than this in one step, so neither do we.
            float dt = Moved != null ? Mathf.Min(Time.deltaTime, MoveCommand.Longest) : Time.deltaTime;
            MoveCommand keys = Script != null ? Script() : new MoveCommand();
            MoveCommand move = Script != null
                ? MoveCommand.From(dt, _yaw, _pitch, keys.X, keys.Z, keys.Jump, keys.Sprint)
                : MoveCommand.From(dt, _yaw, _pitch, InputCompat.MoveX, InputCompat.MoveZ, InputCompat.Jump, InputCompat.Shift);

            _body.WalkSpeed = WalkSpeed;
            _body.SprintSpeed = SprintSpeed;
            _body.JumpSpeed = JumpSpeed;
            _body.Gravity = Gravity;
            _body.MaxStandUpStep = MaxStandUpStep;
            _body.Run(move, Underfoot != null ? Underfoot(_body.Feet) : TerrainCollider);
            if (Moved != null) Moved(move);
        }
    }
}
