using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Network;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// Experimental native (Blood) PVS cutover prototype (net.pvs_native = 2).
// Blood reads PvsMetadata/PvsData directly from C# unmanaged memory (via raw pointers) and
// returns per-session (index, action, base_tick) plans. C# builds EntityStates once per
// shared (entity, action, baseTick) key across sessions.
internal sealed partial class PvsSystem
{
    private byte[]? _nativeDirectOutBuf;

    // Reused cutover buffers (avoid per-tick allocations).
    // Per-session buffers are used for parallel direct planning; the shared batch buffers
    // remain for the small sequential path.
    private ulong[] _nativeDataPtrs = Array.Empty<ulong>();
    private int[] _nativePlanIndicesOffsets = Array.Empty<int>();
    private int[] _nativePlanIndicesCounts = Array.Empty<int>();
    private int[] _nativePlanStateOffsets = Array.Empty<int>();
    private int[] _nativePlanStateCounts = Array.Empty<int>();
    private int[][] _nativePlanTaskIds = Array.Empty<int[]>();
    private NativeBuildTask[] _nativeTasks = new NativeBuildTask[4096];
    private int _nativeTaskCount;
    private EntityState?[] _nativeTaskResults = new EntityState?[4096];
    private readonly Dictionary<ulong, int> _nativeTaskKeys = new();
    private int _nativeCutoverTicks;
    private int _nativeCutoverFallbacks;

    // Reused direct pack buffers/builders.
    private byte[] _nativePackBuf = new byte[1024 * 32];
    private int _nativePackLength;
    private readonly List<int> _nativeForceIdx = new(64);
    private readonly List<int> _nativeGlobalIdx = new(64);
    private readonly Dictionary<PvsChunk, int> _nativeChunkMap = new(ReferenceEqualityComparer.Instance);
    private NativeChunkInfo[] _nativeChunkInfos = new NativeChunkInfo[256];
    private int _nativeChunkInfoCount;
    private int[] _nativeChunkContents = new int[4096];
    private int _nativeChunkContentsCount;
    private NativeSessionPack[] _nativeSessionPacks = Array.Empty<NativeSessionPack>();

    // Index -> entity cache filled while building the direct pack; avoids NetEntity dictionary lookups.
    private int _nativeIndexGen;
    private int[] _nativeIndexStamp = Array.Empty<int>();
    private EntityUid[] _nativeIndexUids = Array.Empty<EntityUid>();
    private MetaDataComponent?[] _nativeIndexMetas = Array.Empty<MetaDataComponent?>();

    private void BeginNativeIndexCache()
    {
        _nativeIndexGen++;
        if (_nativeIndexGen == 0)
        {
            Array.Clear(_nativeIndexStamp);
            _nativeIndexGen = 1;
        }
    }

    private void CacheNativeIndex(int index, EntityUid uid, MetaDataComponent meta)
    {
        if (index < 0)
            return;
        if (index >= _nativeIndexStamp.Length)
        {
            var size = Math.Max(_nativeIndexStamp.Length * 2, index + 1024);
            Array.Resize(ref _nativeIndexStamp, size);
            Array.Resize(ref _nativeIndexUids, size);
            Array.Resize(ref _nativeIndexMetas, size);
        }

        _nativeIndexStamp[index] = _nativeIndexGen;
        _nativeIndexUids[index] = uid;
        _nativeIndexMetas[index] = meta;
    }

