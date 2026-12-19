using System;
using System.Collections.Generic;

namespace EmoTracker.Data.AutoTracking
{
    /// <summary>
    /// Turns a pack memory map into values by reading a process.
    /// Integer results are returned as <see cref="long"/>. Floating results
    /// are returned as <see cref="double"/>. A missing value is not stored,
    /// so a failed pointer chase does not wipe the last good value.
    /// </summary>
    public static class PcMemoryReader
    {
        public static bool TryReadModuleRange(IProcessMemory process, string moduleName, ulong offset, byte[] buffer)
        {
            if (process == null || buffer == null || buffer.Length == 0)
                return false;
            if (!process.IsAlive)
                return false;
            if (!process.TryGetModuleBase(moduleName, out ulong moduleBase))
                return false;

            return process.ReadVirtual(unchecked(moduleBase + offset), buffer);
        }

        public static bool TryReadVariable(PcMemoryVariable variable, PcMemoryMap map, IProcessMemory process, out object value)
        {
            value = null;
            if (variable == null || process == null || !process.IsAlive)
                return false;
            if (!TryResolveAddress(variable, map, process, out ulong address))
                return false;

            int size = ReadSize(variable);
            byte[] buffer = new byte[size];
            if (!process.ReadVirtual(address, buffer))
                return false;

            return TryDecode(variable, buffer, out value);
        }

        /// <summary>
        /// Reads <paramref name="names"/> into <paramref name="current"/>.
        /// Names whose read failed keep the previous value and are not listed
        /// in <paramref name="changed"/>. Returns false when the process is
        /// gone. A null pointer inside a live process still returns true.
        /// </summary>
        public static bool Collect(
            PcMemoryMap map,
            IProcessMemory process,
            IReadOnlyList<string> names,
            IReadOnlyDictionary<string, object> previous,
            Dictionary<string, object> current,
            List<string> changed)
        {
            if (current == null)
                throw new ArgumentNullException(nameof(current));
            if (changed == null)
                throw new ArgumentNullException(nameof(changed));

            current.Clear();
            changed.Clear();

            if (process == null || !process.IsAlive)
                return false;

            if (names == null)
                return true;

            if (process is IBatchProcessMemory batch)
                return CollectBatch(map, batch, names, previous, current, changed);

            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                if (string.IsNullOrEmpty(name))
                    continue;

                PcMemoryVariable variable = map?.Find(name);
                if (variable == null)
                    continue;

                if (!TryReadVariable(variable, map, process, out object value))
                {
                    if (previous != null && previous.TryGetValue(name, out object old))
                        current[name] = old;
                    continue;
                }

                current[name] = value;
                RememberChange(previous, name, value, changed);
            }

            return true;
        }

        static bool CollectBatch(
            PcMemoryMap map,
            IBatchProcessMemory batch,
            IReadOnlyList<string> names,
            IReadOnlyDictionary<string, object> previous,
            Dictionary<string, object> current,
            List<string> changed)
        {
            var requests = new List<PcReadRequest>();
            var requested = new List<string>();
            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                if (string.IsNullOrEmpty(name))
                    continue;

                PcMemoryVariable variable = map?.Find(name);
                if (variable == null)
                    continue;

                requests.Add(ToRequest(variable, map));
                requested.Add(name);
            }

            var hits = new PcReadResult[requests.Count];
            if (!batch.TryReadRanges(requests, hits))
                return false;

            for (int i = 0; i < requested.Count; i++)
            {
                string name = requested[i];
                PcMemoryVariable variable = map.Find(name);
                if (i >= hits.Length || !hits[i].Ok || !TryDecode(variable, hits[i].Data, out object value))
                {
                    if (previous != null && previous.TryGetValue(name, out object old))
                        current[name] = old;
                    continue;
                }

                current[name] = value;
                RememberChange(previous, name, value, changed);
            }

