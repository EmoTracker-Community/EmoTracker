using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace EmoTracker.Data.AutoTracking
{
    public enum PcValueType
    {
        UInt8,
        Int8,
        UInt16,
        Int16,
        UInt32,
        Int32,
        UInt64,
        Int64,
        Float,
        Double
    }

    /// <summary>
    /// One named value from a pack's memory.json. The address is a module
    /// offset unless <see cref="Absolute"/> is set. <see cref="PointerOffsets"/>
    /// is a Cheat Engine style chain: start at the address, read a pointer,
    /// add the next offset, and repeat. The last offset is not dereferenced.
    /// The value is read at the final address.
    /// </summary>
    public sealed class PcMemoryVariable
    {
        public string Name { get; internal set; }

        /// <summary>Module file name. Null uses the map's module, then the process main module.</summary>
        public string Module { get; internal set; }

        public ulong Offset { get; internal set; }

        /// <summary>When true, <see cref="Offset"/> is a raw virtual address and <see cref="Module"/> is ignored.</summary>
        public bool Absolute { get; internal set; }

        public IReadOnlyList<ulong> PointerOffsets { get; internal set; }

        public PcValueType Type { get; internal set; }

        /// <summary>
        /// When greater than zero, the watch is a byte range of this length
        /// at the resolved address. <see cref="Type"/> and <see cref="Mask"/>
        /// are not applied. Zero means the type's width.
        /// </summary>
        public int Size { get; internal set; }

        /// <summary>Applied to integer results with a bitwise AND. Null means the full value.</summary>
        public ulong? Mask { get; internal set; }
    }

    /// <summary>
    /// Pack file <c>memory.json</c>. Names the process and the values the
    /// autotracker should publish to <c>ScriptHost:AddVariableWatch</c>.
    /// </summary>
    public sealed class PcMemoryMap
    {
        /// <summary>
        /// Largest byte range a variable may ask for. PCI rejects a larger read.
        /// </summary>
        public const int MaxReadSize = 64 * 1024;

        /// <summary>
        /// Most pointer offsets PCI will chase. A deeper chain is rejected
        /// when memory.json is parsed.
        /// </summary>
        public const int MaxPointerDepth = 16;

        public string Process { get; private set; }

        /// <summary>
        /// Executable names from <c>processes</c>, then <c>process</c> if
        /// that name is not already listed. Empty when neither is set.
        /// </summary>
        public IReadOnlyList<string> Processes { get; private set; }

        public string Module { get; private set; }
        public IReadOnlyList<PcMemoryVariable> Variables { get; private set; }

        public PcMemoryVariable Find(string name)
        {
            if (string.IsNullOrEmpty(name) || Variables == null)
                return null;

            for (int i = 0; i < Variables.Count; i++)
            {
                if (string.Equals(Variables[i].Name, name, StringComparison.Ordinal))
                    return Variables[i];
            }

            return null;
        }

        public static bool TryParse(string json, out PcMemoryMap map, out string error)
        {
            map = null;
            error = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "memory.json is empty";
                return false;
            }

            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception ex)
            {
                error = "memory.json is not valid JSON: " + ex.Message;
                return false;
            }

            var variables = new List<PcMemoryVariable>();
            JArray array = root["variables"] as JArray;
            if (array != null)
            {
                for (int i = 0; i < array.Count; i++)
                {
                    if (!(array[i] is JObject entry))
                    {
                        error = "memory.json variable " + (i + 1) + " is not an object";
                        return false;
                    }

                    if (!TryParseVariable(entry, i, out var variable, out error))
                        return false;

                    variables.Add(variable);
                }
            }

            if (!TryReadProcessNames(root, out List<string> processes, out error))
                return false;

            map = new PcMemoryMap
            {
                Process = root.Value<string>("process"),
                Processes = processes,
                Module = root.Value<string>("module"),
                Variables = variables
            };
            return true;
        }

        static bool TryReadProcessNames(JObject root, out List<string> names, out string error)
        {
            names = new List<string>();
            error = null;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            JToken processes = root["processes"];
            if (processes != null && processes.Type != JTokenType.Null)
            {
                if (!(processes is JArray array))
                {
                    error = "memory.json processes must be an array of executable names";
                    return false;
                }

                for (int i = 0; i < array.Count; i++)
                {
                    JToken entry = array[i];
                    if (entry == null || entry.Type == JTokenType.Null)
                        continue;
                    if (entry.Type != JTokenType.String)
                    {
                        error = "memory.json processes entry " + (i + 1) + " is not a string";
                        return false;
                    }

                    AddProcessName(names, seen, entry.Value<string>());
                }
            }

            AddProcessName(names, seen, root.Value<string>("process"));
            return true;
        }

        static void AddProcessName(List<string> names, HashSet<string> seen, string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            name = name.Trim();
            if (!seen.Add(name))
                return;

            names.Add(name);
        }

        static bool TryParseVariable(JObject entry, int index, out PcMemoryVariable variable, out string error)
        {
            variable = null;
            error = null;
            string label = "variable " + (index + 1);

            string name = entry.Value<string>("name");
            if (string.IsNullOrWhiteSpace(name))
            {
                error = "memory.json " + label + " is missing a name";
                return false;
            }

            label = "variable '" + name + "'";

            string module = entry.Value<string>("module");
            if (!TryParseAddress(entry["address"], out string addressModule, out ulong offset, out error))
            {
                if (string.IsNullOrEmpty(error))
                    error = "has an unreadable address";
                error = "memory.json " + label + " " + error;
                return false;
            }

            if (!string.IsNullOrEmpty(addressModule))
                module = addressModule;

            var offsets = new List<ulong>();
            if (entry["offsets"] is JArray offsetArray)
            {
                for (int i = 0; i < offsetArray.Count; i++)
                {
                    if (!TryParseOffset(offsetArray[i], out ulong pointerOffset))
                    {
                        error = "memory.json " + label + " has an unreadable pointer offset";
                        return false;
                    }

                    offsets.Add(pointerOffset);
                }
            }

            if (offsets.Count > MaxPointerDepth)
            {
                error = "memory.json " + label + " has more than " + MaxPointerDepth + " pointer offsets";
                return false;
            }

            int size = 0;
            JToken sizeToken = entry["size"];
            if (sizeToken != null && sizeToken.Type != JTokenType.Null)
            {
                if (!TryParseULong(sizeToken, out ulong sizeValue) || sizeValue == 0 || sizeValue > MaxReadSize)
                {
                    error = "memory.json " + label + " has an unreadable size";
                    return false;
                }

                size = (int)sizeValue;
            }

            string typeText = entry.Value<string>("type");
            PcValueType type = PcValueType.UInt8;
            if (size == 0)
            {
                if (string.IsNullOrWhiteSpace(typeText))
                    typeText = "uint8";
                if (!TryParseType(typeText, out type))
                {
                    error = "memory.json " + label + " has an unknown type '" + typeText + "'";
                    return false;
                }
            }
            else if (!string.IsNullOrWhiteSpace(typeText) && !TryParseType(typeText, out type))
            {
                error = "memory.json " + label + " has an unknown type '" + typeText + "'";
                return false;
            }

            ulong? mask = null;
            JToken maskToken = entry["mask"];
            if (maskToken != null && maskToken.Type != JTokenType.Null)
            {
                if (!TryParseULong(maskToken, out ulong maskValue))
                {
                    error = "memory.json " + label + " has an unreadable mask";
                    return false;
                }

                mask = maskValue;
            }

            variable = new PcMemoryVariable
            {
                Name = name,
                Module = string.IsNullOrWhiteSpace(module) ? null : module.Trim(),
                Offset = offset,
                Absolute = entry.Value<bool?>("absolute") ?? false,
                PointerOffsets = offsets,
                Type = type,
                Size = size,
                Mask = mask
            };
            return true;
        }

        static bool TryParseAddress(JToken token, out string module, out ulong offset, out string error)
        {
            module = null;
            offset = 0;
            error = null;
            if (token == null || token.Type == JTokenType.Null)
            {
                error = "is missing an address";
                return false;
            }

            if (token.Type == JTokenType.Integer || token.Type == JTokenType.Float)
                return TryParseOffset(token, out offset);

            string text = token.Value<string>();
            if (string.IsNullOrWhiteSpace(text))
            {
                error = "is missing an address";
                return false;
            }

            text = text.Trim();
            int plus = text.LastIndexOf('+');
            if (plus > 0)
            {
                module = text.Substring(0, plus).Trim();
                text = text.Substring(plus + 1).Trim();
            }

            if (!TryParseOffset(new JValue(text), out offset))
            {
                error = "has an unreadable address";
                return false;
            }

            return true;
        }

        // Cheat Engine tables use negative pointer offsets. PCI stores the
        // offset as an unsigned 64-bit integer, so a negative value is the
        // two's-complement bit pattern.
        static bool TryParseOffset(JToken token, out ulong value)
        {
            value = 0;
            if (token == null || token.Type == JTokenType.Null)
                return false;

            if (token.Type == JTokenType.Integer)
            {
                value = unchecked((ulong)token.Value<long>());
                return true;
            }

            string text = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
            if (string.IsNullOrWhiteSpace(text))
                return false;

            text = text.Trim();
            if (text.Length > 1 && text[0] == '-')
            {
                if (!TryParseULong(new JValue(text.Substring(1)), out ulong magnitude))
                    return false;
                if (magnitude > (ulong)long.MaxValue)
                    return false;

                value = unchecked((ulong)-(long)magnitude);
                return true;
            }

            return TryParseULong(token, out value);
        }

        static bool TryParseULong(JToken token, out ulong value)
        {
            value = 0;
            if (token == null || token.Type == JTokenType.Null)
                return false;

            if (token.Type == JTokenType.Integer)
            {
                long signed = token.Value<long>();
                if (signed < 0)
                    return false;
                value = (ulong)signed;
                return true;
            }

            string text = token.Type == JTokenType.String ? token.Value<string>() : token.ToString();
            if (string.IsNullOrWhiteSpace(text))
                return false;

            text = text.Trim();
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return ulong.TryParse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);

            return ulong.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        static bool TryParseType(string text, out PcValueType type)
        {
            switch (text.Trim().ToLowerInvariant())
            {
                case "uint8":
                case "u8":
                case "byte":
                    type = PcValueType.UInt8;
                    return true;
                case "int8":
                case "s8":
                    type = PcValueType.Int8;
                    return true;
                case "uint16":
                case "u16":
                    type = PcValueType.UInt16;
                    return true;
                case "int16":
                case "s16":
                    type = PcValueType.Int16;
                    return true;
                case "uint32":
                case "u32":
                    type = PcValueType.UInt32;
                    return true;
                case "int32":
                case "s32":
                case "int":
                    type = PcValueType.Int32;
                    return true;
                case "uint64":
                case "u64":
                    type = PcValueType.UInt64;
                    return true;
                case "int64":
                case "s64":
                    type = PcValueType.Int64;
                    return true;
                case "float":
                case "f32":
                    type = PcValueType.Float;
                    return true;
                case "double":
                case "f64":
                    type = PcValueType.Double;
                    return true;
                case "bool":
                    type = PcValueType.UInt8;
                    return true;
                default:
                    type = PcValueType.UInt8;
                    return false;
            }
        }
    }
}
