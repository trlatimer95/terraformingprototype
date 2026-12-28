using UnityEngine;
using Terraform.Net;

namespace Terraform.Play
{
    /// <summary>Everything that decides where a body goes next.</summary>
    public struct BodyState
    {
        public Vector3 Feet;
        public float Fall;
        public bool Grounded;
    }

    /// <summary>
    /// How a player's body moves: walking, jumping, falling, and being lifted when ground rises under it.
    /// No keyboard, camera or scene, so the player's own controller and the server's copy of every player
    /// run the same steps and end up in the same place.
    /// </summary>
    public sealed class PlayerBody
    {
        public readonly CharacterController Capsule;

        public float Speed = 4.5f;
        public float WalkSpeed = 4.5f;
        public float SprintSpeed = 8.5f;
        public float JumpSpeed = 5f;
        public float Gravity = -20f;

        /// <summary>Largest rise the player is lifted over when ground is raised underfoot.</summary>
        public float MaxStandUpStep = 1.5f;

        float _vy;
        bool _grounded;

        public PlayerBody(CharacterController capsule) { Capsule = capsule; }

        public Vector3 Feet { get { return Capsule.transform.position; } }
        public bool Grounded { get { return _grounded; } }

        /// <summary>The one shape every player has.</summary>
        public static CharacterController AddCapsule(GameObject go)
        {
            var cc = go.AddComponent<CharacterController>();
            cc.height = 1.8f;
            cc.radius = 0.3f;
            cc.center = new Vector3(0f, 0.9f, 0f);
            cc.slopeLimit = 55f;
            cc.stepOffset = 0.45f;
            cc.skinWidth = 0.02f;
            return cc;
        }

        /// <summary>
        /// One step. <paramref name="wish"/> is the way to walk, at most one long;
        /// <paramref name="underfoot"/> is the collider that holds the ground here, brick or terrain.
        /// </summary>
        public void Step(Vector3 wish, bool jump, Collider underfoot, float dt)
        {
            if (wish.sqrMagnitude > 1f) wish.Normalize();

            if (_grounded)
            {
                if (_vy < 0f) _vy = -2f;                        // keep it pinned to slopes
                if (jump) _vy = JumpSpeed;
            }

            _vy += Gravity * dt;
            Capsule.Move((wish * Speed + Vector3.up * _vy) * dt);
            _grounded = Capsule.isGrounded;
            ResolveGroundRise(underfoot);
        }

        public void Teleport(Vector3 feet)
        {
            Capsule.enabled = false;
            Capsule.transform.position = feet;
            Capsule.enabled = true;
            _vy = 0f;
            _grounded = false;
        }

        /// <summary>One frame of someone's keys. The player's game and the server both walk through this.</summary>
        public void Run(MoveCommand move, Collider underfoot)
        {
            Speed = move.Sprint ? SprintSpeed : WalkSpeed;
            Step(Quaternion.Euler(0f, move.Yaw, 0f) * new Vector3(move.X, 0f, move.Z), move.Jump, underfoot, move.Seconds);
        }

        public BodyState State
        {
            get { return new BodyState { Feet = Feet, Fall = _vy, Grounded = _grounded }; }
            set
            {
                Teleport(value.Feet);
                _vy = value.Fall;
                _grounded = value.Grounded;
            }
        }

        /// <summary>
        /// Raising the ground under your own feet is the first thing anyone tries. The
        /// mesh moves but the capsule does not, so without this the controller ends up
        /// embedded in the terrain and jitters. Lift, never drop -- falling is gravity's job.
        /// </summary>
        void ResolveGroundRise(Collider underfoot)
        {
            // The collider is asked directly rather than raycast by layer: the body's own capsule
            // would otherwise intercept the probe.
            if (underfoot == null) return;

            Vector3 at = Capsule.transform.position;
            float probeHeight = MaxStandUpStep + 0.5f;
            var ray = new Ray(at + Vector3.up * probeHeight, Vector3.down);

            RaycastHit hit;
            if (!underfoot.Raycast(ray, out hit, probeHeight + 0.5f)) return;

            float rise = hit.point.y - at.y;
            if (rise <= 0.05f || rise > MaxStandUpStep) return;

            Capsule.enabled = false;
            Capsule.transform.position = new Vector3(at.x, hit.point.y + 0.02f, at.z);
            Capsule.enabled = true;

            if (_vy < 0f) _vy = 0f;
        }
    }
}