            return true;
        }

        public static PcReadRequest ToRequest(PcMemoryVariable variable, PcMemoryMap map)
        {
            string module = variable.Module;
            if (string.IsNullOrEmpty(module))
                module = map?.Module;

            ulong[] offsets = null;
            if (variable.PointerOffsets != null && variable.PointerOffsets.Count > 0)
            {
                offsets = new ulong[variable.PointerOffsets.Count];
                for (int i = 0; i < offsets.Length; i++)
                    offsets[i] = variable.PointerOffsets[i];
            }

            return new PcReadRequest
            {
                Module = module,
                Offset = variable.Offset,
                Absolute = variable.Absolute,
                PointerOffsets = offsets,
                Size = ReadSize(variable)
            };
        }

        public static int ReadSize(PcMemoryVariable variable)
        {
            if (variable != null && variable.Size > 0)
                return variable.Size;
            return SizeOf(variable == null ? PcValueType.UInt8 : variable.Type);
        }

        static bool TryDecode(PcMemoryVariable variable, byte[] data, out object value)
        {
            value = null;
            int size = ReadSize(variable);
            if (data == null || data.Length != size)
                return false;

            if (variable.Size > 0)
            {
                byte[] copy = new byte[data.Length];
                for (int i = 0; i < data.Length; i++)
                    copy[i] = data[i];
                value = copy;
                return true;
            }

            value = Decode(variable, data);
            return true;
        }

        static void RememberChange(IReadOnlyDictionary<string, object> previous, string name, object value, List<string> changed)
        {
            object prior = null;
            bool known = previous != null && previous.TryGetValue(name, out prior);
            if (!known || !ValuesEqual(prior, value))
                changed.Add(name);
        }

        static bool ValuesEqual(object left, object right)
        {
            if (left is byte[] leftBytes && right is byte[] rightBytes)
            {
                if (leftBytes.Length != rightBytes.Length)
                    return false;
                for (int i = 0; i < leftBytes.Length; i++)
                {
                    if (leftBytes[i] != rightBytes[i])
                        return false;
                }
                return true;
            }

            return Equals(left, right);
        }

        public static bool TryResolveAddress(PcMemoryVariable variable, PcMemoryMap map, IProcessMemory process, out ulong address)
        {
            address = 0;
            if (variable == null || process == null || !process.IsAlive)
                return false;

            if (variable.Absolute)
            {
                address = variable.Offset;
            }
            else
            {
                string module = variable.Module;
                if (string.IsNullOrEmpty(module))
                    module = map?.Module;

                if (!process.TryGetModuleBase(module, out ulong moduleBase))
                    return false;

                address = unchecked(moduleBase + variable.Offset);
            }

            IReadOnlyList<ulong> offsets = variable.PointerOffsets;
            if (offsets == null || offsets.Count == 0)
                return true;

            int pointerSize = process.Is64Bit ? 8 : 4;
            byte[] pointerBytes = new byte[pointerSize];
            for (int i = 0; i < offsets.Count; i++)
            {
                if (!process.ReadVirtual(address, pointerBytes))
                    return false;

                ulong pointer = process.Is64Bit
                    ? ReadUInt64LittleEndian(pointerBytes)
                    : ReadUInt32LittleEndian(pointerBytes);
                if (pointer == 0)
                    return false;

                address = unchecked(pointer + offsets[i]);
            }

            return true;
        }

        public static int SizeOf(PcValueType type)
        {
            switch (type)
            {
                case PcValueType.UInt8:
                case PcValueType.Int8:
                    return 1;
                case PcValueType.UInt16:
                case PcValueType.Int16:
                    return 2;
                case PcValueType.UInt32:
                case PcValueType.Int32:
                case PcValueType.Float:
                    return 4;
                case PcValueType.UInt64:
                case PcValueType.Int64:
                case PcValueType.Double:
                    return 8;
                default:
                    return 1;
            }
        }

        static object Decode(PcMemoryVariable variable, byte[] buffer)
        {
            if (variable.Type == PcValueType.Float)
            {
                byte[] copy = LittleEndianCopy(buffer);
                return (double)BitConverter.ToSingle(copy, 0);
            }

            if (variable.Type == PcValueType.Double)
            {
                byte[] copy = LittleEndianCopy(buffer);
                return BitConverter.ToDouble(copy, 0);
            }

            ulong bits = ReadBits(variable.Type, buffer);
            if (variable.Mask.HasValue)
                bits &= variable.Mask.Value;

            if (variable.Mask.HasValue || IsUnsigned(variable.Type))
            {
                if (bits <= long.MaxValue)
                    return (long)bits;
                return (double)bits;
            }

            return SignExtend(variable.Type, bits);
        }

        static bool IsUnsigned(PcValueType type)
        {
            return type == PcValueType.UInt8
                || type == PcValueType.UInt16
                || type == PcValueType.UInt32
                || type == PcValueType.UInt64;
        }

        static ulong ReadBits(PcValueType type, byte[] buffer)
        {
            switch (type)
            {
                case PcValueType.UInt8:
                case PcValueType.Int8:
                    return buffer[0];
                case PcValueType.UInt16:
                case PcValueType.Int16:
                    return (uint)buffer[0] | ((uint)buffer[1] << 8);
                case PcValueType.UInt32:
                case PcValueType.Int32:
                    return ReadUInt32LittleEndian(buffer);
                default:
                    return ReadUInt64LittleEndian(buffer);
            }
        }

        static long SignExtend(PcValueType type, ulong bits)
        {
            switch (type)
            {
                case PcValueType.Int8:
                    return (sbyte)(byte)bits;
                case PcValueType.Int16:
                    return (short)(ushort)bits;
                case PcValueType.Int32:
                    return (int)(uint)bits;
                default:
                    return (long)bits;
            }
        }

        static byte[] LittleEndianCopy(byte[] buffer)
        {
            if (BitConverter.IsLittleEndian)
                return buffer;

            byte[] copy = new byte[buffer.Length];
            for (int i = 0; i < buffer.Length; i++)
                copy[i] = buffer[buffer.Length - 1 - i];
            return copy;
        }

        static uint ReadUInt32LittleEndian(byte[] buffer)
        {
            return (uint)buffer[0]
                | ((uint)buffer[1] << 8)
                | ((uint)buffer[2] << 16)
                | ((uint)buffer[3] << 24);
        }

        static ulong ReadUInt64LittleEndian(byte[] buffer)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
                value |= (ulong)buffer[i] << (8 * i);
            return value;
        }
    }
}
