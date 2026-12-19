using System.Collections.Generic;

namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// Snapshot passed to an <c>AddVariableWatch</c> callback. A name that
    /// has not been read yet returns 0, matching the memory-watch rule that
    /// an uncached read is 0.
    /// </summary>
    public sealed class VariableStore
    {
        readonly Dictionary<string, object> mValues;

        public VariableStore(Dictionary<string, object> values)
        {
            mValues = values ?? new Dictionary<string, object>();
        }

        public object ReadVariable(string name)
        {
            if (!string.IsNullOrEmpty(name) && mValues.TryGetValue(name, out object value) && value != null)
            {
                // A sized variable is stored as bytes. Hand Lua an object it
                // can index. A raw byte array becomes opaque userdata.
                if (value is byte[] bytes)
                    return new PcBytes(bytes);
                return value;
            }

            return 0L;
        }
    }
}
