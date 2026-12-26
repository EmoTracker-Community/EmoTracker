using EmoTracker.Core.Services.Backends;
using EmoTracker.Data.AutoTracking;
using EmoTracker.Data.Packages;
using EmoTracker.Data.Sessions;
using NLua;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Xunit;

namespace EmoTracker.SourceGenerators.Tests
{
    public class MemorySegmentCallbackTests
    {
        const string SegmentLua = @"
calls = 0
last = -1
function no_return(seg)
  calls = calls + 1
  last = seg:ReadUInt8(0)
end
function ret_nil(seg)
  calls = calls + 1
  return nil
end
function ret_true(seg)
  calls = calls + 1
  return true
end
function ret_false(seg)
  calls = calls + 1
  return false
end
function boom(seg)
  error('boom')
end
function flip(seg)
  calls = calls + 1
  if mode == 'false' then
    return false
  end
end
function bump_once(seg)
  calls = calls + 1
  last = seg:ReadUInt8(0)
  if calls == 1 then
    probe:Bump()
  end
end
";

        const string WatchLua = @"
watch_calls = 0
function watch_nil(store, names)
  watch_calls = watch_calls + 1
end
function watch_false(store, names)
  watch_calls = watch_calls + 1
  return false
end
";

        [Fact]
        public void DirtySegment_WaitsForPeriod_UntilMarkDirtyOrClockJump()
        {
            var provider = new ByteProvider();
            var segment = new CountingSegment(1000);

            Assert.True(segment.Dirty);
            Assert.True(segment.ShouldUpdate(DateTime.Now));

            segment.Freeze();
            Assert.False(segment.ShouldUpdate(DateTime.Now));
            segment.Unfreeze();

            Assert.Equal(MemoryUpdateResult.Success, segment.UpdateWithConnector(provider, null));
            Assert.Equal(1, segment.Updates);
            Assert.True(segment.Dirty);
            Assert.False(segment.ShouldUpdate(DateTime.Now));
            Assert.True(segment.ShouldUpdate(DateTime.Now.AddMinutes(-5)));
            Assert.True(segment.ShouldUpdate(DateTime.Now.AddMilliseconds(1000)));

            // Bytes did not change, but Dirty still means the callback has
            // not accepted the snapshot, so the read invokes it again.
            Assert.Equal(MemoryUpdateResult.Success, segment.UpdateWithConnector(provider, null));
            Assert.Equal(2, segment.Updates);
            Assert.False(segment.ShouldUpdate(DateTime.Now));

            segment.MarkDirty();
            Assert.True(segment.ShouldUpdate(DateTime.Now));
        }

        [Fact]
        public void CleanSegment_SkipsCallback_WhenBytesAreUnchanged()
        {
            var provider = new ByteProvider();
            var segment = new CountingSegment(1000) { ClearDirty = true };

            Assert.Equal(MemoryUpdateResult.Success, segment.UpdateWithConnector(provider, null));
            Assert.False(segment.Dirty);
            Assert.Equal(1, segment.Updates);

            Assert.Equal(MemoryUpdateResult.Success, segment.UpdateWithConnector(provider, null));
            Assert.Equal(1, segment.Updates);
        }

        [Fact]
        public void NilAndTrue_ClearDirty_FalseDoesNot()
        {
            UsingDispatch(new QueuedDispatch(), dispatch =>
            {
                var provider = new ByteProvider();
                provider.Payload[0] = 7;

                var missing = Track("no_return");
                Assert.Equal(MemoryUpdateResult.Success, missing.Segment.UpdateWithConnector(provider, null));
                Assert.False(missing.Segment.Dirty);
                Assert.False(missing.Segment.ShouldUpdate(DateTime.Now));
                Assert.Equal(1, Calls(missing.State));
                Assert.Equal(7, Last(missing.State));

                var nil = Track("ret_nil");
                Assert.Equal(MemoryUpdateResult.Success, nil.Segment.UpdateWithConnector(provider, null));
                Assert.False(nil.Segment.Dirty);

                var yes = Track("ret_true");
                Assert.Equal(MemoryUpdateResult.Success, yes.Segment.UpdateWithConnector(provider, null));
                Assert.False(yes.Segment.Dirty);

                var no = Track("ret_false");
                Assert.Equal(MemoryUpdateResult.Success, no.Segment.UpdateWithConnector(provider, null));
                Assert.True(no.Segment.Dirty);
                Assert.False(no.Segment.ShouldUpdate(DateTime.Now));
                no.Segment.MarkDirty();
                Assert.True(no.Segment.ShouldUpdate(DateTime.Now));

                var thrown = Track("boom");
                Assert.Equal(MemoryUpdateResult.Success, thrown.Segment.UpdateWithConnector(provider, null));
                Assert.True(thrown.Segment.Dirty);

                var flip = Track("flip");
                Assert.Equal(MemoryUpdateResult.Success, flip.Segment.UpdateWithConnector(provider, null));
                Assert.False(flip.Segment.Dirty);
                flip.State.Scripts.ExecuteLuaString("mode = 'false'");
                provider.Payload[0] = 8;
                Assert.Equal(MemoryUpdateResult.Success, flip.Segment.UpdateWithConnector(provider, null));
                Assert.True(flip.Segment.Dirty);
                Assert.False(flip.Segment.ShouldUpdate(DateTime.Now));
            });
        }

