using EmoTracker.Data;
using EmoTracker.Data.AutoTracking;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using PCI;
using Serilog;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace EmoTracker.Providers.PCI
{
    /// <summary>
    /// Client for the Processes and ProcessMemory services on PCI. PCI has its own address
    /// setting, separate from the SNES provider's SNI address.
    /// </summary>
    sealed class PciGateway : IDisposable
    {
        internal enum Reach
        {
            Ok,
            Gone,
            Down,
            // The process is still there. The request itself was rejected.
            Rejected
        }

        const string DefaultAddress = "http://127.0.0.1:8193";
        const string SettingKey = "pci_grpc_address";

        readonly object mGate = new object();
        GrpcChannel mChannel;
        Processes.ProcessesClient mProcesses;
        ProcessMemory.ProcessMemoryClient mMemory;
        string mConnectedAddress;

        public void Dispose()
        {
            lock (mGate)
            {
                if (mChannel == null)
                    return;

                mChannel.Dispose();
                mChannel = null;
                mProcesses = null;
                mMemory = null;
                mConnectedAddress = null;
            }
        }

        public async Task<List<PciListedProcess>> ListAsync(string executable, bool windowsOnly)
        {
            try
            {
                var response = await ProcessClient().ListProcessesAsync(new ListProcessesRequest
                {
                    Executable = executable ?? "",
                    WindowsOnly = windowsOnly
                }, Deadline(5)).ConfigureAwait(false);

                var found = new List<PciListedProcess>();
                foreach (var process in response.Processes)
                {
                    found.Add(new PciListedProcess
                    {
                        Pid = (int)process.Pid,
                        Executable = process.Executable ?? "",
                        HasWindow = process.HasWindow,
                        WindowTitle = process.WindowTitle ?? ""
                    });
                }

                return found;
            }
            catch (Exception ex)
            {
                Log.Debug("[PCI] Process list failed: {Message}", ex.Message);
                return null;
            }
        }

        public Reach Modules(int pid, out bool is64, out string mainModule, Dictionary<string, ulong> modules)
        {
            is64 = false;
            mainModule = null;
            try
            {
                var response = ProcessClient().ListModules(new ListModulesRequest { Pid = (uint)pid }, Deadline(1));
                if (!response.Alive)
                    return Reach.Gone;

                is64 = response.Is64Bit;
                mainModule = response.MainModule;
                if (modules != null)
                {
                    modules.Clear();
                    foreach (var module in response.Modules)
                    {
                        if (!string.IsNullOrEmpty(module.Name))
                            modules[module.Name] = module.Base;
                    }
                }

                return Reach.Ok;
            }
            catch (Exception ex)
            {
                return Failure(ex);
            }
        }

        public Reach Read(int pid, IReadOnlyList<PcReadRequest> requests, PcReadResult[] results, out bool is64, out string mainModule)
        {
            is64 = false;
            mainModule = null;
            if (results == null)
                return Reach.Down;

            for (int i = 0; i < results.Length; i++)
                results[i] = new PcReadResult();

            int count = requests == null ? 0 : requests.Count;
            if (count > results.Length)
                count = results.Length;

            // The service rejects more than 256 ranges in one call.
            const int maxOps = 256;
            bool sawProcess = false;
            for (int start = 0; start < count; start += maxOps)
            {
                int take = Math.Min(maxOps, count - start);
                Reach reach = ReadChunk(pid, requests, start, take, results, out bool chunk64, out string chunkMain);
                if (reach != Reach.Ok)
                    return reach;

                sawProcess = true;
                is64 = chunk64;
                if (!string.IsNullOrEmpty(chunkMain))
                    mainModule = chunkMain;
            }

            if (!sawProcess && count == 0)
            {
                // An empty read is still a probe. Ask the service if the process is alive.
                return ReadChunk(pid, requests, 0, 0, results, out is64, out mainModule);
            }

            return Reach.Ok;
        }

        Reach ReadChunk(int pid, IReadOnlyList<PcReadRequest> requests, int start, int take, PcReadResult[] results, out bool is64, out string mainModule)
        {
            is64 = false;
            mainModule = null;
            try
            {
                var request = new ReadRequest { Pid = (uint)pid };
                var resultIndex = new List<int>(take);
                for (int i = 0; i < take; i++)
                {
                    PcReadRequest source = requests[start + i];
                    if (source == null)
                    {
                        results[start + i].Ok = false;
                        results[start + i].Data = null;
                        continue;
                    }

                    var op = new ReadOp
                    {
                        Module = source.Module ?? "",
                        Offset = source.Offset,
                        Absolute = source.Absolute,
                        Size = (uint)source.Size
                    };
                    if (source.PointerOffsets != null)
                    {
                        for (int o = 0; o < source.PointerOffsets.Count; o++)
                            op.PointerOffsets.Add(source.PointerOffsets[o]);
                    }

                    resultIndex.Add(start + i);
                    request.Ops.Add(op);
                }

                // An empty op list is still a liveness probe. Hits are stored
                // through resultIndex, so a skipped null does not shift the
                // following results.
                var response = MemoryClient().Read(request, Deadline(1));
                if (!response.Alive)
                    return Reach.Gone;

                is64 = response.Is64Bit;
                mainModule = response.MainModule;
                int hits = Math.Min(resultIndex.Count, response.Hits.Count);
                for (int i = 0; i < hits; i++)
                {
                    int at = resultIndex[i];
                    results[at].Ok = response.Hits[i].Ok;
                    results[at].Data = response.Hits[i].Data == null ? null : response.Hits[i].Data.ToByteArray();
                }

                return Reach.Ok;
            }
            catch (Exception ex)
            {
                return Failure(ex);
            }
        }

        public Reach Write(int pid, IReadOnlyList<PcWriteRequest> requests, bool[] oks, out bool is64, out string mainModule)
        {
            is64 = false;
            mainModule = null;
            if (oks == null)
                return Reach.Down;

            for (int i = 0; i < oks.Length; i++)
                oks[i] = false;

            int count = requests == null ? 0 : requests.Count;
            if (count > oks.Length)
                count = oks.Length;
            if (count == 0)
                return Reach.Ok;

            // The service rejects more than 256 ranges in one call.
            const int maxOps = 256;
            for (int start = 0; start < count; start += maxOps)
            {
                int take = Math.Min(maxOps, count - start);
                Reach reach = WriteChunk(pid, requests, start, take, oks, out bool chunk64, out string chunkMain);
                if (reach != Reach.Ok)
                    return reach;

                is64 = chunk64;
                if (!string.IsNullOrEmpty(chunkMain))
                    mainModule = chunkMain;
            }

            return Reach.Ok;
        }

        Reach WriteChunk(int pid, IReadOnlyList<PcWriteRequest> requests, int start, int take, bool[] oks, out bool is64, out string mainModule)
        {
            is64 = false;
            mainModule = null;
            try
            {
                var request = new WriteRequest { Pid = (uint)pid };
                var resultIndex = new List<int>(take);
                for (int i = 0; i < take; i++)
                {
                    PcWriteRequest source = requests[start + i];
                    if (source == null)
                    {
                        oks[start + i] = false;
                        continue;
                    }

                    var op = new WriteOp
                    {
                        Module = source.Module ?? "",
                        Offset = source.Offset,
                        Absolute = source.Absolute,
                        Data = ByteString.CopyFrom(source.Data ?? Array.Empty<byte>())
                    };
                    if (source.PointerOffsets != null)
                    {
                        for (int o = 0; o < source.PointerOffsets.Count; o++)
                            op.PointerOffsets.Add(source.PointerOffsets[o]);
                    }

                    resultIndex.Add(start + i);
                    request.Ops.Add(op);
                }

                if (request.Ops.Count == 0)
                    return Reach.Ok;

                var response = MemoryClient().Write(request, Deadline(1));
                if (!response.Alive)
                    return Reach.Gone;

                is64 = response.Is64Bit;
                mainModule = response.MainModule;
                int hits = Math.Min(resultIndex.Count, response.Hits.Count);
                for (int i = 0; i < hits; i++)
                    oks[resultIndex[i]] = response.Hits[i].Ok;

                return Reach.Ok;
            }
            catch (Exception ex)
            {
                return Failure(ex);
            }
        }

        /// <summary>Full executable path, or null when PCI cannot see the process.</summary>
        public string ImagePath(int pid)
        {
            if (pid <= 0)
                return null;

            try
            {
                var response = ProcessClient().QueryImage(new QueryImageRequest { Pid = (uint)pid }, Deadline(1));
                if (!response.Found || string.IsNullOrEmpty(response.FilePath))
                    return null;
                return response.FilePath;
            }
            catch (Exception ex)
            {
                Log.Debug("[PCI] Image query failed: {Message}", ex.Message);
                return null;
            }
        }

        Processes.ProcessesClient ProcessClient()
        {
            lock (mGate)
            {
                Connect();
                return mProcesses;
            }
        }

        ProcessMemory.ProcessMemoryClient MemoryClient()
        {
            lock (mGate)
            {
                Connect();
                return mMemory;
            }
        }

        // Called with mGate held. A changed pci_grpc_address replaces the
        // channel. The previous channel is dropped so the next call uses
        // the new address without restarting EmoTracker.
        void Connect()
        {
            string address = ApplicationSettings.Instance.GetProviderSetting(SettingKey, DefaultAddress);
            if (mProcesses != null && string.Equals(mConnectedAddress, address, StringComparison.OrdinalIgnoreCase))
                return;

            GrpcChannel previous = mChannel;
            string userAgent = "EmoTracker/" + Core.ApplicationVersion.Current;
            mChannel = GrpcChannel.ForAddress(address, new GrpcChannelOptions
            {
                HttpHandler = new UserAgentHandler(userAgent)
            });
            mProcesses = new Processes.ProcessesClient(mChannel);
            mMemory = new ProcessMemory.ProcessMemoryClient(mChannel);
            mConnectedAddress = address;
            if (previous != null)
                previous.Dispose();
        }

        static Reach Failure(Exception ex)
        {
            if (ex is RpcException rpc && rpc.StatusCode == StatusCode.InvalidArgument)
            {
                Log.Warning("[PCI] Memory call was rejected: {Message}", rpc.Status.Detail);
                return Reach.Rejected;
            }

            Log.Debug("[PCI] Memory reader call failed: {Message}", ex.Message);
            return Reach.Down;
        }

        static CallOptions Deadline(int seconds)
        {
            return new CallOptions(deadline: DateTime.UtcNow.AddSeconds(seconds), cancellationToken: CancellationToken.None);
        }

        sealed class UserAgentHandler : DelegatingHandler
        {
            readonly string mUserAgent;

            public UserAgentHandler(string userAgent) : base(new HttpClientHandler())
            {
                mUserAgent = userAgent;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                request.Headers.UserAgent.Clear();
                request.Headers.UserAgent.ParseAdd(mUserAgent);
                return base.SendAsync(request, cancellationToken);
            }
        }
    }

    sealed class PciListedProcess
    {
        public int Pid;
        public string Executable;
        public bool HasWindow;
        public string WindowTitle;
    }
}
