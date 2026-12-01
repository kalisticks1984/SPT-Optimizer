using UnityEngine;

namespace SPTOptimizer.Client.Patches
{
    /// <summary>
    /// The real time of the current frame, the same no matter where it's read from. Time.deltaTime returns the fixed
    /// step inside FixedUpdate, and some throttled code (SAIN's vision coroutine, bodies on the FixedUpdate queue) runs
    /// there first in a frame.
    /// </summary>
    internal static class FrameClock
    {
        private static int _frame = -1;
        private static float _last;
        private static float _delta;

        public static float Delta
        {
            get
            {
                var frame = Time.frameCount;
                if (frame != _frame)
                {
                    var now = Time.realtimeSinceStartup;
                    _delta = _frame < 0 ? 0f : Mathf.Clamp(now - _last, 0f, 0.25f);
                    _last = now;
                    _frame = frame;
                }

                return _delta;
            }
        }
    }
}
