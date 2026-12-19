using EmoTracker.Core.DataModel;
using EmoTracker.Core.Services;
using EmoTracker.Data.Scripting;
using NLua;
using System;

namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// A <see cref="MemorySegment"/> whose "fresh data available"
    /// notification routes through a pack-supplied <see cref="LuaFunction"/>.
    /// Created by <see cref="ScriptManager.AddMemoryWatch"/> on behalf of
    /// pack init scripts that call <c>ScriptHost:AddMemoryWatch(...)</c>.
    ///
    /// <para>
    /// <b>Forking:</b> the LuaFunction callback (<see cref="Callback"/>)
    /// is per-state — each fork must point at its own interpreter's
    /// version of the same Lua function. The segment shares
    /// <see cref="ModelTypeBase.ImmutableData"/> (and thus
    /// DefinitionId) with its source via the base
    /// <see cref="MemorySegment.OnForked"/>; the callback itself is
    /// re-cloned through the fork's <see cref="LuaStateCloner"/> by
    /// <see cref="ScriptManager.RewireForkedLuaSegment"/> after the main
    /// clone walk completes (same shape used for <see cref="LuaItem"/>
    /// callbacks).
    /// </para>
    ///
    /// <para>
    /// The Lua callback is dispatched onto the UI thread (so pack code
    /// can safely manipulate model objects) and wrapped in a
    /// <see cref="LocationDatabase.SuspendRefreshScope"/> so a single
    /// memory-segment update invalidates accessibility once at the end
    /// rather than per-mutation.
    /// </para>
    /// </summary>
    public class LuaMemorySegment : MemorySegment
    {
        // The Lua function the pack registered as this segment's update
        // callback. Holds a reference into the OWNING state's Lua
        // interpreter — must be re-cloned through the fork's cloner when
        // the segment forks (see ScriptManager.RewireForkedLuaSegment).
        LuaFunction mCallback;
        // Last callback exception reported to the pack log. A throw leaves
        // the segment dirty, so the next poll runs the callback again.
        // The same exception is written once, until a call succeeds.
        string mCallbackError;

        public LuaFunction Callback
        {
            get { return mCallback; }
            set { mCallback = value; }
        }

        public LuaMemorySegment(string name, ulong startAddress, ulong length, int period = 500)
            : base(name, startAddress, length, period)
        {
        }

        public LuaMemorySegment() : base()
        {
        }

        protected override void OnSegmentDataUpdated()
        {
            var state = this.OwnerState as Sessions.TrackerState;
            if (state == null) return;
            var scripts = state.Scripts;
            if (scripts == null) return;
            if (mCallback == null) return;

            // Memory polling fires on a worker thread. The callback may
            // mutate items / locations, both of which expect UI-thread
            // affinity for INPC + accessibility-refresh dispatch. Marshal
            // through the dispatcher and wrap in a SuspendRefreshScope so
            // a single batch of mutations triggers one refresh.
            Dispatch.BeginInvoke(() =>
            {
                try
                {
                    // Re-read mCallback at execution time. A pack reload
                    // between the queue-time check above and now would have
                    // torn down our Lua state and called Dispose() on this
                    // segment (which nulls mCallback). Invoking SafeCall
                    // with a LuaFunction whose underlying state is closed
                    // hangs the UI thread inside NLua — issue #93.
                    var liveCallback = mCallback;
                    if (liveCallback == null) return;
                    if (!scripts.IsLuaLoaded) return;
                    object[] result;
                    using (new LocationDatabase.SuspendRefreshScope(state.Locations))
                    {
                        result = scripts.SafeCall(liveCallback, this);
                    }
                    bool succeeded = result != null && result.Length > 0
                        && result[0] != null && !(result[0] is bool b && !b);
                    if (succeeded)
                    {
                        Dirty = false;
                        mCallbackError = null;
                    }
                }
                catch (Exception ex)
                {
                    string text = ex.GetType().FullName + ": " + ex.Message;
                    if (string.Equals(mCallbackError, text, StringComparison.Ordinal))
                        return;

                    scripts.OutputException(ex);
                    mCallbackError = text;
                }
            });
        }

        protected override void OnForked(ModelTypeBase source)
        {
            base.OnForked(source);
            // mCallback is intentionally NOT copied here — it's a
            // LuaFunction bound to the SOURCE's interpreter. The fork's
            // ScriptManager calls RewireForkedLuaSegment after the
            // LuaStateCloner runs to clone the callback onto the fork's
            // interpreter and assign it via the Callback property.
        }

        public override void Dispose()
        {
            try { mCallback?.Dispose(); } catch { }
            mCallback = null;
            base.Dispose();
        }
    }
}