        [Fact]
        public void PollsWhileCallbackIsQueued_PostOneInvoke_WithLatestBytes()
        {
            var dispatch = new QueuedDispatch { Hold = true };
            UsingDispatch(dispatch, _ =>
            {
                var provider = new ByteProvider();
                var tracked = Track("no_return");
                for (byte value = 1; value <= 5; value++)
                {
                    provider.Payload[0] = value;
                    Assert.Equal(MemoryUpdateResult.Success, tracked.Segment.UpdateWithConnector(provider, null));
                }

                Assert.Equal(1, dispatch.Posts);
                Assert.Single(dispatch.Pending);
                dispatch.Pending[0]();

                Assert.Equal(1, Calls(tracked.State));
                Assert.Equal(5, Last(tracked.State));
                Assert.False(tracked.Segment.Dirty);
                Assert.Equal(1, dispatch.Posts);
            });
        }

        [Fact]
        public void UpdateDuringCallback_PostsOneFollowUp_AfterTheCallbackReturns()
        {
            var dispatch = new QueuedDispatch();
            UsingDispatch(dispatch, _ =>
            {
                var provider = new ByteProvider();
                provider.Payload[0] = 1;
                var tracked = Track("bump_once");
                var probe = new SegmentProbe
                {
                    Provider = provider,
                    Segment = tracked.Segment,
                    Dispatch = dispatch
                };
                tracked.State.Scripts.SetGlobalObject("probe", probe);

                Assert.Equal(MemoryUpdateResult.Success, tracked.Segment.UpdateWithConnector(provider, null));

                Assert.Equal(1, probe.PostsAtBump);
                Assert.Equal(2, Calls(tracked.State));
                Assert.Equal(2, Last(tracked.State));
                Assert.Equal(2, dispatch.Posts);
                Assert.False(tracked.Segment.Dirty);
            });
        }

        [Fact]
        public void VariableWatch_NilClearsForce_FalseWaitsForPeriod()
        {
            UsingDispatch(new QueuedDispatch(), _ =>
            {
                var state = new TrackerState("watch");
                state.Scripts.BootstrapInterpreter();
                state.Scripts.ExecuteLuaString(WatchLua);
                var provider = new ProcessProvider();

                var nilWatch = new LuaVariableWatch("nil", Array.Empty<string>(), 1000);
                nilWatch.State = state;
                nilWatch.Callback = (LuaFunction)state.Scripts.GetLuaGlobal("watch_nil");
                nilWatch.MarkDirty();
                Assert.Equal(MemoryUpdateResult.Success, nilWatch.UpdateWithConnector(provider, null));
                Assert.Equal(1, WatchCalls(state));
                Assert.False(nilWatch.ShouldUpdate(DateTime.UtcNow));
                Assert.Equal(MemoryUpdateResult.Success, nilWatch.UpdateWithConnector(provider, null));
                Assert.Equal(1, WatchCalls(state));

                var falseWatch = new LuaVariableWatch("false", Array.Empty<string>(), 1000);
                falseWatch.State = state;
                falseWatch.Callback = (LuaFunction)state.Scripts.GetLuaGlobal("watch_false");
                falseWatch.MarkDirty();
                Assert.Equal(MemoryUpdateResult.Success, falseWatch.UpdateWithConnector(provider, null));
                Assert.Equal(2, WatchCalls(state));
                Assert.False(falseWatch.ShouldUpdate(DateTime.UtcNow));
                falseWatch.MarkDirty();
                Assert.True(falseWatch.ShouldUpdate(DateTime.UtcNow));
            });
        }

        static Tracked Track(string functionName)
        {
            var state = new TrackerState(functionName);
            state.Scripts.BootstrapInterpreter();
            state.Scripts.ExecuteLuaString(SegmentLua);
            var function = (LuaFunction)state.Scripts.GetLuaGlobal(functionName);
            var segment = state.Scripts.AddMemoryWatch(functionName, 0, 4, function, 1000);
            return new Tracked { State = state, Segment = segment };
        }

        static long Calls(TrackerState state)
        {
            return Convert.ToInt64(state.Scripts.GetLuaGlobal("calls"));
        }

        static int Last(TrackerState state)
        {
            return Convert.ToInt32(state.Scripts.GetLuaGlobal("last"));
        }

        static long WatchCalls(TrackerState state)
        {
            return Convert.ToInt64(state.Scripts.GetLuaGlobal("watch_calls"));
        }

        static void UsingDispatch(QueuedDispatch dispatch, Action<QueuedDispatch> body)
        {
            var previous = DispatchService.Backend;
            DispatchService.SetServiceBackend(dispatch);
            try
            {
                body(dispatch);
            }
            finally
            {
                DispatchService.SetServiceBackend(previous);
            }
        }

