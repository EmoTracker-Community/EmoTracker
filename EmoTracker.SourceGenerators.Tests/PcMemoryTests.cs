using EmoTracker.Data.AutoTracking;
using EmoTracker.Data.Packages;
using NLua;
using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace EmoTracker.SourceGenerators.Tests
{
    public class PcMemoryTests
    {
        const string MapJson = @"{
  ""process"": ""Game.exe"",
  ""module"": ""Game.exe"",
  ""variables"": [
    { ""name"": ""acid_rain"", ""address"": ""0x2258"", ""type"": ""uint8"", ""mask"": 1 },
    { ""name"": ""health"", ""address"": ""Game.exe+0x1000"", ""offsets"": [""0x10"", ""0x20""], ""type"": ""int32"" },
    { ""name"": ""lives"", ""address"": ""0x30"", ""type"": ""int8"" },
    { ""name"": ""room"", ""address"": ""0x40"", ""type"": ""uint16"" },
    { ""name"": ""flag"", ""module"": ""GameAssembly.dll"", ""address"": 16, ""type"": ""bool"" }
  ]
}";

        [Fact]
        public void TryParse_ReadsNamesModulesAndPointerOffsets()
        {
            Assert.True(PcMemoryMap.TryParse(MapJson, out PcMemoryMap map, out string error), error);
            Assert.Equal("Game.exe", map.Process);
            Assert.Equal(new[] { "Game.exe" }, map.Processes);
            Assert.Equal("Game.exe", map.Module);
            Assert.Equal(5, map.Variables.Count);

            PcMemoryVariable health = map.Find("health");
            Assert.Equal("Game.exe", health.Module);
            Assert.Equal(0x1000UL, health.Offset);
            Assert.Equal(new ulong[] { 0x10, 0x20 }, health.PointerOffsets);
            Assert.Equal(PcValueType.Int32, health.Type);

            PcMemoryVariable flag = map.Find("flag");
            Assert.Equal("GameAssembly.dll", flag.Module);
            Assert.Equal(16UL, flag.Offset);
            Assert.Equal(PcValueType.UInt8, flag.Type);

            Assert.Null(map.Find("missing"));
        }

        [Fact]
        public void TryParse_RejectsAVariableWithNoName()
        {
            const string json = @"{ ""variables"": [ { ""address"": ""0x10"", ""type"": ""uint8"" } ] }";
            Assert.False(PcMemoryMap.TryParse(json, out _, out string error));
            Assert.Contains("missing a name", error);
        }

        [Fact]
        public void Collect_ResolvesPointerChainMaskAndSignedValues()
        {
            Assert.True(PcMemoryMap.TryParse(MapJson, out PcMemoryMap map, out string error), error);

            var process = new FakeProcess();
            process.Modules["Game.exe"] = 0x100000000;
            process.Modules["GameAssembly.dll"] = 0x140000000;
            process.Write(0x100000000 + 0x2258, new byte[] { 0x05 });
            process.WriteU64(0x100000000 + 0x1000, 0x200000000);
            process.WriteU64(0x200000010, 0x300000000);
            process.Write(0x300000020, new byte[] { 42, 0, 0, 0 });
            process.Write(0x100000000 + 0x30, new byte[] { 0xFF });
            process.Write(0x100000000 + 0x40, new byte[] { 0xEF, 0xBE });
            process.Write(0x140000000 + 16, new byte[] { 1 });

            var names = new[] { "acid_rain", "health", "lives", "room", "flag" };
            var current = new Dictionary<string, object>();
            var changed = new List<string>();
            Assert.True(PcMemoryReader.Collect(map, process, names, null, current, changed));

            Assert.Equal(1L, current["acid_rain"]);
            Assert.Equal(42L, current["health"]);
            Assert.Equal(-1L, current["lives"]);
            Assert.Equal(0xBEEFL, current["room"]);
            Assert.Equal(1L, current["flag"]);
            Assert.Equal(5, changed.Count);
        }

        [Fact]
        public void Collect_KeepsThePreviousValueWhenThePointerIsZero()
        {
            Assert.True(PcMemoryMap.TryParse(MapJson, out PcMemoryMap map, out _), "map");
            var process = new FakeProcess();
            process.Modules["Game.exe"] = 0x100000000;
            process.WriteU64(0x100000000 + 0x1000, 0);

            var previous = new Dictionary<string, object> { { "health", 42L } };
            var current = new Dictionary<string, object>();
            var changed = new List<string>();
            Assert.True(PcMemoryReader.Collect(map, process, new[] { "health" }, previous, current, changed));
            Assert.Equal(42L, current["health"]);
            Assert.Empty(changed);
        }

        [Fact]
        public void Collect_ReturnsFalseWhenTheProcessIsDead()
        {
            Assert.True(PcMemoryMap.TryParse(MapJson, out PcMemoryMap map, out _), "map");
            var process = new FakeProcess { IsAlive = false };
            var current = new Dictionary<string, object>();
            var changed = new List<string>();
            Assert.False(PcMemoryReader.Collect(map, process, new[] { "health" }, null, current, changed));
        }

        [Fact]
        public void TryReadModuleRange_AddsTheModuleBase()
        {
            var process = new FakeProcess();
            process.Modules["Game.exe"] = 0x5000;
            process.Write(0x5000 + 0x20, new byte[] { 9, 8, 7 });

            byte[] buffer = new byte[3];
            Assert.True(PcMemoryReader.TryReadModuleRange(process, "Game.exe", 0x20, buffer));
            Assert.Equal(new byte[] { 9, 8, 7 }, buffer);
        }

        [Fact]
        public void GamePackage_LoadsMemoryJsonAndPrefersManifestProcessName()
        {
            string root = Path.Combine(Path.GetTempPath(), "emotracker-pc-memory-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                File.WriteAllText(Path.Combine(root, "manifest.json"), @"{
  ""name"": ""PC Test"",
  ""platform"": ""PC"",
  ""uid"": ""pc-memory-test-uid-not-real"",
  ""process_name"": ""FromManifest.exe""
}");
                File.WriteAllText(Path.Combine(root, "memory.json"), @"{
  ""process"": ""FromMemory.exe"",
  ""module"": ""Game.exe"",
  ""variables"": [ { ""name"": ""sword"", ""address"": ""0x10"", ""type"": ""uint32"" } ]
}");

                var package = new GamePackage(new DirectoryPackageSource(root));
                Assert.Equal(GamePlatform.PC, package.Platform);
                Assert.Equal("FromManifest.exe", package.ProcessName);
                Assert.Equal(new[] { "FromManifest.exe" }, package.ProcessNames);
                Assert.Null(package.MemoryMapError);
                Assert.NotNull(package.MemoryMap);
                Assert.Equal("sword", package.MemoryMap.Find("sword").Name);
                Assert.Equal(PcValueType.UInt32, package.MemoryMap.Find("sword").Type);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        [Fact]
        public void GamePackage_UsesTheMemoryJsonProcessListWhenTheManifestOmitsProcessName()
        {
            string root = Path.Combine(Path.GetTempPath(), "emotracker-pc-memory-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                File.WriteAllText(Path.Combine(root, "manifest.json"), @"{
  ""name"": ""PC Test"",
  ""platform"": ""PC"",
  ""uid"": ""pc-memory-test-uid-not-real""
}");
                File.WriteAllText(Path.Combine(root, "memory.json"), @"{
  ""processes"": [ ""LaMulanaWin.exe"", ""LaMulana.bin.x86"", ""LaMulana"" ],
  ""variables"": [ { ""name"": ""sword"", ""address"": ""0x10"", ""type"": ""uint32"" } ]
}");

                var package = new GamePackage(new DirectoryPackageSource(root));
                Assert.Null(package.MemoryMapError);
                Assert.Null(package.ProcessName);
                Assert.Equal(new[] { "LaMulanaWin.exe", "LaMulana.bin.x86", "LaMulana" }, package.ProcessNames);
                Assert.Null(package.MemoryMap.Module);
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }
        }

        [Fact]
        public void TryParse_ReadsAProcessListAndKeepsASingleProcessName()
        {
            const string json = @"{ ""process"": ""Game.exe"", ""processes"": [ ""Other.bin"", ""game.exe"" ] }";
            Assert.True(PcMemoryMap.TryParse(json, out PcMemoryMap map, out string error), error);
            Assert.Equal("Game.exe", map.Process);
            Assert.Equal(new[] { "Other.bin", "game.exe" }, map.Processes);
        }

        [Fact]
        public void TryParse_RejectsAProcessListThatIsNotStrings()
        {
            const string json = @"{ ""processes"": [ 1 ] }";
            Assert.False(PcMemoryMap.TryParse(json, out _, out string error));
            Assert.Contains("processes", error);
        }

        [Fact]
        public void TryParse_ReadsAPointerRange()
        {
            const string json = @"{ ""variables"": [ { ""name"": ""inventory"", ""address"": ""Game.exe+0x20"", ""offsets"": [""0x10""], ""size"": 4 } ] }";
            Assert.True(PcMemoryMap.TryParse(json, out PcMemoryMap map, out string error), error);
            PcMemoryVariable inventory = map.Find("inventory");
            Assert.Equal(4, inventory.Size);
            Assert.Equal("Game.exe", inventory.Module);
            Assert.Equal(0x20UL, inventory.Offset);
            Assert.Equal(new ulong[] { 0x10 }, inventory.PointerOffsets);
        }

        [Fact]
        public void TryParse_RejectsARangeLargerThanTheReaderAllows()
        {
            const string json = @"{ ""variables"": [ { ""name"": ""big"", ""address"": ""0x10"", ""size"": 70000 } ] }";
            Assert.False(PcMemoryMap.TryParse(json, out _, out string error));
            Assert.Contains("size", error);
        }

        [Fact]
        public void TryParse_AcceptsANegativePointerOffsetAsTwosComplement()
        {
            const string json = @"{ ""variables"": [ { ""name"": ""hp"", ""address"": -16, ""offsets"": [-32, ""-0x20""], ""type"": ""int32"" } ] }";
            Assert.True(PcMemoryMap.TryParse(json, out PcMemoryMap map, out string error), error);
            PcMemoryVariable hp = map.Find("hp");
            Assert.Equal(unchecked((ulong)-16L), hp.Offset);
            Assert.Equal(new ulong[] { unchecked((ulong)-32L), unchecked((ulong)-0x20L) }, hp.PointerOffsets);
        }

        [Fact]
        public void TryParse_AcceptsSixteenPointerOffsets()
        {
            var offsets = new string[PcMemoryMap.MaxPointerDepth];
            for (int i = 0; i < offsets.Length; i++)
                offsets[i] = "0";

            string json = "{ \"variables\": [ { \"name\": \"deep\", \"address\": \"0x10\", \"offsets\": [" + string.Join(", ", offsets) + "] } ] }";
            Assert.True(PcMemoryMap.TryParse(json, out PcMemoryMap map, out string error), error);
            Assert.Equal(PcMemoryMap.MaxPointerDepth, map.Find("deep").PointerOffsets.Count);
        }

        [Fact]
        public void TryParse_RejectsAPointerChainDeeperThanPciAllows()
        {
            var offsets = new string[PcMemoryMap.MaxPointerDepth + 1];
            for (int i = 0; i < offsets.Length; i++)
                offsets[i] = "0";

            string json = "{ \"variables\": [ { \"name\": \"deep\", \"address\": \"0x10\", \"offsets\": [" + string.Join(", ", offsets) + "] } ] }";
            Assert.False(PcMemoryMap.TryParse(json, out _, out string error));
            Assert.Contains("pointer", error);
        }

        [Fact]
        public void Collect_ReadsAByteRangeWithoutABatch()
        {
            const string json = @"{ ""module"": ""Game.exe"", ""variables"": [ { ""name"": ""inventory"", ""address"": ""0x20"", ""offsets"": [""0x8""], ""size"": 4 } ] }";
            Assert.True(PcMemoryMap.TryParse(json, out PcMemoryMap map, out _), "map");

            var process = new FakeProcess();
            process.Modules["Game.exe"] = 0x1000;
            process.WriteU64(0x1000 + 0x20, 0x2000);
            process.Write(0x2000 + 0x8, new byte[] { 1, 2, 3, 4 });

            var current = new Dictionary<string, object>();
            var changed = new List<string>();
            Assert.True(PcMemoryReader.Collect(map, process, new[] { "inventory" }, null, current, changed));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, (byte[])current["inventory"]);
            Assert.Single(changed);

            var again = new Dictionary<string, object>();
            var changedAgain = new List<string>();
            Assert.True(PcMemoryReader.Collect(map, process, new[] { "inventory" }, current, again, changedAgain));
            Assert.Empty(changedAgain);
        }

        [Fact]
        public void Collect_ReadsAByteRangeThroughOneBatch()
        {
            const string json = @"{ ""module"": ""Game.exe"", ""variables"": [ { ""name"": ""inventory"", ""address"": ""0x20"", ""offsets"": [""0x8""], ""size"": 4 } ] }";
            Assert.True(PcMemoryMap.TryParse(json, out PcMemoryMap map, out _), "map");

            var batch = new BatchMemory
            {
                Hits = new[] { new PcReadResult { Ok = true, Data = new byte[] { 9, 8, 7, 6 } } }
            };
            var current = new Dictionary<string, object>();
            var changed = new List<string>();
            Assert.True(PcMemoryReader.Collect(map, batch, new[] { "inventory" }, null, current, changed));
            Assert.Equal(1, batch.Calls);
            Assert.Equal("Game.exe", batch.Last[0].Module);
            Assert.Equal(0x20UL, batch.Last[0].Offset);
            Assert.Equal(new ulong[] { 0x8 }, batch.Last[0].PointerOffsets);
            Assert.Equal(4, batch.Last[0].Size);
            Assert.Equal(new byte[] { 9, 8, 7, 6 }, (byte[])current["inventory"]);

            var again = new Dictionary<string, object>();
            var changedAgain = new List<string>();
            batch.Hits = new[] { new PcReadResult { Ok = false } };
            Assert.True(PcMemoryReader.Collect(map, batch, new[] { "inventory" }, current, again, changedAgain));
            Assert.Equal(new byte[] { 9, 8, 7, 6 }, (byte[])again["inventory"]);
            Assert.Empty(changedAgain);
        }

        [Fact]
        public void NLua_ReadsAByteRangeByIndex()
        {
            var values = new Dictionary<string, object>
            {
                { "inventory", new byte[] { 0, 65, 255 } }
            };
            using (var lua = new Lua())
            {
                lua["store"] = new VariableStore(values);
                object[] result = lua.DoString(@"
local value = store:ReadVariable('inventory')
return value.Length, value:Get(1), value:Get(2), value:Get(3), value:Get(0)
");
                Assert.Equal(3L, result[0]);
                Assert.Equal(0L, result[1]);
                Assert.Equal(65L, result[2]);
                Assert.Equal(255L, result[3]);
                Assert.Equal(0L, result[4]);
            }
        }

        sealed class FakeProcess : IProcessMemory
        {
            public bool IsAlive { get; set; } = true;
            public bool Is64Bit { get; set; } = true;
            public string MainModuleName { get; set; } = "Game.exe";
            public Dictionary<string, ulong> Modules = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            public List<KeyValuePair<ulong, byte[]>> Blocks = new List<KeyValuePair<ulong, byte[]>>();

            public void Write(ulong address, byte[] data)
            {
                Blocks.Add(new KeyValuePair<ulong, byte[]>(address, (byte[])data.Clone()));
            }

            public void WriteU64(ulong address, ulong value)
            {
                byte[] bytes = new byte[8];
                for (int i = 0; i < 8; i++)
                    bytes[i] = (byte)(value >> (8 * i));
                Write(address, bytes);
            }

            public bool TryGetModuleBase(string moduleName, out ulong baseAddress)
            {
                if (string.IsNullOrWhiteSpace(moduleName))
                    moduleName = MainModuleName;
                return Modules.TryGetValue(moduleName, out baseAddress);
            }

            public bool ReadVirtual(ulong address, byte[] buffer)
            {
                for (int i = 0; i < buffer.Length; i++)
                {
                    ulong at = address + (ulong)i;
                    bool found = false;
                    for (int b = 0; b < Blocks.Count; b++)
                    {
                        ulong start = Blocks[b].Key;
                        byte[] data = Blocks[b].Value;
                        if (at < start || at >= start + (ulong)data.Length)
                            continue;

                        buffer[i] = data[(int)(at - start)];
                        found = true;
                        break;
                    }

                    if (!found)
                        return false;
                }

                return true;
            }
        }

        sealed class BatchMemory : IProcessMemory, IBatchProcessMemory
        {
            public bool IsAlive { get; set; } = true;
            public bool Is64Bit { get; set; } = true;
            public string MainModuleName { get; set; } = "Game.exe";
            public int Calls;
            public IReadOnlyList<PcReadRequest> Last;
            public PcReadResult[] Hits = Array.Empty<PcReadResult>();

            public bool TryGetModuleBase(string moduleName, out ulong baseAddress)
            {
                baseAddress = 0;
                return false;
            }

            public bool ReadVirtual(ulong address, byte[] buffer)
            {
                return false;
            }

            public bool TryReadRanges(IReadOnlyList<PcReadRequest> requests, PcReadResult[] results)
            {
                Calls++;
                Last = requests;
                for (int i = 0; i < results.Length; i++)
                    results[i] = i < Hits.Length ? Hits[i] : new PcReadResult();
                return IsAlive;
            }
        }
    }
}
