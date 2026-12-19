namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// A byte range from a memory.json variable that set <c>size</c>.
    /// NLua exposes this to a pack as an object: <c>value.Length</c> and
    /// <c>value:Get(index)</c>. The index is 1-based, matching Lua.
    /// </summary>
    public sealed class PcBytes
    {
        readonly byte[] mData;

        public PcBytes(byte[] data)
        {
            mData = data ?? new byte[0];
        }

        public int Length
        {
            get { return mData.Length; }
        }

        public int Get(int index)
        {
            if (index < 1 || index > mData.Length)
                return 0;
            return mData[index - 1];
        }
    }
}