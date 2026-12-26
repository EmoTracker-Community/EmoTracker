using EmoTracker.Core.Services;
using EmoTracker.Data.Locations;
using EmoTracker.Data.Packages;
using EmoTracker.Data.Sessions;
using NLua;
using System;
using System.Collections.Generic;

namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// Polls named variables from the pack's memory.json and calls a Lua
    /// function when one of them changes. The callback shape matches
    /// PopTracker's variable watch: <c>function(store, changedNames)</c>.
    /// The values themselves come from the PC process, not from a
    /// websocket the game has to host.
    /// </summary>
    public sealed class LuaVariableWatch : IUpdateWithConnector, IDisposable
    {
        readonly string mName;
        readonly List<string> mVariableNames;
        readonly int mPeriod;
        readonly Dictionary<string, object> mValues = new Dictionary<string, object>();
        DateTime mLastUpdate;
        bool mForceCallback;
        // Last callback exception reported to the pack log. The watch
        // retries after a throw. The same exception is written once,
        // until a call succeeds.
        string mCallbackError;
        LuaFunction mCallback;

        public LuaVariableWatch(string name, IReadOnlyList<string> variableNames, int period)
        {
            mName = string.IsNullOrWhiteSpace(name) ? "variables" : name;
            mVariableNames = new List<string>();
            if (variableNames != null)
            {
                for (int i = 0; i < variableNames.Count; i++)
                {
                    if (!string.IsNullOrWhiteSpace(variableNames[i]))
                        mVariableNames.Add(variableNames[i]);
                }
            }

            mPeriod = period > 0 ? period : 250;
        }

        public string Name
        {
            get { return mName; }
        }

        public int Period
        {
            get { return mPeriod; }
        }

        public IReadOnlyList<string> VariableNames
        {
            get { return mVariableNames; }
        }

        public LuaFunction Callback
        {
            get { return mCallback; }
            set { mCallback = value; }
        }

        internal TrackerState State { get; set; }

        internal LuaVariableWatch CreateForkShell()
        {
            return new LuaVariableWatch(mName, mVariableNames, mPeriod);
        }

        [LuaHide]
        public void MarkDirty()
        {
            lock (this)
            {
                mForceCallback = true;
                // Start and reconnect call this so the next poll does not
                // wait out Period. A callback that returns false also leaves
                // mForceCallback set, but that retry uses the stamp.
                mLastUpdate = default;
            }
        }

        [LuaHide]
        public bool ShouldUpdate(DateTime now)
        {
            // Callers pass local time. This watch stores UTC, so the
            // argument is replaced before it is compared.
            now = DateTime.UtcNow;
            lock (this)
            {
                // mForceCallback still means "invoke even if no value
                // changed". It does not skip Period. A callback that
                // returns false would otherwise run on every 30 ms tick.
                if (mLastUpdate == default || mLastUpdate > now)
                    return true;

                return (now - mLastUpdate).TotalMilliseconds >= mPeriod;
            }
        }

        [LuaHide]
        public MemoryUpdateResult UpdateWithConnector(IAutoTrackingProvider provider, PackageManager.Game game)
        {
            try
            {
                IProcessMemory memory = null;
                if (provider is IProcessMemorySource source)
                    memory = source.ProcessMemory;
                if (memory == null)
                    memory = provider?.DefaultDevice as IProcessMemory;

                // Another provider is selected. Leave it alone.
                if (memory == null)
                    return MemoryUpdateResult.Success;

                if (!memory.IsAlive)
                    return MemoryUpdateResult.Error;

                PcMemoryMap map = State?.PackageInstance?.GamePackage?.MemoryMap;
                var current = new Dictionary<string, object>();
                var changed = new List<string>();
                Dictionary<string, object> previous;
                lock (this)
                    previous = new Dictionary<string, object>(mValues);

                if (!PcMemoryReader.Collect(map, memory, mVariableNames, previous, current, changed))
                    return MemoryUpdateResult.Error;

                bool force;
                lock (this)
                {
                    mValues.Clear();
                    foreach (var pair in current)
                        mValues[pair.Key] = pair.Value;

                    mLastUpdate = DateTime.UtcNow;
                    force = mForceCallback;
                    if (changed.Count == 0 && !force)
                        mForceCallback = false;
                }

                if (changed.Count == 0 && !force)
                    return MemoryUpdateResult.Success;

                DispatchCallback(current, changed);
                return MemoryUpdateResult.Success;
            }
            catch
            {
                return MemoryUpdateResult.Error;
            }
        }

        void DispatchCallback(Dictionary<string, object> values, List<string> changed)
        {
            var state = State;
            var scripts = state?.Scripts;
            if (scripts == null || mCallback == null)
                return;

            var snapshot = new Dictionary<string, object>(values);
            var changedCopy = new List<string>(changed);
            Dispatch.BeginInvoke(() =>
            {
                try
                {
                    var liveCallback = mCallback;
                    if (liveCallback == null || !scripts.IsLuaLoaded)
                        return;

                    object[] result;
                    using (new LocationDatabase.SuspendRefreshScope(state.Locations))
                    {
                        result = scripts.RaiseVariableWatch(liveCallback, new VariableStore(snapshot), changedCopy);
                    }

                    // No return, and an explicit nil, are success. Only
                    // `return false` asks for another callback.
                    bool returnedFalse = result != null && result.Length > 0
                        && result[0] is bool declined && !declined;
                    lock (this)
                    {
                        mForceCallback = returnedFalse;
                        if (!returnedFalse)
                            mCallbackError = null;
                    }
                }
                catch (Exception ex)
                {
                    // The new values are already stored. Without forcing
                    // another callback, the next poll sees no difference
                    // and this one never runs again. Log the exception
                    // once until a call succeeds.
                    string text = ex.GetType().FullName + ": " + ex.Message;
                    bool report;
                    lock (this)
                    {
                        mForceCallback = true;
                        report = !string.Equals(mCallbackError, text, StringComparison.Ordinal);
                    }

                    if (!report)
                        return;

                    scripts.OutputException(ex);
                    lock (this)
                        mCallbackError = text;
                }
            });
        }

        public void Dispose()
        {
            try { mCallback?.Dispose(); } catch { }
            mCallback = null;
        }
    }
}
