using System.Collections.Generic;

namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// A live read of one PC process. Addresses passed to
    /// <see cref="ReadVirtual"/> are virtual addresses in that process.
    /// Pack addresses are not virtual addresses. The pack names a module
    /// and an offset, and <see cref="PcMemoryReader"/> adds the module base.
    /// </summary>
    public interface IProcessMemory
    {
        /// <summary>False when the process has exited or the handle is closed.</summary>
        bool IsAlive { get; }

        /// <summary>False when the process is 32-bit. Pointers are 4 bytes then, 8 otherwise.</summary>
        bool Is64Bit { get; }

        /// <summary>File name of the process's main module, such as "Game.exe".</summary>
        string MainModuleName { get; }

        /// <summary>
        /// Resolves a module file name to its current base. A null or empty
        /// name means the main module. Matching ignores case and a trailing
        /// ".exe", so "Game" and "Game.exe" find the same module.
        /// </summary>
        bool TryGetModuleBase(string moduleName, out ulong baseAddress);

        /// <summary>Reads <paramref name="buffer"/>.Length bytes at a virtual address.</summary>
        bool ReadVirtual(ulong address, byte[] buffer);
    }

    /// <summary>
    /// Provider that can expose the process it is attached to. SNES and NWA
    /// providers do not implement this.
    /// </summary>
    public interface IProcessMemorySource
    {
        IProcessMemory ProcessMemory { get; }
    }

    /// <summary>
    /// One range to read. <see cref="Offset"/> is a module offset unless
    /// <see cref="Absolute"/> is set. <see cref="PointerOffsets"/> is a
    /// Cheat Engine chain: read a pointer, add the next offset, and repeat.
    /// The last offset is not dereferenced. <see cref="Size"/> is the number
    /// of bytes to read at the final address.
    /// </summary>
    public sealed class PcReadRequest
    {
        public string Module { get; set; }
        public ulong Offset { get; set; }
        public bool Absolute { get; set; }
        public IReadOnlyList<ulong> PointerOffsets { get; set; }
        public int Size { get; set; }
    }

    /// <summary>Bytes from one <see cref="PcReadRequest"/>. <see cref="Ok"/> is false when that range missed.</summary>
    public struct PcReadResult
    {
        public bool Ok;
        public byte[] Data;
    }

    /// <summary>
    /// One range to write. The address rule matches <see cref="PcReadRequest"/>.
    /// <see cref="Data"/> is written at the final address.
    /// </summary>
    public sealed class PcWriteRequest
    {
        public string Module { get; set; }
        public ulong Offset { get; set; }
        public bool Absolute { get; set; }
        public IReadOnlyList<ulong> PointerOffsets { get; set; }
        public byte[] Data { get; set; }
    }

    /// <summary>
    /// Reads several ranges in one call. A process reader that talks to
    /// another program implements this so a poll does not make one call per
    /// variable. <see cref="IProcessMemory"/> stays the single-read surface.
    /// </summary>
    public interface IBatchProcessMemory
    {
        /// <summary>
        /// Fills <paramref name="results"/>, one entry per request. Returns
        /// false when the process is gone or the reader cannot be reached.
        /// A missed range sets that entry's <see cref="PcReadResult.Ok"/> to
        /// false and does not fail the call.
        /// </summary>
        bool TryReadRanges(IReadOnlyList<PcReadRequest> requests, PcReadResult[] results);
    }
}
