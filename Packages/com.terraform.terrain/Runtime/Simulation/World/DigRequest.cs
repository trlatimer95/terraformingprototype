using UnityEngine;
using Terraform.Core;

namespace Terraform.Simulation
{
    public enum DigAction : byte { Dig, Drop, Level, Mine, Flatten }

    public enum DigOutcome : byte
    {
        /// <summary>The ground changed, and the player's pack with it.</summary>
        Applied,

        /// <summary>The ground's own rules said no, or there was nothing to take.</summary>
        Refused,

        OutOfReach,
        NotInSight,
        TooFast,

        /// <summary>Not something an honest client can send.</summary>
        Invalid,
    }

    /// <summary>What a player asks for. Everything in it is a claim until the server has checked it.</summary>
    public struct DigRequest
    {
        /// <summary>Counts up from one for each player. A number sent twice is answered twice and done once.</summary>
        public uint Number;
        public DigAction Action;

        /// <summary>The plot aimed at, for a shovel.</summary>
        public int Vx, Vz;

        /// <summary>The site being levelled, for Level. Flatten uses only its height.</summary>
        public LevelSite Site;

        /// <summary>The first solid ground under the crosshair and the way the player is looking, for a pick.</summary>
        public Vector3 Aim, Direction;

        public float Bite;
        public bool Selective;
    }

    public struct DigReply
    {
        public uint Number;
        public DigOutcome Outcome;
        public string Reason;

        /// <summary>What went into the pack, or out of it for a drop.</summary>
        public BlockMix Material;

        /// <summary>The plot that moved. Levelling picks its own.</summary>
        public int Vx, Vz;

        public bool Applied { get { return Outcome == DigOutcome.Applied; } }
    }

    /// <summary>Ground about to move, or that just has: who, how, and where in the world.</summary>
    public struct GroundWork
    {
        /// <summary>A server's number for the player, or 0 when there is only one.</summary>
        public int Player;
        public DigAction Action;

        /// <summary>For permission, the ground that would be worked. For news of a change, everything that may have moved.</summary>
        public Bounds Area;

        /// <summary>What was moved, once it has been.</summary>
        public BlockMix Material;
    }
}