    private bool TryGetNativeIndexEntity(int index, out EntityUid uid, out MetaDataComponent meta)
    {
        if ((uint)index < (uint)_nativeIndexStamp.Length
            && _nativeIndexStamp[index] == _nativeIndexGen
            && _nativeIndexMetas[index] is { } cached)
        {
            uid = _nativeIndexUids[index];
            meta = cached;
            return true;
        }

        ref var pvsMeta = ref _metadataMemory.GetRef(index);
        if (!EntityManager.TryGetEntityData(pvsMeta.NetEntity, out var uidNullable, out var resolved))
        {
            uid = default;
            meta = null!;
            return false;
        }

        uid = uidNullable.Value;
        meta = resolved;
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct NativePlanState
    {
        public readonly int Index;
        public readonly int Action;
        public readonly uint BaseTick;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeChunkInfo
    {
        public int MapIdx;
        public int RootIdx;
        public byte SameRootMap;
        public byte Pad0;
        public byte Pad1;
        public byte Pad2;
        public int Lod0;
        public int ContentsStart;
        public int ContentsCount;
    }

    private readonly struct NativeBuildTask
    {
        public readonly ICommonSession Session;
        public readonly EntityUid Uid;
        public readonly MetaDataComponent Meta;
        public readonly int Action;
        public readonly uint BaseTick;

        public NativeBuildTask(ICommonSession session, EntityUid uid, MetaDataComponent meta, int action, uint baseTick)
        {
            Session = session;
            Uid = uid;
            Meta = meta;
            Action = action;
            BaseTick = baseTick;
        }
    }

    private sealed class NativeSessionPack
    {
        public byte[] PackBuf = new byte[1024 * 16];
        public int PackLength;
        public byte[] WorkerOutBuf = Array.Empty<byte>();
        public byte[] OutBuf = Array.Empty<byte>();
        public int OutLength;
        public readonly List<(int ChunkId, float Distance)> ChunkInputs = new();
        public readonly List<List<int>> ForcedChains = new();
        public int ExpandMask;
        public List<int>[] ExpandFlat = Array.Empty<List<int>>();
        public NativeExpandGroup[] ExpandGroups = Array.Empty<NativeExpandGroup>();
        public NativeExpandGroup[] SessionOverrideGroups = Array.Empty<NativeExpandGroup>();
        public int NewLimit;
        public int EnterLimit;

        public void Reset(int expandMask)
        {
            ExpandMask = expandMask;
            ChunkInputs.Clear();
            ForcedChains.Clear();
            ExpandFlat = Array.Empty<List<int>>();
            ExpandGroups = Array.Empty<NativeExpandGroup>();
            SessionOverrideGroups = Array.Empty<NativeExpandGroup>();
            NewLimit = 0;
            EnterLimit = 0;
        }
    }

    private static void EnsureNativePackCapacity(ref byte[] buf, ref int pos, int extra)
    {
        var required = pos + extra;
        if (required <= buf.Length)
            return;

        var size = buf.Length;
        if (size == 0)
            size = 1024;
        while (size < required)
            size <<= 1;
        Array.Resize(ref buf, size);
    }

    private static void WriteNativeU8(ref byte[] buf, ref int pos, byte value)
    {
        if (pos >= buf.Length)
            EnsureNativePackCapacity(ref buf, ref pos, 1);
        buf[pos++] = value;
    }

    private static void WriteNativeU32(ref byte[] buf, ref int pos, uint value)
    {
        if (pos + 4 > buf.Length)
            EnsureNativePackCapacity(ref buf, ref pos, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos, 4), value);
        pos += 4;
    }

    private static void WriteNativeF32(ref byte[] buf, ref int pos, float value) =>
        WriteNativeU32(ref buf, ref pos, BitConverter.SingleToUInt32Bits(value));

    private static void WriteNativeBytes(ref byte[] buf, ref int pos, ReadOnlySpan<byte> value)
    {
        EnsureNativePackCapacity(ref buf, ref pos, value.Length);
        value.CopyTo(buf.AsSpan(pos));
        pos += value.Length;
    }

    private static void WriteNativeIntsRaw(ref byte[] buf, ref int pos, List<int> values)
    {
        var span = CollectionsMarshal.AsSpan(values);
        if (span.Length == 0)
            return;

        // BinaryWriter writes little-endian; all supported targets are little-endian x64/arm64.
        var bytes = MemoryMarshal.AsBytes(span);
        EnsureNativePackCapacity(ref buf, ref pos, bytes.Length);
        bytes.CopyTo(buf.AsSpan(pos));
        pos += bytes.Length;
    }

    private static void WriteNativeChain(ref byte[] buf, ref int pos, List<int> chain)
    {
        WriteNativeU32(ref buf, ref pos, (uint)chain.Count);
        WriteNativeIntsRaw(ref buf, ref pos, chain);
    }

    private static void WriteNativeGroup(ref byte[] buf, ref int pos, NativeExpandGroup group)
    {
        WriteNativeChain(ref buf, ref pos, group.Chain);
        WriteNativeU32(ref buf, ref pos, (uint)group.Nodes.Count);
        foreach (var (idx, depth) in group.Nodes)
        {
            WriteNativeU32(ref buf, ref pos, (uint)idx);
            WriteNativeU32(ref buf, ref pos, (uint)depth);
        }
    }

    private void WriteNativeDirectPackHeader(ref byte[] buf, ref int pos, uint curTick, int sessionCount)
    {
        WriteNativeBytes(ref buf, ref pos, "PVSDIR2\0"u8);
        WriteNativeU32(ref buf, ref pos, 2);
        WriteNativeU32(ref buf, ref pos, curTick);
        WriteNativeF32(ref buf, ref pos, _viewSize);
        WriteNativeF32(ref buf, ref pos, ChunkSize);

        WriteNativeU32(ref buf, ref pos, (uint)_nativeForceIdx.Count);
        WriteNativeIntsRaw(ref buf, ref pos, _nativeForceIdx);
        WriteNativeU32(ref buf, ref pos, (uint)_nativeGlobalIdx.Count);
        WriteNativeIntsRaw(ref buf, ref pos, _nativeGlobalIdx);
        WriteNativeU32(ref buf, ref pos, (uint)sessionCount);
    }

    private static void WriteNativeDirectSession(
        ref byte[] buf,
        ref int pos,
        PvsSession session,
        NativeSessionPack info)
    {
        WriteNativeU32(ref buf, ref pos, (uint)session.VisMask);
        WriteNativeU32(ref buf, ref pos, session.FromTick.Value);
        WriteNativeU8(ref buf, ref pos, (byte)(session.RequestedFull ? 1 : 0));
        WriteNativeU8(ref buf, ref pos, 0);
        WriteNativeU8(ref buf, ref pos, 0);
        WriteNativeU8(ref buf, ref pos, 0);
        WriteNativeU32(ref buf, ref pos, (uint)info.NewLimit);
        WriteNativeU32(ref buf, ref pos, (uint)info.EnterLimit);

        WriteNativeU32(ref buf, ref pos, (uint)info.ForcedChains.Count);
        foreach (var chain in info.ForcedChains)
            WriteNativeChain(ref buf, ref pos, chain);

        WriteNativeU32(ref buf, ref pos, (uint)info.ExpandMask);
        WriteNativeU32(ref buf, ref pos, (uint)info.ExpandFlat.Length);
        foreach (var chain in info.ExpandFlat)
            WriteNativeChain(ref buf, ref pos, chain);

        WriteNativeU32(ref buf, ref pos, (uint)info.ExpandGroups.Length);
        foreach (var group in info.ExpandGroups)
            WriteNativeGroup(ref buf, ref pos, group);

        WriteNativeU32(ref buf, ref pos, (uint)info.SessionOverrideGroups.Length);
        foreach (var group in info.SessionOverrideGroups)
            WriteNativeGroup(ref buf, ref pos, group);

        WriteNativeU32(ref buf, ref pos, (uint)info.ChunkInputs.Count);
        foreach (var (chunkId, distance) in info.ChunkInputs)
        {
            WriteNativeU32(ref buf, ref pos, (uint)chunkId);
            WriteNativeF32(ref buf, ref pos, distance);
        }
    }

    internal bool CanShareNativeEntityState(EntityUid uid, MetaDataComponent meta)
    {
        // UserInterfaceComponent builds recipient-dependent Actors state despite not
        // being marked SessionSpecific, so its EntityState must never be shared.
        return (meta.Flags & MetaDataFlags.SessionSpecific) == 0
               && !HasComp<UserInterfaceComponent>(uid);
    }

    private bool NativeCutoverAvailable()
    {
        if (_configManager.GetCVar(PvsNativeCVars.NetPvsNative) != 2 || !CullingEnabled || _sessions.Length == 0)
            return false;

        for (var i = 0; i < _sessions.Length; i++)
        {
            if (_sessions[i].DisableCulling)
                return false;
        }

        unsafe
        {
            return EnsureNativeLoaded();
        }
    }

    private void EnsureNativePlanArrayCapacity(int count)
    {
        if (_nativePlanIndicesCounts.Length >= count)
            return;

        var old = _nativePlanIndicesCounts.Length;
        Array.Resize(ref _nativePlanIndicesOffsets, count);
        Array.Resize(ref _nativePlanIndicesCounts, count);
        Array.Resize(ref _nativePlanStateOffsets, count);
        Array.Resize(ref _nativePlanStateCounts, count);
        Array.Resize(ref _nativePlanTaskIds, count);
        for (var i = old; i < count; i++)
            _nativePlanTaskIds[i] = Array.Empty<int>();
    }

    private void PrepareNativeDirectPacks(PvsSession[] sessions, bool parallelDirect)
    {
        var curTick = _gameTiming.CurTick;
        BeginNativeIndexCache();

        _nativeForceIdx.Clear();
        foreach (var ent in _cachedForceOverride)
        {
            var idx = ent.Ptr.Index;
            if (idx >= 0)
            {
                _nativeForceIdx.Add(idx);
                CacheNativeIndex(idx, ent.Uid, ent.Meta);
            }
        }

        _nativeGlobalIdx.Clear();
        foreach (var ent in _cachedGlobalOverride)
        {
            var idx = ent.Ptr.Index;
            if (idx >= 0)
            {
                _nativeGlobalIdx.Add(idx);
                CacheNativeIndex(idx, ent.Uid, ent.Meta);
            }
        }

        _nativeChunkMap.Clear();
        _nativeChunkInfoCount = 0;
        _nativeChunkContentsCount = 0;
        var chunkCount = 0;

        if (_nativeSessionPacks.Length < sessions.Length)
        {
            var old = _nativeSessionPacks.Length;
            Array.Resize(ref _nativeSessionPacks, sessions.Length);
            for (var i = old; i < sessions.Length; i++)
                _nativeSessionPacks[i] = new NativeSessionPack();
        }

        for (var si = 0; si < sessions.Length; si++)
        {
            var session = sessions[si];
            var expandMask = session.NativeExpandCaptured ? session.NativeExpandMask : session.VisMask;
            var info = _nativeSessionPacks[si];
            info.Reset(expandMask);

            foreach (var (chunk, distance) in session.Chunks)
            {
                if (!_nativeChunkMap.TryGetValue(chunk, out var chunkId))
                {
                    chunkId = chunkCount++;
                    _nativeChunkMap[chunk] = chunkId;

                    var mapIdx = chunk.Map.Comp.PvsData.Index;
                    var rootIdx = chunk.Root.Comp.PvsData.Index;
                    if (mapIdx >= 0)
                        CacheNativeIndex(mapIdx, chunk.Map.Owner, chunk.Map.Comp);
                    if (rootIdx >= 0)
                        CacheNativeIndex(rootIdx, chunk.Root.Owner, chunk.Root.Comp);

                    if (chunkId >= _nativeChunkInfos.Length)
                        Array.Resize(ref _nativeChunkInfos, Math.Max(_nativeChunkInfos.Length * 2, chunkId + 1));

                    var contentsStart = _nativeChunkContentsCount;
                    foreach (var ce in chunk.Contents)
                    {
                        var idx = ce.Ptr.Index;
                        if (idx < 0)
                            continue;

                        if (_nativeChunkContentsCount >= _nativeChunkContents.Length)
                            Array.Resize(ref _nativeChunkContents, _nativeChunkContents.Length * 2);
                        _nativeChunkContents[_nativeChunkContentsCount++] = idx;
                        CacheNativeIndex(idx, ce.Uid, ce.Meta);
                    }

                    _nativeChunkInfos[chunkId] = new NativeChunkInfo
                    {
                        MapIdx = mapIdx,
                        RootIdx = rootIdx,
                        SameRootMap = (byte)(chunk.Map.Owner == chunk.Root.Owner ? 1 : 0),
                        Lod0 = chunk.LodCounts[0],
                        ContentsStart = contentsStart,
                        ContentsCount = _nativeChunkContentsCount - contentsStart,
                    };
                }

                info.ChunkInputs.Add((chunkId, distance));
            }

            foreach (var viewer in session.Viewers)
            {
                var chain = CollectNativeChain(viewer.Owner, -1, null, out _);
                if (chain.Count > 0)
                    info.ForcedChains.Add(chain);
            }
            if (_pvsOverride.SessionForceSend.TryGetValue(session.Session, out var sessionForce))
            {
                foreach (var uid in sessionForce)
                {
                    var chain = CollectNativeChain(uid, -1, null, out _);
                    if (chain.Count > 0)
                        info.ForcedChains.Add(chain);
                }
            }

            info.ExpandFlat = CollectNativeFlatCalls(
                session.NativeExpandCaptured ? session.NativeExpandEntities : null,
                info.ExpandMask,
                null);
            info.ExpandGroups = CollectNativeGroups(
                session.NativeExpandCaptured ? session.NativeExpandRecursiveEntities : null,
                info.ExpandMask,
                null);
            if (_pvsOverride.SessionOverrides.TryGetValue(session.Session, out var sessionOverrides))
                info.SessionOverrideGroups = CollectNativeGroups(sessionOverrides, info.ExpandMask, null);

            if (session.Channel != null)
            {
                info.NewLimit = _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityBudget);
                info.EnterLimit = _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityEnterBudget);
            }
            else
            {
                info.NewLimit = CVars.NetPVSEntityBudget.DefaultValue;
                info.EnterLimit = CVars.NetPVSEntityEnterBudget.DefaultValue;
            }
        }