        sealed class Tracked
        {
            public TrackerState State;
            public LuaMemorySegment Segment;
        }

        public sealed class SegmentProbe
        {
            public ByteProvider Provider;
            public LuaMemorySegment Segment;
            public int PostsAtBump;
            internal QueuedDispatch Dispatch;

            public void Bump()
            {
                Provider.Payload[0]++;
                Segment.UpdateWithConnector(Provider, null);
                PostsAtBump = Dispatch.Posts;
            }
        }

        sealed class CountingSegment : MemorySegment
        {
            public int Updates;
            public bool ClearDirty;

            public CountingSegment(int period) : base("count", 0, 4, period)
            {
            }

            protected override void OnSegmentDataUpdated()
            {
                Updates++;
                if (ClearDirty)
                    Dirty = false;
            }
        }

        internal sealed class QueuedDispatch : IDispatchServiceBackend
        {
            public readonly List<Action> Pending = new List<Action>();
            public int Posts;
            public bool Hold;

            public void BeginInvoke(Action action)
            {
                Posts++;
                if (Hold)
                    Pending.Add(action);
                else
                    action();
            }

            public void Invoke(Action action) => action();
            public T Invoke<T>(Func<T> func) => func();
            public Task Invoke(Func<Task> func) => func();
            public Task BeginInvoke(Func<Task> func) => func();
        }

        public class ByteProvider : IAutoTrackingProvider
        {
            public byte[] Payload = new byte[4];
            public string UID => "stub";
            public string DisplayName => "stub";
            public IReadOnlyList<GamePlatform> SupportedPlatforms => Array.Empty<GamePlatform>();
            public Task RefreshDevicesAsync() => Task.CompletedTask;
            public IReadOnlyList<IAutoTrackingDevice> AvailableDevices => Array.Empty<IAutoTrackingDevice>();
            public IAutoTrackingDevice DefaultDevice { get; set; }
            public bool CanConnectWithoutDevice => false;
            public Task ConnectAsync() => Task.CompletedTask;
            public Task DisconnectAsync() => Task.CompletedTask;
            public bool IsConnected => true;
            public event EventHandler<bool> ConnectionStatusChanged { add { } remove { } }
            public event EventHandler AvailableDevicesChanged { add { } remove { } }

            public bool Read(ulong startAddress, byte[] buffer)
            {
                int count = Math.Min(buffer.Length, Payload.Length);
                Buffer.BlockCopy(Payload, 0, buffer, 0, count);
                return true;
            }

            public bool Read8(ulong address, out byte value) { value = 0; return false; }
            public bool Read16(ulong address, out ushort value) { value = 0; return false; }
            public bool Read32(ulong address, out uint value) { value = 0; return false; }
            public bool Read64(ulong address, out ulong value) { value = 0; return false; }
            public bool Write(ulong startAddress, byte[] buffer) => false;
            public bool Write8(ulong address, byte value) => false;
            public bool Write16(ulong address, ushort value) => false;
            public bool Write32(ulong address, uint value) => false;
            public bool Write64(ulong address, ulong value) => false;
            public Task<(bool success, byte[] data)> ReadAsync(ulong startAddress, int length) => Task.FromResult((false, Array.Empty<byte>()));
            public Task<(bool success, byte value)> Read8Async(ulong address) => Task.FromResult((false, (byte)0));
            public Task<(bool success, ushort value)> Read16Async(ulong address) => Task.FromResult((false, (ushort)0));
            public Task<(bool success, uint value)> Read32Async(ulong address) => Task.FromResult((false, (uint)0));
            public Task<(bool success, ulong value)> Read64Async(ulong address) => Task.FromResult((false, (ulong)0));
            public Task<bool> WriteAsync(ulong startAddress, byte[] buffer) => Task.FromResult(false);
            public Task<bool> Write8Async(ulong address, byte value) => Task.FromResult(false);
            public Task<bool> Write16Async(ulong address, ushort value) => Task.FromResult(false);
            public Task<bool> Write32Async(ulong address, uint value) => Task.FromResult(false);
            public Task<bool> Write64Async(ulong address, ulong value) => Task.FromResult(false);
            public IReadOnlyList<IProviderOption> Options => Array.Empty<IProviderOption>();
            public IReadOnlyList<IProviderOperation> Operations => Array.Empty<IProviderOperation>();
            public void Dispose() { }
        }

        sealed class ProcessProvider : ByteProvider, IProcessMemorySource
        {
            public IProcessMemory ProcessMemory { get; } = new LiveProcess();
        }

        sealed class LiveProcess : IProcessMemory
        {
            public bool IsAlive => true;
            public bool Is64Bit => true;
            public string MainModuleName => "Game.exe";
            public bool TryGetModuleBase(string moduleName, out ulong baseAddress)
            {
                baseAddress = 0;
                return false;
            }

            public bool ReadVirtual(ulong address, byte[] buffer) => false;
        }
    }
}
