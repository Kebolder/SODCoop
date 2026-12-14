using System;
using UnityEngine;

namespace SodCoop
{
    // Movement arrives late, unevenly and with gaps. So it is sent with the sender's time on it and shown a moment in the past,
    // between two known positions, at the pace it really had. How far in the past follows from how unevenly packets come in.
    internal static partial class Net
    {
        static readonly System.Diagnostics.Stopwatch wireClock = System.Diagnostics.Stopwatch.StartNew();
        static double NowMs() { return wireClock.Elapsed.TotalMilliseconds; }
        static double frameMs; // one time for the whole frame: how long the rest of it takes must not show in the movement
        static uint StampNow() { return (uint)frameMs; }

        /// <summary>Packets that overtake each other: false for one older than what is already here. A big step back means the sender restarted.</summary>
        static bool Newer(uint stamp, ref uint last)
        {
            int d = (int)(stamp - last);
            if (last != 0 && d <= 0 && d > -5000) return false;
            last = stamp;
            return true;
        }

        /// <summary>What the sender's clock shows, seen from here. Learned from the packets: the quickest ones tell the difference, the others how much they vary.</summary>
        sealed class PeerClock
        {
            double off; bool has; int lateInARow;
            public float Jitter;

            public double Now { get { return frameMs - off; } }

            public void Note(uint stamp)
            {
                double d = NowMs() - stamp;
                if (!has || Math.Abs(d - off) > 2000) { has = true; off = d; Jitter = 0f; lateInARow = 0; return; }
                if (d < off) off = d; else off += (d - off) * 0.005;
                float late = (float)(d - off);
                if (late > 200f) // a hiccup is not worth a longer delay, a line that stays slower is a new normal
                {
                    if (++lateInARow >= 10) { off = d; lateInARow = 0; }
                    return;
                }
                lateInARow = 0;
                Jitter = late > Jitter ? late : Jitter + (late - Jitter) * 0.02f;
            }
        }

        /// <summary>The last few known poses of one thing and the pose to show now.</summary>
        sealed class Track
        {
            struct Pose { public double t; public Vector3 p; public Quaternion q; public float s; }
            readonly Pose[] known = new Pose[16]; // must reach back over the longest delay, also at the quickest rate
            int n;
            float every = 100f; // ms between two poses
            double play, seenAt, stillSince; bool playing;
            Vector3 offP; Quaternion offQ = Quaternion.identity; bool off; // what is still to be evened out after a correction

            public bool Empty { get { return n == 0; } }
            public float Speed { get; private set; } // in the pose shown last: how fast the legs go, for who was added with a speed
            public float Pace { get; private set; } // and how many meters a second the thing is shown to move over the ground

            /// <summary>Nothing will move any more until the next pose comes.</summary>
            public bool Resting { get { return n > 0 && playing && !off && play > stillSince + 150; } }

            /// <summary>A step longer than jump is shown as one, not as a very fast walk.</summary>
            public void Add(uint stamp, float everyMs, Vector3 p, Quaternion q, float jump, float speed = 0f)
            {
                double t = stamp;
                if (n > 0 && t < known[n - 1].t - 5000) n = 0;
                else if (n > 0 && t <= known[n - 1].t) return;
                if (n > 0 && (p - known[n - 1].p).sqrMagnitude > jump * jump) n = 0;
                every = everyMs;
                if (n == 0 || p != known[n - 1].p || q != known[n - 1].q || speed != known[n - 1].s) stillSince = t;
                if (n == 0) { off = false; known[n++] = new Pose { t = t, p = p, q = q, s = speed }; return; }

                bool guessed = playing && play > known[n - 1].t;
                Vector3 wasP = default; Quaternion wasQ = default;
                if (guessed) At(play, out wasP, out wasQ);
                if (n == known.Length) { Array.Copy(known, 1, known, 0, n - 1); n--; }
                known[n++] = new Pose { t = t, p = p, q = q, s = speed };
                if (!guessed) return;
                Vector3 isP; Quaternion isQ; At(play, out isP, out isQ);
                Ease(wasP - isP, wasQ * Quaternion.Inverse(isQ));
            }

            /// <summary>The thing is shown somewhere else than it should be: lead it back smoothly.</summary>
            public void Ease(Vector3 dp, Quaternion dq)
            {
                offP = off ? offP + dp : dp;
                offQ = off ? offQ * dq : dq;
                off = true;
            }

            public bool Show(PeerClock clock, out Vector3 p, out Quaternion q)
            {
                p = default; q = Quaternion.identity;
                if (n == 0) return false;
                double step = frameMs - seenAt; seenAt = frameMs;
                double want = clock.Now - Math.Min(Math.Max(1.5 * every + clock.Jitter + 10, 40), 1000), behind = want - play;
                if (!playing || Math.Abs(behind) > 1000) { play = want; playing = true; }
                else play += step * (1 + Math.Min(Math.Max(behind / 200, -0.25), 0.25)); // catch up without a visible jump
                At(play, out p, out q);
                if (!off) return true;
                float left = Mathf.Exp(-0.012f * (float)step);
                offP *= left; offQ = Quaternion.Slerp(Quaternion.identity, offQ, left);
                if (offP.sqrMagnitude < 0.00001f && offQ.w * offQ.w > 0.99999f) { off = false; return true; }
                p += offP; q = offQ * q;
                return true;
            }

            void At(double t, out Vector3 p, out Quaternion q)
            {
                int i = n - 1;
                while (i > 0 && known[i - 1].t > t) i--;
                var b = known[i];
                p = b.p; q = b.q; Speed = b.s; Pace = 0f;
                if (i == 0) return;
                var a = known[i - 1];
                // whoever stands still is not sent all the time: the step began shortly before its end, not when the last pose was sent
                double span = Math.Min(b.t - a.t, 2.5 * every);
                float k = (float)((t - (b.t - span)) / span);
                if (k > 0f && t - b.t < Math.Min(every, 150)) Pace = new Vector2(b.p.x - a.p.x, b.p.z - a.p.z).magnitude * 1000f / (float)span;
                if (k <= 1f) { p = Vector3.Lerp(a.p, b.p, k); q = Quaternion.Slerp(a.q, b.q, k); Speed = Mathf.Lerp(a.s, b.s, k); }
                else p = b.p + (b.p - a.p) * (float)(Math.Min(t - b.t, Math.Min(every, 150)) / span); // nothing newer is here yet: go on a little
            }
        }
    }
}