        _nativeChunkInfoCount = chunkCount;
        EnsureNativePlanArrayCapacity(sessions.Length);

        if (parallelDirect)
        {
            for (var si = 0; si < sessions.Length; si++)
            {
                var info = _nativeSessionPacks[si];
                var buf = info.PackBuf;
                var pos = 0;
                WriteNativeDirectPackHeader(ref buf, ref pos, curTick.Value, 1);
                WriteNativeDirectSession(ref buf, ref pos, sessions[si], info);
                info.PackBuf = buf;
                info.PackLength = pos;
            }
        }
        else
        {
            var buf = _nativePackBuf;
            var pos = 0;
            WriteNativeDirectPackHeader(ref buf, ref pos, curTick.Value, sessions.Length);
            for (var si = 0; si < sessions.Length; si++)
                WriteNativeDirectSession(ref buf, ref pos, sessions[si], _nativeSessionPacks[si]);
            _nativePackBuf = buf;
            _nativePackLength = pos;
        }
    }

    private int NativeMaxOutputBytes(int sessionCount)
    {
        // Compact plan: 4-byte session count + per session 4-byte index count +
        // 4 bytes per toSend index + 4-byte state count + 12 bytes per state entry.
        // Both lists are bounded by the number of metadata slots.
        var metaLen = (long)_metadataMemory.CurrentSize;
        var max = 4L + (long)sessionCount * (8L + metaLen * 16L);
        return (int)Math.Min(int.MaxValue, Math.Max(16384L, max));
    }

    private static int GrowNativeOutputBytes(int current, int max)
    {
        var next = Math.Max((long)current * 2L, (long)current + 4096L);
        if (next > max)
            next = max;
        return (int)next;
    }

    private unsafe bool PlanNativeSessionDirect(PvsSession[] sessions, int si)
    {
        var session = sessions[si];
        var info = _nativeSessionPacks[si];
        var pack = info.PackBuf;
        var packLen = info.PackLength;
        var outBuf = info.WorkerOutBuf;
        var wanted = Math.Max(16384, packLen * 8);
        var maxOut = NativeMaxOutputBytes(1);
        if (wanted > maxOut)
            wanted = maxOut;
        if (outBuf.Length < wanted)
        {
            outBuf = new byte[wanted];
            info.WorkerOutBuf = outBuf;
        }

        var metaPtr = (ulong)_metadataMemory.BaseAddress;
        var metaLen = (uint)_metadataMemory.CurrentSize;
        ulong dataPtr = (ulong)session.DataMemory.BaseAddress;

        while (true)
        {
            long written;
            fixed (NativeChunkInfo* chunksPtr = _nativeChunkInfos)
            fixed (int* contentsPtr = _nativeChunkContents)
            fixed (byte* inPtr = pack)
            fixed (byte* outPtr = outBuf)
            {
                written = _nativePlanDirect(
                    metaPtr,
                    metaLen,
                    (ulong)(&dataPtr),
                    (ulong)chunksPtr,
                    (uint)_nativeChunkInfoCount,
                    (ulong)contentsPtr,
                    (uint)_nativeChunkContentsCount,
                    inPtr,
                    (nuint)packLen,
                    outPtr,
                    (nuint)outBuf.Length);
            }

            if (written == -2)
            {
                if (outBuf.Length >= maxOut)
                {
                    Log.Error($"Native PVS cutover planner output buffer was too small (session {si}, {outBuf.Length} bytes).");
                    return false;
                }

                var next = GrowNativeOutputBytes(outBuf.Length, maxOut);
                outBuf = new byte[next];
                info.WorkerOutBuf = outBuf;
                continue;
            }

            if (written <= 0)
            {
                Log.Error($"Native PVS cutover planner failed with code {written} (session {si}).");
                return false;
            }

            if (!ParseNativeDirectSingleOutput(outBuf, (int)written, si))
                return false;

            info.WorkerOutBuf = outBuf;
            info.OutBuf = outBuf;
            info.OutLength = (int)written;
            return true;
        }
    }

    private bool ParseNativeDirectSingleOutput(byte[] outBuf, int len, int si)
    {
        if (len < 4)
        {
            Log.Error($"Native PVS cutover planner returned a truncated plan ({len} bytes, session {si}).");
            return false;
        }

        var at = 0;
        var sessionCount = BitConverter.ToUInt32(outBuf, at);
        at += 4;
        if (sessionCount != 1)
        {
            Log.Error($"Native PVS cutover planner returned unexpected session count {sessionCount} (expected 1, session {si}).");
            return false;
        }

        return ParseNativeDirectSessionBlock(outBuf, len, ref at, si);
    }

    private bool ParseNativeDirectBatchOutput(PvsSession[] sessions, byte[] outBuf, int len)
    {
        if (len < 4)
        {
            Log.Error($"Native PVS cutover planner returned a truncated plan ({len} bytes).");
            return false;
        }

        var at = 0;
        var sessionCount = BitConverter.ToUInt32(outBuf, at);
        at += 4;
        if (sessionCount != (uint)sessions.Length)
        {
            Log.Error($"Native PVS cutover planner returned unexpected session count {sessionCount} (expected {sessions.Length}).");
            return false;
        }

        for (var si = 0; si < sessions.Length; si++)
        {
            if (!ParseNativeDirectSessionBlock(outBuf, len, ref at, si))
                return false;
        }

        return true;
    }

    private bool ParseNativeDirectSessionBlock(byte[] outBuf, int len, ref int at, int si)
    {
        if (len < at + 4)
        {
            Log.Error($"Native PVS cutover planner returned a truncated plan ({len} bytes, session {si}).");
            return false;
        }

        var indexCount = (int)BitConverter.ToUInt32(outBuf, at);
        at += 4;
        var indexBytes = indexCount * 4;
        if (indexCount < 0 || len < at + indexBytes)
        {
            Log.Error($"Native PVS cutover planner returned truncated toSend ({len} bytes, session {si}, count {indexCount}).");
            return false;
        }

        _nativePlanIndicesOffsets[si] = at;
        _nativePlanIndicesCounts[si] = indexCount;
        at += indexBytes;

        if (len < at + 4)
        {
            Log.Error($"Native PVS cutover planner returned a truncated plan ({len} bytes, session {si}).");
            return false;
        }

        var stateCount = (int)BitConverter.ToUInt32(outBuf, at);
        at += 4;
        var stateBytes = stateCount * 12;
        if (stateCount < 0 || len < at + stateBytes)
        {
            Log.Error($"Native PVS cutover planner returned truncated state plan ({len} bytes, session {si}, count {stateCount}).");
            return false;
        }

        _nativePlanStateOffsets[si] = at;
        _nativePlanStateCounts[si] = stateCount;
        at += stateBytes;

        var taskIds = _nativePlanTaskIds[si];
        if (taskIds.Length < stateCount)
            _nativePlanTaskIds[si] = new int[Math.Max(stateCount, taskIds.Length * 2)];

        return true;
    }

    private unsafe bool NativePlanStatesDirect(PvsSession[] sessions, bool parallelDirect, ParallelOptions opts)
    {
        var metaPtr = (ulong)_metadataMemory.BaseAddress;
        var metaLen = (uint)_metadataMemory.CurrentSize;

        if (parallelDirect)
        {
            var failed = 0;
            Parallel.For(0, sessions.Length, opts, si =>
            {
                if (!PlanNativeSessionDirect(sessions, si))
                    Interlocked.Exchange(ref failed, 1);
            });
            return failed == 0;
        }

        if (_nativeDataPtrs.Length < sessions.Length)
            Array.Resize(ref _nativeDataPtrs, sessions.Length);
        var dataPtrs = _nativeDataPtrs;
        for (var i = 0; i < sessions.Length; i++)
            dataPtrs[i] = (ulong)sessions[i].DataMemory.BaseAddress;

        var pack = _nativePackBuf;
        var packLen = _nativePackLength;
        var wanted = Math.Max(65536, packLen * 8);
        var maxOut = NativeMaxOutputBytes(sessions.Length);
        if (wanted > maxOut)
            wanted = maxOut;
        if (_nativeDirectOutBuf == null || _nativeDirectOutBuf.Length < wanted)
            _nativeDirectOutBuf = new byte[wanted];
        var outBuf = _nativeDirectOutBuf;

        while (true)
        {
            long written;
            fixed (ulong* dataPtr = dataPtrs)
            fixed (NativeChunkInfo* chunksPtr = _nativeChunkInfos)
            fixed (int* contentsPtr = _nativeChunkContents)
            fixed (byte* inPtr = pack)
            fixed (byte* outPtr = outBuf)
            {
                written = _nativePlanDirect(
                    metaPtr,
                    metaLen,
                    (ulong)dataPtr,
                    (ulong)chunksPtr,
                    (uint)_nativeChunkInfoCount,
                    (ulong)contentsPtr,
                    (uint)_nativeChunkContentsCount,
                    inPtr,
                    (nuint)packLen,
                    outPtr,
                    (nuint)outBuf.Length);
            }

            if (written == -2)
            {
                if (outBuf.Length >= maxOut)
                {
                    Log.Error($"Native PVS cutover planner output buffer was too small ({outBuf.Length} bytes).");
                    return false;
                }

                _nativeDirectOutBuf = new byte[GrowNativeOutputBytes(outBuf.Length, maxOut)];
                outBuf = _nativeDirectOutBuf;
                continue;
            }

            if (written <= 0)
            {
                Log.Error($"Native PVS cutover planner failed with code {written}.");
                return false;
            }

            if (!ParseNativeDirectBatchOutput(sessions, outBuf, (int)written))
                return false;

            for (var si = 0; si < sessions.Length; si++)
            {
                _nativeSessionPacks[si].OutBuf = outBuf;
                _nativeSessionPacks[si].OutLength = (int)written;
            }
            return true;
        }
    }

    private void PrepareNativeSession(PvsSession session)
    {
        UpdateSession(session);

        session.NativeExpandCaptured = false;
        session.NativeExpandMask = session.VisMask;
        session.NativeExpandEntities = null;
        session.NativeExpandRecursiveEntities = null;
        var expandEvent = RaiseExpandPvsEvent(session);
        CaptureNativeExpand(session, ref expandEvent);
    }

    private void BuildNativeStateTask(int ti)
    {
        var task = _nativeTasks[ti];
        var state = task.Action == 1
            ? GetFullEntityState(task.Session, task.Uid, task.Meta)
            : GetEntityState(task.Session, task.Uid, new GameTick(task.BaseTick), task.Meta);

        if (task.Action == 3 && state.Empty)
        {
            ReturnEntityState(state);
            _nativeTaskResults[ti] = null;
            return;
        }

        _nativeTaskResults[ti] = state;
    }

    private void FinalizeNativeSession(int si)
    {
        var session = _sessions[si];
        var count = _nativePlanStateCounts[si];
        if (count > 0)
        {
            var taskIds = _nativePlanTaskIds[si];
            for (var ei = 0; ei < count; ei++)
            {
                var id = taskIds[ei];
                if (id < 0)
                    continue;
                var state = _nativeTaskResults[id];
                if (state != null)
                    session.States.Add(state);
            }
        }

        _playerManager.GetPlayerStates(session.FromTick, session.PlayerStates);

        var gameState = new GameState(
            session.FromTick,
            _gameTiming.CurTick,
            Math.Max(session.LastInput, session.LastMessage),
            session.States,
            session.PlayerStates,
            _deletedEntities);

        GameStateTestHook?.Invoke(session.Session, gameState);

        session.ForceSendReliably = session.RequestedFull
            || _gameTiming.CurTick > session.LastReceivedAck + (uint) ForceAckThreshold;

        InterlockedHelper.Min(ref _oldestAck, session.FromTick.Value);

        // PVS benchmarks use dummy sessions.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session.Session.Channel is not DummyChannel)
        {
            session.StateStream = RobustMemoryManager.GetMemoryStream();
            _serializer.SerializeDirect(session.StateStream, gameState);
        }
    }

    private void ClearNativeReferences()
    {
        Array.Clear(_nativeIndexMetas);
        Array.Clear(_nativeIndexUids);
        _nativeTaskKeys.Clear();
        for (var i = 0; i < _nativeTaskCount; i++)
        {
            if (_nativeTaskResults[i] is { } state)
                ReturnEntityState(state);
            _nativeTaskResults[i] = null;
            _nativeTasks[i] = default;
        }

        _nativeTaskCount = 0;
        _nativeChunkMap.Clear();
        _nativeForceIdx.Clear();
        _nativeGlobalIdx.Clear();
        _nativeChunkInfoCount = 0;
        _nativeChunkContentsCount = 0;
    }

    private void AbortNativeCutoverSessions(PvsSession[] sessions)
    {
        for (var si = 0; si < sessions.Length; si++)
        {
            var session = sessions[si];
            if (session.ToSend is { } toSend)
            {
                toSend.Clear();
                _entDataListPool.Return(toSend);
                session.ToSend = null;
            }

            session.States.Clear();
            session.PlayerStates.Clear();
            session.Chunks.Clear();
            session.NativeExpandCaptured = false;
            session.NativeExpandMask = session.VisMask;
            session.NativeExpandEntities = null;
            session.NativeExpandRecursiveEntities = null;
            session.NativeShadowActive = false;
            session.NativeDataSnapshot?.Clear();
        }
    }

    private bool SerializeStatesNative()
    {
        _oldestAck = GameTick.MaxValue.Value;

        var sessions = _sessions;
        var opts = new ParallelOptions { MaxDegreeOfParallelism = _parallelMgr.ParallelProcessCount };
        var parallelSessions = opts.MaxDegreeOfParallelism > 1 && sessions.Length >= 4;
        var prepared = false;
        var cleaned = false;

        try
        {
            // Phase 1: update sessions and capture expand events.
            if (parallelSessions)
            {
                Parallel.For(0, sessions.Length, opts, si => PrepareNativeSession(sessions[si]));
            }
            else
            {
                for (var si = 0; si < sessions.Length; si++)
                    PrepareNativeSession(sessions[si]);
            }
            prepared = true;

            PrepareNativeDirectPacks(sessions, parallelSessions);
            if (!NativePlanStatesDirect(sessions, parallelSessions, opts))
            {
                Log.Warning("Native PVS cutover planning failed; falling back to C# baseline for this tick.");
                _nativeCutoverFallbacks++;
                AbortNativeCutoverSessions(sessions);
                cleaned = true;
                return false;
            }

            _replay.Update();

            // Phase 2: add planner entries to ToSend/history and commit LastSeen only after
            // every session has been planned successfully. Blood planning itself is read-only.
            var curTick = _gameTiming.CurTick;
            for (var si = 0; si < sessions.Length; si++)
            {
                var session = sessions[si];
                var outBuf = _nativeSessionPacks[si].OutBuf;
                var indices = MemoryMarshal.Cast<byte, int>(
                    outBuf.AsSpan(_nativePlanIndicesOffsets[si], _nativePlanIndicesCounts[si] * 4));
                var toSend = session.ToSend!;
                if (toSend.Capacity < indices.Length)
                    toSend.Capacity = Math.Max(indices.Length, toSend.Capacity * 2);
                for (var ei = 0; ei < indices.Length; ei++)
                {
                    var idx = indices[ei];
                    session.DataMemory.GetRef(idx).LastSeen = curTick;
                    toSend.Add(new PvsIndex(idx));
                }

                session.ToSend = null;
                if (!session.PreviouslySent.Add(curTick, toSend, out var oldEntry))
                    continue;

                var fromTick = session.FromTick;
                if (oldEntry.Value.Key <= fromTick || session.Overflow != null)
                {
                    _entDataListPool.Return(oldEntry.Value.Value);
                    continue;
                }

                session.Overflow = oldEntry.Value;
            }

            // Phase 3: collect unique EntityState build tasks, then build them in parallel.
            _nativeTaskCount = 0;
            _nativeTaskKeys.Clear();
            var sharedHits = 0;
            var sharedBuilds = 0;
            var nonShareBuilds = 0;
            var stateEntries = 0;

            for (var si = 0; si < sessions.Length; si++)
            {
                var session = sessions[si];
                var count = _nativePlanStateCounts[si];
                if (count == 0)
                    continue;
                var outBuf = _nativeSessionPacks[si].OutBuf;
                var entries = MemoryMarshal.Cast<byte, NativePlanState>(
                    outBuf.AsSpan(_nativePlanStateOffsets[si], count * 12));
                var taskIds = _nativePlanTaskIds[si];
                for (var ei = 0; ei < count; ei++)
                {
                    taskIds[ei] = -1;
                    var entry = entries[ei];
                    stateEntries++;

                    if (!TryGetNativeIndexEntity(entry.Index, out var uid, out var meta))
                        continue;

                    var canShare = CanShareNativeEntityState(uid, meta);
                    var key = ((ulong)entry.BaseTick << 32) | ((ulong)(uint)entry.Action << 30) | (uint)entry.Index;
                    if (canShare && _nativeTaskKeys.TryGetValue(key, out var existing))
                    {
                        taskIds[ei] = existing;
                        sharedHits++;
                        continue;
                    }

                    var taskId = _nativeTaskCount;
                    if (taskId == _nativeTasks.Length)
                        Array.Resize(ref _nativeTasks, _nativeTasks.Length * 2);
                    _nativeTasks[taskId] = new NativeBuildTask(session.Session, uid, meta, entry.Action, entry.BaseTick);
                    _nativeTaskCount = taskId + 1;
                    taskIds[ei] = taskId;
                    if (canShare)
                    {
                        _nativeTaskKeys[key] = taskId;
                        sharedBuilds++;
                    }
                    else
                    {
                        nonShareBuilds++;
                    }
                }
            }

            var taskCount = _nativeTaskCount;
            if (_nativeTaskResults.Length < taskCount)
            {
                var size = Math.Max(taskCount, _nativeTaskResults.Length * 2);
                _nativeTaskResults = new EntityState?[size];
            }

            var parallelTasks = opts.MaxDegreeOfParallelism > 1 && taskCount >= 32;
            if (parallelTasks)
            {
                Parallel.For(0, taskCount, opts, BuildNativeStateTask);
            }
            else
            {
                for (var ti = 0; ti < taskCount; ti++)
                    BuildNativeStateTask(ti);
            }

            // Phase 3b: assign states to sessions and finalize GameStates.
            if (parallelSessions)
            {
                Parallel.For(0, sessions.Length, opts, FinalizeNativeSession);
            }
            else
            {
                for (var si = 0; si < sessions.Length; si++)
                    FinalizeNativeSession(si);
            }

            // Phase 4: return states once (shared states appear in multiple session lists).
            for (var ti = 0; ti < taskCount; ti++)
            {
                var state = _nativeTaskResults[ti];
                if (state != null)
                {
                    ReturnEntityState(state);
                    _nativeTaskResults[ti] = null;
                }
            }

            for (var si = 0; si < sessions.Length; si++)
            {
                var session = sessions[si];
                session.States.Clear();
                session.PlayerStates.Clear();
                session.Chunks.Clear();
                session.ChunkSet.Clear();
                session.NativeDataSnapshot?.Clear();
                session.NativeShadowActive = false;
                session.NativeExpandEntities = null;
                session.NativeExpandRecursiveEntities = null;
                session.ToSend = null;
            }

            _nativeCutoverTicks++;
            cleaned = true;
            return true;
        }
        finally
        {
            if (prepared && !cleaned)
                AbortNativeCutoverSessions(sessions);
            ClearNativeReferences();
        }
    }
}
