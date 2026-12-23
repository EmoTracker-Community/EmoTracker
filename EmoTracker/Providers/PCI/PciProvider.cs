using EmoTracker.Data;
using EmoTracker.Data.AutoTracking;
using EmoTracker.Data.Packages;
using Serilog;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace EmoTracker.Providers.PCI
{
    /// <summary>
    /// Talks to PCI and uses the process the user attached there. A pack
    /// names that process with manifest <c>process_name</c>, or with
    /// memory.json <c>processes</c> / <c>process</c>. Several names cover
    /// the same game on more than one operating system. A name ending in
    /// <c>.exe</c> also matches that name without the suffix, so
    /// <c>Game.exe</c> matches <c>Game</c> and <c>Game.exe</c>. A name
    /// without that suffix has to be the whole file name, so <c>Game</c>
    /// does not match <c>Game.exe</c>. Nothing is connected, and no memory
    /// operation runs, until one of those names matches. EmoTracker does
    /// not open the process itself.
    /// </summary>
    [AutoTrackingProvider]
    public sealed class PciProvider : AutoTrackingProviderBase, IProcessMemorySource
    {
        const int ScanIntervalMs = 2000;

        static readonly IReadOnlyList<GamePlatform> sSupportedPlatforms = new[] { GamePlatform.PC };
        static readonly IReadOnlyList<IProviderOption> EmptyOptions = Array.Empty<IProviderOption>();
        static readonly IReadOnlyList<IProviderOperation> EmptyOperations = Array.Empty<IProviderOperation>();

        readonly PciGateway mGateway = new PciGateway();
        // Replaced as a whole. Readers keep the list they loaded, so the scan
        // timer and the UI thread do not mutate one list together.
        IReadOnlyList<IAutoTrackingDevice> mAvailableDevices = Array.Empty<IAutoTrackingDevice>();
        IAutoTrackingDevice mDefaultDevice;
        Timer mScanTimer;
        readonly object mScanTimerGate = new object();
        // Start and an explicit refresh set this. Stop clears it and
        // disposes the timer. A scan that is already running does not
        // set it, so that scan cannot start the timer again after Stop.
        bool mWatchProcesses;
        int mScanning;
        // Set by ConnectAsync, which is Start and the reconnect loop. The scan
        // does not set this. While set, the provider keeps looking for the
        // attached process and connects it. While clear, a device swap does not
        // connect the replacement and does not report a connection change.
        volatile bool mArmed;
        readonly SemaphoreSlim mRefreshLock = new SemaphoreSlim(1, 1);
        readonly List<string> mProcessFilters = new List<string>();
        string mDefaultModule;
        EventHandler<bool> mConnectionStatusChanged;
        EventHandler mAvailableDevicesChanged;

        public override string UID
        {
            get { return "pci"; }
        }

        public override string DisplayName
        {
            get { return "PCI"; }
        }

        public override IReadOnlyList<GamePlatform> SupportedPlatforms
        {
            get { return sSupportedPlatforms; }
        }

        public override IReadOnlyList<IAutoTrackingDevice> AvailableDevices
        {
            get { return Volatile.Read(ref mAvailableDevices); }
        }

        public override IReadOnlyList<IProviderOption> Options
        {
            get { return EmptyOptions; }
        }

        public override IReadOnlyList<IProviderOperation> Operations
        {
            get { return EmptyOperations; }
        }

        public IProcessMemory ProcessMemory
        {
            get { return mDefaultDevice as IProcessMemory; }
        }

        public override IAutoTrackingDevice DefaultDevice
        {
            get { return mDefaultDevice; }
            set
            {
                if (mDefaultDevice != null)
                    mDefaultDevice.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;

                mDefaultDevice = value;
                if (mDefaultDevice is PciDevice device)
                    device.DefaultModule = mDefaultModule;

                if (mDefaultDevice != null)
                    mDefaultDevice.ConnectionStatusChanged += OnDeviceConnectionStatusChanged;
            }
        }

        public override bool IsConnected
        {
            get { return mDefaultDevice != null && mDefaultDevice.IsConnected; }
        }

        // PCI can be running with nothing attached. Start still works then: the
        // provider reports not connected (yellow) until the user attaches a process.
        public override bool CanConnectWithoutDevice
        {
            get { return true; }
        }

        public override event EventHandler<bool> ConnectionStatusChanged
        {
            add { mConnectionStatusChanged += value; }
            remove { mConnectionStatusChanged -= value; }
        }

        public override event EventHandler AvailableDevicesChanged
        {
            add { mAvailableDevicesChanged += value; }
            remove { mAvailableDevicesChanged -= value; }
        }

        /// <summary>
        /// Copies the pack's executable names and default module onto this
        /// provider. Called when the autotracker builds the provider list
        /// for a loaded pack. Every name is kept. The attached process must
        /// match one of them.
        /// </summary>
        public void ApplyPack(IGamePackage pack)
        {
            lock (mProcessFilters)
            {
                mProcessFilters.Clear();
                IReadOnlyList<string> names = pack?.ProcessNames;
                if (names != null)
                {
                    for (int i = 0; i < names.Count; i++)
                        AddProcessFilter(names[i]);
                }

                if (mProcessFilters.Count == 0)
                    AddProcessFilter(pack?.ProcessName);
            }

            mDefaultModule = pack?.MemoryMap?.Module;
            string[] allowed = CopyFilters();
            IReadOnlyList<IAutoTrackingDevice> devices = Volatile.Read(ref mAvailableDevices);
            for (int i = 0; i < devices.Count; i++)
            {
                if (devices[i] is PciDevice device)
                {
                    device.DefaultModule = mDefaultModule;
                    device.SetAllowedExecutables(allowed);
                }
            }
        }

        public override async Task ConnectAsync()
        {
            mArmed = true;
            StartScanTimer();

            // Nothing attached (or PCI not answering yet) is not an error. Stay armed
            // and the scan connects as soon as a process is attached.
            if (mDefaultDevice == null)
            {
                await RefreshDevicesAsync().ConfigureAwait(false);
                PickDefaultDevice();
            }

            if (mDefaultDevice != null)
                await mDefaultDevice.ConnectAsync().ConfigureAwait(false);
        }

        public override async Task DisconnectAsync()
        {
            mArmed = false;
            StopScanTimer();
            if (mDefaultDevice != null)
                await mDefaultDevice.DisconnectAsync().ConfigureAwait(false);
        }

        void OnDeviceConnectionStatusChanged(object sender, bool connected)
        {
            // A swap or a disconnect while Stopped must not start the
            // autotracker's reconnect loop.
            if (!mArmed)
                return;

            mConnectionStatusChanged?.Invoke(this, connected);
        }

        void OnScanTimerElapsed(object state)
        {
            if (Interlocked.CompareExchange(ref mScanning, 1, 0) != 0)
                return;

            _ = ScanAndSwapAsync();
        }

        async Task ScanAndSwapAsync()
        {
            try
            {
                await RefreshDevicesLockedAsync().ConfigureAwait(false);

                IReadOnlyList<IAutoTrackingDevice> devices = Volatile.Read(ref mAvailableDevices);
                if (mDefaultDevice != null && !ContainsDevice(devices, mDefaultDevice))
                {
                    IAutoTrackingDevice dead = mDefaultDevice;
                    await dead.DisconnectAsync().ConfigureAwait(false);

                    devices = Volatile.Read(ref mAvailableDevices);
                    if (devices.Count == 1)
                        DefaultDevice = devices[0];
                    else
                        DefaultDevice = null;

                    // Connect the replacement whenever tracking was started,
                    // including when the device that left had never connected.
                    // While stopped, leave the new device selected and do not
                    // tell the autotracker that the connection changed.
                    if (mArmed)
                    {
                        IAutoTrackingDevice replacement = mDefaultDevice;
                        if (replacement != null && !replacement.IsConnected)
                            await replacement.ConnectAsync().ConfigureAwait(false);

                        bool connected = mDefaultDevice != null && mDefaultDevice.IsConnected;
                        mConnectionStatusChanged?.Invoke(this, connected);
                    }
                }

                // Started earlier, but no process was attached or the attach did not
                // finish. Pick the process up now and connect it, and retry a connect
                // that failed, so Start never needs to be pressed again.
                if (mArmed)
                {
                    PickDefaultDevice();
                    IAutoTrackingDevice device = mDefaultDevice;
                    if (device != null && !device.IsConnected)
                        await device.ConnectAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                Interlocked.Exchange(ref mScanning, 0);
            }
        }

        public override async Task RefreshDevicesAsync()
        {
            StartScanTimer();
            await RefreshDevicesLockedAsync().ConfigureAwait(false);
        }

        async Task RefreshDevicesLockedAsync()
        {
            // The scan timer, Start, and the reconnect timer can all refresh at once.
            await mRefreshLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await RefreshDevicesCoreAsync().ConfigureAwait(false);
            }
            finally
            {
                mRefreshLock.Release();
            }
        }

        async Task RefreshDevicesCoreAsync()
        {
            List<PciListedProcess> found = await ListFilteredAsync().ConfigureAwait(false);
            IReadOnlyList<IAutoTrackingDevice> current = Volatile.Read(ref mAvailableDevices);
            if (found == null)
            {
                if (current.Count > 0)
                {
                    Volatile.Write(ref mAvailableDevices, Array.Empty<IAutoTrackingDevice>());
                    mAvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
                }

                EnsureScanTimer();
                return;
            }

            var foundIds = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < found.Count; i++)
                foundIds.Add(found[i].Pid.ToString());

            var next = new List<IAutoTrackingDevice>(current.Count);
            bool changed = false;
            for (int i = 0; i < current.Count; i++)
            {
                if (foundIds.Contains(current[i].Id))
                    next.Add(current[i]);
                else
                    changed = true;
            }

            var existing = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < next.Count; i++)
                existing.Add(next[i].Id);

            for (int i = 0; i < found.Count; i++)
            {
                string id = found[i].Pid.ToString();
                if (existing.Contains(id))
                    continue;

                var device = new PciDevice(mGateway, found[i].Pid, FormatName(found[i]), mDefaultModule, found[i].Executable);
                device.SetAllowedExecutables(CopyFilters());
                next.Add(device);
                changed = true;
            }

            if (changed)
                Volatile.Write(ref mAvailableDevices, next);

            EnsureScanTimer();
            if (changed)
                mAvailableDevicesChanged?.Invoke(this, EventArgs.Empty);
        }

        public override void Dispose()
        {
            mArmed = false;
            StopScanTimer();

            if (mDefaultDevice != null)
            {
                mDefaultDevice.ConnectionStatusChanged -= OnDeviceConnectionStatusChanged;
                mDefaultDevice = null;
            }

            base.Dispose();
            mGateway.Dispose();
        }

        void AddProcessFilter(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return;

            name = name.Trim();
            lock (mProcessFilters)
            {
                for (int i = 0; i < mProcessFilters.Count; i++)
                {
                    if (string.Equals(mProcessFilters[i], name, StringComparison.OrdinalIgnoreCase))
                        return;
                }

                mProcessFilters.Add(name);
            }
        }

        string[] CopyFilters()
        {
            lock (mProcessFilters)
                return mProcessFilters.ToArray();
        }

        async Task<List<PciListedProcess>> ListFilteredAsync()
        {
            // Ask PCI whether anything is attached. An empty name and
            // windows_only false return that process even when it has no
            // window, and an empty list when the user has not attached one
            // yet. The call is what brings the PCI channel up.
            List<PciListedProcess> found = await mGateway.ListAsync(null, false).ConfigureAwait(false);
            if (found == null)
                return null;

            string[] filters = CopyFilters();
            var matched = new List<PciListedProcess>();
            if (filters.Length == 0)
                return matched;

            for (int i = 0; i < found.Count; i++)
            {
                if (!PciDevice.ExecutableMatches(found[i].Executable, filters))
                    continue;

                matched.Add(found[i]);
            }

            // A windowless leftover of the same game can still hold the old
            // save. Prefer a copy that has a window when both are present.
            // A game with no window at all stays in the list.
            KeepWindowedCopies(matched);
            return matched;
        }

        void PickDefaultDevice()
        {
            if (mDefaultDevice != null)
                return;

            IReadOnlyList<IAutoTrackingDevice> devices = Volatile.Read(ref mAvailableDevices);
            if (devices.Count > 0)
                DefaultDevice = devices[0];
        }

        static bool ContainsDevice(IReadOnlyList<IAutoTrackingDevice> devices, IAutoTrackingDevice device)
        {
            for (int i = 0; i < devices.Count; i++)
            {
                if (ReferenceEquals(devices[i], device))
                    return true;
            }

            return false;
        }

        void StartScanTimer()
        {
            lock (mScanTimerGate)
            {
                mWatchProcesses = true;
                if (mScanTimer == null)
                    mScanTimer = new Timer(OnScanTimerElapsed, null, ScanIntervalMs, ScanIntervalMs);
            }
        }

        void EnsureScanTimer()
        {
            lock (mScanTimerGate)
            {
                if (!mWatchProcesses || mScanTimer != null)
                    return;

                mScanTimer = new Timer(OnScanTimerElapsed, null, ScanIntervalMs, ScanIntervalMs);
            }
        }

        void StopScanTimer()
        {
            Timer timer;
            lock (mScanTimerGate)
            {
                mWatchProcesses = false;
                timer = mScanTimer;
                mScanTimer = null;
            }

            if (timer != null)
                timer.Dispose();
        }

        /// <summary>
        /// A second copy can keep running after its window is gone. That
        /// copy still has the old save, and attaching to it marks every
        /// item collected. When one match has a window, ignore the copies
        /// that do not.
        /// </summary>
        static void KeepWindowedCopies(List<PciListedProcess> found)
        {
            bool anyWindow = false;
            for (int i = 0; i < found.Count; i++)
            {
                if (found[i].HasWindow)
                    anyWindow = true;
            }

            if (!anyWindow)
                return;

            for (int i = found.Count - 1; i >= 0; i--)
            {
                if (found[i].HasWindow)
                    continue;

                found.RemoveAt(i);
            }
        }

        static string FormatName(PciListedProcess process)
        {
            string name = Path.GetFileNameWithoutExtension(process.Executable);
            if (string.IsNullOrEmpty(name))
                name = process.Executable;
            if (string.IsNullOrEmpty(name))
                name = "process";

            if (string.IsNullOrWhiteSpace(process.WindowTitle))
                return name + " (" + process.Pid + ")";

            return name + " (" + process.Pid + ") - " + process.WindowTitle;
        }
    }
}
