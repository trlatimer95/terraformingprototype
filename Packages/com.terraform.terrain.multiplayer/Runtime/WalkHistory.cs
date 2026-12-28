using System.Collections.Generic;
using UnityEngine;
using Terraform.Core;
using Terraform.Play;

namespace Terraform.Net
{
    /// <summary>
    /// Steps taken here that the server has not yet confirmed. It says where it had us after one of them;
    /// if that is not where we had ourselves, we start from theirs and walk everything since again.
    /// </summary>
    sealed class WalkHistory
    {
        struct Step
        {
            public MoveCommand Move;
            public BodyState After;
            public float At;
        }

        /// <summary>How far the server's idea of where we are may be from ours before we take theirs.</summary>
        const float Tolerance = 0.05f;
        const int MostSteps = 150;      // what one packet can carry

        readonly PlayerBody _body;
        readonly System.Func<Vector3, Collider> _underfoot;
        readonly List<Step> _steps = new List<Step>();
        uint _number;

        public WalkHistory(PlayerBody body, System.Func<Vector3, Collider> underfoot) { _body = body; _underfoot = underfoot; }

        public bool Any { get { return _steps.Count > 0; } }
        public int Corrections;
        public float WorstCorrection;
        public float DelayMs { get; private set; }

        public void Took(MoveCommand move)
        {
            move.Number = ++_number;
            if (_steps.Count >= 600) _steps.RemoveAt(0);       // several seconds without a word from the server
            _steps.Add(new Step { Move = move, After = _body.State, At = Time.realtimeSinceStartup });
        }

        /// <summary>Everything the server has not yet said it walked, so a lost packet costs nothing.</summary>
        public void Write(ByteWriter w)
        {
            int first = Mathf.Max(0, _steps.Count - MostSteps);
            w.Byte((byte)NetMessage.Moves);
            w.Count(_steps[first].Move.Number);
            w.Count(_steps.Count - first);
            for (int i = first; i < _steps.Count; i++) _steps[i].Move.Write(w);
        }

        /// <summary>Returns how far this moved the body.</summary>
        public Vector3 Settle(uint walked, BodyState theirs)
        {
            int i = _steps.FindIndex(s => s.Move.Number == walked);
            if (i < 0) return Vector3.zero;
            DelayMs = Mathf.Lerp(DelayMs, (Time.realtimeSinceStartup - _steps[i].At) * 1000f, DelayMs == 0f ? 1f : 0.1f);
            float off = (_steps[i].After.Feet - theirs.Feet).magnitude;
            _steps.RemoveRange(0, i);           // the one compared stays: standing still repeats it
            if (off <= Tolerance) return Vector3.zero;

            Corrections++;
            WorstCorrection = Mathf.Max(WorstCorrection, off);
            Vector3 was = _body.Feet;
            _body.State = theirs;
            _steps[0] = new Step { Move = _steps[0].Move, After = theirs, At = _steps[0].At };
            for (int k = 1; k < _steps.Count; k++)
            {
                _body.Run(_steps[k].Move, _underfoot(_body.Feet));
                _steps[k] = new Step { Move = _steps[k].Move, After = _body.State, At = _steps[k].At };
            }
            return _body.Feet - was;
        }
    }
}
