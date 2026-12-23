using EmoTracker.Data.AutoTracking;
using Serilog;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace EmoTracker.Providers.PCI
{
    /// <summary>
    /// One process, read and written through PCI's ProcessMemory service. Pack
    /// addresses are module offsets. Pointer chasing is done by PCI, because
    /// a pointer value is a virtual address in that process.
    /// </summary>
    public sealed class PciDevice : AutoTrackingDeviceBase, IProcessMemory, IBatchProcessMemory
    {
        static readonly IReadOnlyList<IProviderOption> EmptyOptions = Array.Empty<IProviderOption>();
        static readonly IReadOnlyList<IProviderOperation> EmptyOperations = Array.Empty<IProviderOperation>();
        const int ModuleRefreshMilliseconds = 200;

        readonly PciGateway mGateway;
        readonly int mPid;
        readonly string mExecutable;
        readonly string mDisplayName;
        readonly object mGate = new object();
        string[] mAllowedExecutables = Array.Empty<string>();
        readonly Dictionary<string, ulong> mModules = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
        string mDefaultModule;
        string mMainModule;
        bool mIs64;
        bool mConnected;
        DateTime mModulesAt;

        internal PciDevice(PciGateway gateway, int processId, string displayName, string defaultModule, string executable)
        {
            mGateway = gateway;
            mPid = processId;
            mDisplayName = displayName;
            mDefaultModule = defaultModule;
            mExecutable = executable ?? "";
        }

        /// <summary>
        /// File names from the pack. Memory reads and writes run only when
        /// one of them matches <see cref="mExecutable"/>. A name that ends
        /// in ".exe" also matches that name without the suffix. Any other
        /// name has to be the whole file name. The comparison ignores case.
        /// </summary>
        internal void SetAllowedExecutables(IReadOnlyList<string> names)
        {
            var copy = new string[names == null ? 0 : names.Count];
            if (names != null)
            {
                for (int i = 0; i < names.Count; i++)
                    copy[i] = names[i];
            }

            Volatile.Write(ref mAllowedExecutables, copy);
            if (mConnected && !AllowsMemoryOperations)
                SetConnected(false);
        }

        internal bool AllowsMemoryOperations
        {
            get { return ExecutableMatches(mExecutable, Volatile.Read(ref mAllowedExecutables)); }
        }

        internal static bool ExecutableMatches(string executable, IReadOnlyList<string> names)
        {
            if (string.IsNullOrEmpty(executable) || names == null || names.Count == 0)
                return false;

            for (int i = 0; i < names.Count; i++)
            {
                if (ExeNameMatches(executable, names[i]))
                    return true;
            }

            return false;
        }

        // Same rule as PCI's matchExe. An empty name matches nothing here:
        // a pack that lists no process is not attached to every process.
        // A filter ending in .exe also matches the name with that suffix
        // removed. Any other filter must equal the whole file name.
        static bool ExeNameMatches(string executable, string filter)
        {
            if (string.IsNullOrWhiteSpace(filter))
                return false;

            filter = filter.Trim();
            if (string.Equals(executable, filter, StringComparison.OrdinalIgnoreCase))
                return true;

            const string suffix = ".exe";
            if (!filter.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return false;

            string executableBare = StripExeSuffix(executable);
            string filterBare = StripExeSuffix(filter);
            return string.Equals(executableBare, filterBare, StringComparison.OrdinalIgnoreCase);
        }

        static string StripExeSuffix(string name)
        {
            const string suffix = ".exe";
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name.Substring(0, name.Length - suffix.Length);

            return name;
        }

        public int ProcessId
        {
            get { return mPid; }
        }

        /// <summary>Module file name pack addresses are relative to. Null uses the process main module.</summary>
        public string DefaultModule
        {
            get { return mDefaultModule; }
            set { mDefaultModule = value; }
        }

        public override string Id
        {
            get { return mPid.ToString(); }
        }

        public override string DisplayName
        {
            get { return mDisplayName; }
        }

        public override bool IsConnected
        {
            get { return mConnected; }
        }

        public override event EventHandler<bool> ConnectionStatusChanged;

        public override IReadOnlyList<IProviderOption> Options
        {
            get { return EmptyOptions; }
        }

        public override IReadOnlyList<IProviderOperation> Operations
        {
            get { return EmptyOperations; }
        }

        public bool IsAlive
        {
            get { return mConnected; }
        }

        public bool Is64Bit
        {
            get
            {
                lock (mGate)
                    return mIs64;
            }
        }

        public string MainModuleName
        {
            get
            {
                lock (mGate)
                    return mMainModule;
            }
        }

        public override string ToString()
        {
            return mDisplayName;
        }

        public bool TryGetModuleBase(string moduleName, out ulong baseAddress)
        {
            baseAddress = 0;
            if (!mConnected || !AllowsMemoryOperations)
                return false;
            if (!EnsureModules())
                return false;

            lock (mGate)
                return Lookup(moduleName, out baseAddress);
        }

        public bool ReadVirtual(ulong address, byte[] buffer)
        {
            if (buffer == null || buffer.Length == 0 || !mConnected || !AllowsMemoryOperations)
                return false;

            return ReadChunks(buffer, (offset, size) => new PcReadRequest
            {
                Absolute = true,
                Offset = address + (ulong)offset,
                Size = size
            });
        }

        public bool TryReadRanges(IReadOnlyList<PcReadRequest> requests, PcReadResult[] results)
        {
            if (!mConnected || !AllowsMemoryOperations || results == null)
                return false;
            if (requests == null || requests.Count == 0)
                return true;

            var reach = mGateway.Read(mPid, requests, results, out bool is64, out string main);
            if (reach == PciGateway.Reach.Rejected)
                return true;
            if (reach != PciGateway.Reach.Ok)
            {
                DropConnection();
                return false;
            }

            NoteProcess(is64, main);
            return true;
        }

        public override bool Read(ulong startAddress, byte[] buffer)
        {
            if (buffer == null || buffer.Length == 0 || !mConnected || !AllowsMemoryOperations)
                return false;

            return ReadChunks(buffer, (offset, size) => new PcReadRequest
            {
                Module = mDefaultModule,
                Offset = startAddress + (ulong)offset,
                Size = size
            });
        }

        /// <summary>
        /// Exe path and file version. The path comes from PCI. The version
        /// is read from that file, so this does not open the process for
        /// memory reads and does not require a connection.
        /// </summary>
        public ProcessImageInfo QueryImage()
        {
            string path = mGateway.ImagePath(mPid);
            if (string.IsNullOrEmpty(path))
                return null;

            string directory = null;
            try
            {
                directory = Path.GetDirectoryName(path);
            }
            catch (Exception)
            {
                // A path that Path cannot split is still returned in FilePath.
            }

            string fileVersion = null;
            string productVersion = null;
            string productName = null;
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                fileVersion = info.FileVersion;
                productVersion = info.ProductVersion;
                productName = info.ProductName;
            }
            catch (Exception)
            {
                // The path is still useful when the version resource cannot be read.
            }

            return new ProcessImageInfo(path, directory, fileVersion, productVersion, productName);
        }

        public override bool Write(ulong startAddress, byte[] buffer)
        {
            if (buffer == null || buffer.Length == 0 || !mConnected || !AllowsMemoryOperations)
                return false;

            int done = 0;
            while (done < buffer.Length)
            {
                int size = Math.Min(PcMemoryMap.MaxReadSize, buffer.Length - done);
                byte[] chunk = buffer;
                if (done != 0 || size != buffer.Length)
                {
                    chunk = new byte[size];
                    Buffer.BlockCopy(buffer, done, chunk, 0, size);
                }

                var oks = new bool[1];
                var reach = mGateway.Write(mPid, new[]
                {
                    new PcWriteRequest
                    {
                        Module = mDefaultModule,
                        Offset = startAddress + (ulong)done,
                        Data = chunk
                    }
                }, oks, out bool is64, out string main);
                if (reach == PciGateway.Reach.Rejected)
                    return false;
                if (reach != PciGateway.Reach.Ok)
                {
                    DropConnection();
                    return false;
                }

                NoteProcess(is64, main);
                if (!oks[0])
                    return false;

                done += size;
            }

            Log.Debug("[PCI] Wrote {Length} bytes at module+0x{Address:X}", buffer.Length, startAddress);
            return true;
        }

        public override bool Write8(ulong address, byte value)
        {
            return Write(address, new[] { value });
        }

        public override bool Write16(ulong address, ushort value)
        {
            return Write(address, BitConverter.GetBytes(value));
        }

        public override bool Write32(ulong address, uint value)
        {
            return Write(address, BitConverter.GetBytes(value));
        }

        public override bool Write64(ulong address, ulong value)
        {
            return Write(address, BitConverter.GetBytes(value));
        }

        public override Task ConnectAsync()
        {
            if (!AllowsMemoryOperations)
            {
                SetConnected(false);
                return Task.CompletedTask;
            }

            var modules = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var reach = mGateway.Modules(mPid, out bool is64, out string main, modules);
            if (reach != PciGateway.Reach.Ok)
            {
                SetConnected(false);
                return Task.CompletedTask;
            }

            lock (mGate)
            {
                mModules.Clear();
                foreach (var pair in modules)
                    mModules[pair.Key] = pair.Value;
                mModulesAt = DateTime.UtcNow;
                mIs64 = is64;
                mMainModule = main;
            }

            SetConnected(true);
            return Task.CompletedTask;
        }

        public override Task DisconnectAsync()
        {
            SetConnected(false);
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            SetConnected(false);
            base.Dispose();
        }

        bool ReadChunks(byte[] buffer, Func<int, int, PcReadRequest> make)
        {
            int done = 0;
            while (done < buffer.Length)
            {
                int size = Math.Min(PcMemoryMap.MaxReadSize, buffer.Length - done);
                var hits = new PcReadResult[1];
                if (!TryReadRanges(new[] { make(done, size) }, hits))
                    return false;
                if (!hits[0].Ok || hits[0].Data == null || hits[0].Data.Length != size)
                    return false;

                Buffer.BlockCopy(hits[0].Data, 0, buffer, done, size);
                done += size;
            }

            return true;
        }

        bool EnsureModules()
        {
            lock (mGate)
            {
                if (mModulesAt != default && (DateTime.UtcNow - mModulesAt).TotalMilliseconds < ModuleRefreshMilliseconds)
                    return true;
            }

            var modules = new Dictionary<string, ulong>(StringComparer.OrdinalIgnoreCase);
            var reach = mGateway.Modules(mPid, out bool is64, out string main, modules);
            if (reach != PciGateway.Reach.Ok)
            {
                DropConnection();
                return false;
            }

            lock (mGate)
            {
                mModules.Clear();
                foreach (var pair in modules)
                    mModules[pair.Key] = pair.Value;
                mModulesAt = DateTime.UtcNow;
                mIs64 = is64;
                mMainModule = main;
            }

            return true;
        }

        void NoteProcess(bool is64, string main)
        {
            lock (mGate)
            {
                mIs64 = is64;
                if (!string.IsNullOrEmpty(main))
                    mMainModule = main;
            }
        }

        bool Lookup(string moduleName, out ulong baseAddress)
        {
            if (string.IsNullOrWhiteSpace(moduleName))
                moduleName = mMainModule;

            baseAddress = 0;
            if (string.IsNullOrEmpty(moduleName))
                return false;

            if (mModules.TryGetValue(moduleName, out baseAddress))
                return true;

            if (moduleName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                string bare = moduleName.Substring(0, moduleName.Length - 4);
                if (mModules.TryGetValue(bare, out baseAddress))
                    return true;
            }
            else if (mModules.TryGetValue(moduleName + ".exe", out baseAddress))
            {
                return true;
            }

            return false;
        }

        void DropConnection()
        {
            SetConnected(false);
        }

        void SetConnected(bool connected)
        {
            if (mConnected == connected)
                return;

            mConnected = connected;
            ConnectionStatusChanged?.Invoke(this, connected);
        }
    }
}
