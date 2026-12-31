using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NetSerializer;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Log;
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
    private readonly ParallelOptions _nativeParallelOptions = new();

    // Reused cutover buffers (avoid per-tick allocations).
    // Per-session buffers are used for parallel direct planning; the shared batch buffers
    // remain for the small sequential path.
    private ulong[] _nativeDataPtrs = Array.Empty<ulong>();
    private int[] _nativePlanStateOffsets = Array.Empty<int>();
    private int[] _nativePlanStateCounts = Array.Empty<int>();
    private int[][] _nativePlanTaskIds = Array.Empty<int[]>();
    private NativeBuildTask[] _nativeTasks = new NativeBuildTask[4096];
    private int _nativeTaskCount;
    private EntityState?[] _nativeTaskResults = new EntityState?[4096];
    // Flat generation-stamped open-addressing map for shared EntityState tasks.
    // Avoids Dictionary node/hash overhead and per-tick clearing.
    private ulong[] _nativeTaskKeyKeys = Array.Empty<ulong>();
    private int[] _nativeTaskKeyValues = Array.Empty<int>();
    private int[] _nativeTaskKeyStamps = Array.Empty<int>();
    private int _nativeTaskKeyGen;
    private int _nativeTaskKeyCount;
    private int _nativeCutoverTicks;
    private int _nativeCutoverFallbacks;

    // Shared pre-serialized EntityState wire-fragment assembly state (ABI 3).
    private const int NativeMaxWireBytes = 256 * 1024 * 1024;
    private static readonly byte[] EmptyNetListWire = { 1 };
    private readonly List<NativeWireWorker> _nativeWireWorkersAll = new();
    private readonly Stack<NativeWireWorker> _nativeWireWorkerPool = new();
    private readonly object _nativeWireWorkersLock = new();
    private ulong[] _nativeWireWorkerPtrs = Array.Empty<ulong>();
    private NativeFragRef[] _nativeTaskFragRefs = new NativeFragRef[4096];
    private NativeFragSlice[] _nativeFragSlices = new NativeFragSlice[4096];
    private NativeFragSlice[] _nativeFragSlicesPinnedBuffer = Array.Empty<NativeFragSlice>();
    private GCHandle _nativeFragSlicesPin;
    private byte[] _nativeDeletionsWireBuf = new byte[1024];
    private byte[] _nativeDeletionsPinnedBuffer = Array.Empty<byte>();
    private GCHandle _nativeDeletionsPin;
    private int _nativeDeletionsWireLen;
    private int _nativeWireAssembledSessions;
    private int _nativeWireFallbacks;
    private bool _nativeUseWireThisTick;
    private ulong _nativeDeletionsPtr;
    private ulong _nativeFragSlicesPtr;
    private uint _nativeFragSlicesCount;
    private Serializer? _nativeRawSerializer;
    private bool _nativeRawSerializerResolved;

    // Reused direct pack buffers/builders.
    private byte[] _nativePackBuf = new byte[1024 * 32];
    private int _nativePackLength;
    private readonly List<int> _nativeForceIdx = new(64);
    private readonly List<int> _nativeGlobalIdx = new(64);
    private ulong _nativePackGeneration;
    private NativeChunkInfo[] _nativeChunkInfos = new NativeChunkInfo[256];
    private int _nativeChunkInfoCount;
    private int[] _nativeChunkContents = new int[4096];
    private int _nativeChunkContentsCount;
    private NativeSessionPack[] _nativeSessionPacks = Array.Empty<NativeSessionPack>();

    // Only state-building entities need a managed EntityUid/MetaDataComponent resolution.
    // Unchanged visible entities never resolve the dictionary: the parser works directly
    // on the unmanaged metadata/data slots.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetNativeIndexEntity(int index, out EntityUid uid, out MetaDataComponent meta)
    {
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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFragSlice
    {
        public ulong Ptr;
        public uint Length;
        public uint Pad;
    }

    private readonly record struct NativeFragRef(int BufIndex, int Offset, int Length);

    private sealed class NativeWireWorker
    {
        public readonly int BufIndex;
        public readonly MemoryStream Stream = new(64 * 1024);
        public byte[] PinnedBuffer = Array.Empty<byte>();
        public GCHandle PinnedHandle;

        public NativeWireWorker(int bufIndex)
        {
            BufIndex = bufIndex;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public ulong GetPinnedBufferPtr()
        {
            var buf = Stream.GetBuffer();
            if (!ReferenceEquals(PinnedBuffer, buf) || !PinnedHandle.IsAllocated)
            {
                if (PinnedHandle.IsAllocated)
                    PinnedHandle.Free();
                PinnedBuffer = buf;
                PinnedHandle = GCHandle.Alloc(buf, GCHandleType.Pinned);
            }

            return (ulong)PinnedHandle.AddrOfPinnedObject();
        }
    }

    private sealed class NativeSessionPack
    {
        public byte[] PackBuf = new byte[1024 * 16];
        public int PackLength;
        public byte[] WorkerOutBuf = Array.Empty<byte>();
        public byte[] OutBuf = Array.Empty<byte>();
        public ulong[] SeenBits = Array.Empty<ulong>();
        public int[] SeenStamps = Array.Empty<int>();
        public int SeenGen;
        public byte[] WireOutBuf = Array.Empty<byte>();
        public readonly MemoryStream PlayerStatesStream = new(256);
    }

    // Pirate: only the serial pack writer uses these. Workers read the finished byte buffers.
    private readonly List<int> _nativeChainScratch = new();
    private readonly List<(int Index, int Depth)> _nativeChildScratch = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnsureNativePackCapacity(ref byte[] buf, ref int pos, int extra)
    {
        var required = checked(pos + extra);
        if (required <= buf.Length)
            return;

        var size = buf.Length;
        if (size == 0)
            size = 1024;
        while (size < required)
            size = (int)Math.Min(int.MaxValue, (long)size * 2);
        Array.Resize(ref buf, size);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    private uint WriteNativeOverride(ref byte[] buf, ref int pos, EntityUid uid, int mask, bool recursive)
    {
        var chain = CollectNativeChain(uid, mask, null, out var root, _nativeChainScratch);
        if (chain.Count == 0)
            return 0;

        WriteNativeU32(ref buf, ref pos, (uint)chain.Count);
        WriteNativeIntsRaw(ref buf, ref pos, chain);
        if (!recursive)
            return 1;

        _nativeChildScratch.Clear();
        if (root != null)
            CollectNativeChildTree(root, mask, _nativeChildScratch, null, 0);
        WriteNativeU32(ref buf, ref pos, (uint)_nativeChildScratch.Count);
        foreach (var (idx, depth) in _nativeChildScratch)
        {
            WriteNativeU32(ref buf, ref pos, (uint)idx);
            WriteNativeU32(ref buf, ref pos, (uint)depth);
        }

        return 1;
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

    private void WriteNativeDirectSessionHeader(ref byte[] buf, ref int pos, PvsSession session)
    {
        WriteNativeU32(ref buf, ref pos, (uint)session.VisMask);
        WriteNativeU32(ref buf, ref pos, session.FromTick.Value);
        WriteNativeU32(ref buf, ref pos, session.RequestedFull ? 1u : 0u);
        var channel = session.Channel;
        int newLimit;
        int enterLimit;
        if (channel == null || channel is DummyChannel)
        {
            // Dummy channels never receive replicated CVar overrides, so skip the
            // locked dictionary lookups for every benchmark session.
            newLimit = CVars.NetPVSEntityBudget.DefaultValue;
            enterLimit = CVars.NetPVSEntityEnterBudget.DefaultValue;
        }
        else
        {
            newLimit = _netConfigManager.GetClientCVar(channel, CVars.NetPVSEntityBudget);
            enterLimit = _netConfigManager.GetClientCVar(channel, CVars.NetPVSEntityEnterBudget);
        }
        WriteNativeU32(ref buf, ref pos, (uint)newLimit);
        WriteNativeU32(ref buf, ref pos, (uint)enterLimit);

        _pvsOverride.SessionForceSend.TryGetValue(session.Session, out var forced);
        WriteNativeOverrideBlock(ref buf, ref pos, -1, false, overrides: forced, viewers: session.Viewers);

        var mask = session.NativeExpand?.VisMask ?? session.VisMask;
        WriteNativeU32(ref buf, ref pos, (uint)mask);
        WriteNativeOverrideBlock(ref buf, ref pos, mask, false, session.NativeExpand?.Entities);
        WriteNativeOverrideBlock(ref buf, ref pos, mask, true, session.NativeExpand?.RecursiveEntities);
        _pvsOverride.SessionOverrides.TryGetValue(session.Session, out var overrides);
        WriteNativeOverrideBlock(ref buf, ref pos, mask, true, overrides: overrides);
        WriteNativeU32(ref buf, ref pos, (uint)session.Chunks.Count);
    }

    private void WriteNativeOverrideBlock(
        ref byte[] buf, ref int pos, int mask, bool recursive,
        List<EntityUid>? expanded = null, HashSet<EntityUid>? overrides = null,
        ReadOnlySpan<Entity<TransformComponent, EyeComponent?>> viewers = default)
    {
        // Only non-empty chains count. Backfill by offset so buffer growth is safe.
        var countOffset = pos;
        pos = checked(pos + sizeof(uint));
        uint count = 0;
        foreach (var viewer in viewers)
            count += WriteNativeOverride(ref buf, ref pos, viewer.Owner, mask, recursive);
        if (expanded != null)
        {
            foreach (var uid in expanded)
                count += WriteNativeOverride(ref buf, ref pos, uid, mask, recursive);
        }
        if (overrides != null)
        {
            foreach (var uid in overrides)
                count += WriteNativeOverride(ref buf, ref pos, uid, mask, recursive);
        }

        WriteNativeU32(ref buf, ref countOffset, count);
    }

    internal bool CanShareNativeEntityState(EntityUid uid, MetaDataComponent meta)
    {
        // UserInterfaceComponent builds recipient-dependent Actors state despite not
        // being marked SessionSpecific, so its EntityState must never be shared.
        return (meta.Flags & MetaDataFlags.SessionSpecific) == 0
               && (!_hasUiQuery || !_uiQuery.HasComponent(uid));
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
        if (_nativePlanStateCounts.Length >= count)
            return;

        var old = _nativePlanStateCounts.Length;
        Array.Resize(ref _nativePlanStateOffsets, count);
        Array.Resize(ref _nativePlanStateCounts, count);
        Array.Resize(ref _nativePlanTaskIds, count);
        for (var i = old; i < count; i++)
            _nativePlanTaskIds[i] = Array.Empty<int>();
    }

    private void PrepareNativeDirectPacks(PvsSession[] sessions, bool parallelDirect)
    {
        var curTick = _gameTiming.CurTick;

        _nativeForceIdx.Clear();
        foreach (var ent in _cachedForceOverride)
        {
            var idx = ent.Ptr.Index;
            if (idx >= 0)
                _nativeForceIdx.Add(idx);
        }

        _nativeGlobalIdx.Clear();
        foreach (var ent in _cachedGlobalOverride)
        {
            var idx = ent.Ptr.Index;
            if (idx >= 0)
                _nativeGlobalIdx.Add(idx);
        }

        // Pirate: each pack is prepared serially before parallel planning. Reuse a
        // chunk's slot for subsequent viewers without hashing it or retaining references.
        var generation = ++_nativePackGeneration;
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

        _nativePackLength = 0;
        if (!parallelDirect)
            WriteNativeDirectPackHeader(ref _nativePackBuf, ref _nativePackLength, curTick.Value, sessions.Length);

        for (var si = 0; si < sessions.Length; si++)
        {
            var session = sessions[si];
            var info = _nativeSessionPacks[si];
            ref var buf = ref (parallelDirect ? ref info.PackBuf : ref _nativePackBuf);
            var pos = parallelDirect ? 0 : _nativePackLength;
            if (parallelDirect)
                WriteNativeDirectPackHeader(ref buf, ref pos, curTick.Value, 1);
            WriteNativeDirectSessionHeader(ref buf, ref pos, session);

            var chunkSpan = CollectionsMarshal.AsSpan(session.Chunks);
            EnsureNativePackCapacity(ref buf, ref pos, chunkSpan.Length * 8);
            for (var ci = 0; ci < chunkSpan.Length; ci++)
            {
                var (chunk, distance) = chunkSpan[ci];
                var chunkId = chunk.NativePackIndex;
                if (chunk.NativePackGeneration != generation)
                {
                    chunkId = chunkCount++;
                    chunk.NativePackGeneration = generation;
                    chunk.NativePackIndex = chunkId;

                    var mapIdx = chunk.Map.Comp.PvsData.Index;
                    var rootIdx = chunk.Root.Comp.PvsData.Index;

                    if (chunkId >= _nativeChunkInfos.Length)
                        Array.Resize(ref _nativeChunkInfos, Math.Max(_nativeChunkInfos.Length * 2, chunkId + 1));

                    var contentsStart = _nativeChunkContentsCount;
                    var contentsSpan = CollectionsMarshal.AsSpan(chunk.Contents);
                    if (_nativeChunkContentsCount + contentsSpan.Length > _nativeChunkContents.Length)
                    {
                        var size = Math.Max(_nativeChunkContentsCount + contentsSpan.Length,
                            _nativeChunkContents.Length * 2);
                        Array.Resize(ref _nativeChunkContents, size);
                    }

                    var destination = _nativeChunkContents;
                    var write = _nativeChunkContentsCount;
                    for (var cj = 0; cj < contentsSpan.Length; cj++)
                    {
                        var idx = contentsSpan[cj].Ptr.Index;
                        if (idx >= 0)
                            destination[write++] = idx;
                    }
                    _nativeChunkContentsCount = write;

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

                BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(pos, 4), chunkId);
                BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(pos + 4, 4),
                    BitConverter.SingleToUInt32Bits(distance));
                pos += 8;
            }

            if (parallelDirect)
                info.PackLength = pos;
            else
                _nativePackLength = pos;
        }

        _nativeChunkInfoCount = chunkCount;
        EnsureNativePlanArrayCapacity(sessions.Length);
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

            return ParseNativeDirectOutput(outBuf, written, si, 1);
        }
    }

    // Pirate: bound counts by the remaining bytes before multiplying or allocating.
    // The shadow and cutover readers consume the same compact ABI 3 blocks.
    private static bool TryReadNativePlanBlock(
        ReadOnlySpan<byte> block, int slots, out int indexCount, out int stateCount)
    {
        indexCount = stateCount = 0;
        if (block.Length < 8)
            return false;

        indexCount = BinaryPrimitives.ReadInt32LittleEndian(block);
        if ((uint)indexCount > (uint)slots || indexCount > (block.Length - 8) / 4)
            return false;

        var states = block[(4 + indexCount * 4)..];
        stateCount = BinaryPrimitives.ReadInt32LittleEndian(states);
        return (uint)stateCount <= (uint)indexCount && stateCount <= (states.Length - 4) / 12;
    }

    // Pirate: compare managed readers on identical native plans. Only for the manual benchmark.
    private int _benchReader = -1;
    private bool ParseNativeDirectOutput(byte[] outBuf, long written, int first, int count) =>
        _benchReader switch
        {
            0 => ReadPlanA(outBuf, written, first, count),
            1 => ReadPlanB(outBuf, written, first, count),
            2 => ReadPlanC(outBuf, written, first, count),
            3 => ReadPlanD(outBuf, written, first, count),
            _ => throw new InvalidOperationException("Unknown PVS reader")
        };

    private unsafe bool ReadPlanA(byte[] outBuf, long written, int first, int count)
    {
        if (written < 4 || written > outBuf.Length || BinaryPrimitives.ReadInt32LittleEndian(outBuf) != count)
            return false;

        var curTick = _gameTiming.CurTick;
        var output = outBuf.AsSpan(0, (int)written);
        var metaBase = _metadataMemory.BaseAddress;
        var at = 4;
        for (var si = first; si < first + count; si++)
        {
            var session = _sessions[si];
            var slots = Math.Min(_metadataMemory.CurrentSize, session.DataMemory.CurrentSize);
            if (!TryReadNativePlanBlock(output[at..], slots, out var indexCount, out var stateCount)
                || (session.RequestedFull && stateCount != indexCount))
                return false;

            var indices = MemoryMarshal.Cast<byte, int>(output.Slice(at + 4, indexCount * 4));
            at += 8 + indexCount * 4;
            var states = MemoryMarshal.Cast<byte, NativePlanState>(output.Slice(at, stateCount * 12));
            var info = _nativeSessionPacks[si];

            // Stage only in the rented, unpublished list. Each state must appear in
            // the same order as its unique toSend index (encode_plan_direct).
            if (info.SeenStamps.Length < slots)
                Array.Resize(ref info.SeenStamps, Math.Max(slots, info.SeenStamps.Length * 2));
            var seenGen = ++info.SeenGen;
            if (seenGen == 0)
            {
                Array.Clear(info.SeenStamps);
                seenGen = 1;
                info.SeenGen = 1;
            }

            var dataBase = session.DataMemory.BaseAddress;
            var fromTick = session.FromTick;
            var requestedFull = session.RequestedFull;
            var seen = info.SeenStamps;
            var toSend = session.ToSend!;
            toSend.EnsureCapacity(indexCount);
            var stateIndex = 0;
            for (var ii = 0; ii < indices.Length; ii++)
            {
                var index = indices[ii];
                if ((uint)index >= (uint)slots)
                    return false;

                if (seen[index] == seenGen)
                    return false;
                seen[index] = seenGen;

                // Pirate: a missing entry would advance LastSeen without sending the required state.
                ref var data = ref dataBase[index];
                ref var metadata = ref metaBase[index];
                if (data.LastSeen == curTick || metadata.LifeStage >= EntityLifeStage.Terminating)
                    return false;

                uint expectedAction;
                uint expectedBase;
                if (requestedFull)
                {
                    expectedAction = 1;
                    expectedBase = 0;
                }
                else
                {
                    var entered = fromTick == GameTick.Zero
                                  || data.LastSeen == GameTick.Zero
                                  || data.LastSeen != curTick - 1
                                  || data.EntityLastAcked == GameTick.Zero
                                  || data.EntityLastAcked < fromTick
                                  || data.LastLeftView >= fromTick;
                    if (entered)
                    {
                        expectedAction = 2;
                        expectedBase = data.EntityLastAcked.Value;
                    }
                    else if (metadata.LastModifiedTick > fromTick)
                    {
                        expectedAction = 3;
                        expectedBase = fromTick.Value;
                    }
                    else
                    {
                        expectedAction = 0;
                        expectedBase = 0;
                    }
                }

                if (expectedAction != 0)
                {
                    if (stateIndex >= states.Length)
                        return false;

                    var entry = states[stateIndex++];
                    if (entry.Index != index || entry.Action != expectedAction || entry.BaseTick != expectedBase)
                        return false;
                }

                toSend.Add(new PvsIndex(index));
            }

            if (stateIndex != stateCount)
                return false;

            info.OutBuf = outBuf;
            _nativePlanStateOffsets[si] = at;
            _nativePlanStateCounts[si] = stateCount;
            at += stateCount * 12;

            var taskIds = _nativePlanTaskIds[si];
            if (taskIds.Length < stateCount)
                _nativePlanTaskIds[si] = new int[Math.Max(stateCount, taskIds.Length * 2)];
        }

        return at == output.Length;
    }

    private unsafe bool ReadPlanB(byte[] outBuf, long written, int first, int count)
    {
        if (written < 4 || written > outBuf.Length || BinaryPrimitives.ReadInt32LittleEndian(outBuf) != count)
            return false;

        var curTick = _gameTiming.CurTick;
        var output = outBuf.AsSpan(0, (int)written);
        var metaBase = _metadataMemory.BaseAddress;
        var at = 4;
        for (var si = first; si < first + count; si++)
        {
            var session = _sessions[si];
            var slots = Math.Min(_metadataMemory.CurrentSize, session.DataMemory.CurrentSize);
            if (!TryReadNativePlanBlock(output[at..], slots, out var indexCount, out var stateCount)
                || (session.RequestedFull && stateCount != indexCount))
                return false;

            var indices = MemoryMarshal.Cast<byte, int>(output.Slice(at + 4, indexCount * 4));
            at += 8 + indexCount * 4;
            var states = MemoryMarshal.Cast<byte, NativePlanState>(output.Slice(at, stateCount * 12));
            var info = _nativeSessionPacks[si];

            // Pirate: one bit per slot. A failed plan can leave any subset of bits set.
            var seen = info.SeenBits;
            if (indexCount != 0)
            {
                var words = (int)(((uint)slots + 63) >> 6);
                if (seen.Length < words)
                    info.SeenBits = seen = new ulong[words];
                else
                    Array.Clear(seen, 0, words);
            }

            // Stage only in the rented, unpublished list. Each state must appear in
            // the same order as its unique toSend index (encode_plan_direct).
            var dataBase = session.DataMemory.BaseAddress;
            var fromTick = session.FromTick;
            var requestedFull = session.RequestedFull;
            var toSend = session.ToSend!;
            toSend.EnsureCapacity(indexCount);
            var stateIndex = 0;
            for (var ii = 0; ii < indices.Length; ii++)
            {
                var index = indices[ii];
                if ((uint)index >= (uint)slots)
                    return false;

                ref var word = ref seen[index >> 6];
                var bit = 1UL << (index & 63);
                if ((word & bit) != 0)
                    return false;
                word |= bit;

                // Pirate: a missing entry would advance LastSeen without sending the required state.
                ref var data = ref dataBase[index];
                ref var metadata = ref metaBase[index];
                if (data.LastSeen == curTick || metadata.LifeStage >= EntityLifeStage.Terminating)
                    return false;

                uint expectedAction;
                uint expectedBase;
                if (requestedFull)
                {
                    expectedAction = 1;
                    expectedBase = 0;
                }
                else
                {
                    var entered = fromTick == GameTick.Zero
                                  || data.LastSeen == GameTick.Zero
                                  || data.LastSeen != curTick - 1
                                  || data.EntityLastAcked == GameTick.Zero
                                  || data.EntityLastAcked < fromTick
                                  || data.LastLeftView >= fromTick;
                    if (entered)
                    {
                        expectedAction = 2;
                        expectedBase = data.EntityLastAcked.Value;
                    }
                    else if (metadata.LastModifiedTick > fromTick)
                    {
                        expectedAction = 3;
                        expectedBase = fromTick.Value;
                    }
                    else
                    {
                        expectedAction = 0;
                        expectedBase = 0;
                    }
                }

                if (expectedAction != 0)
                {
                    if (stateIndex >= states.Length)
                        return false;

                    var entry = states[stateIndex++];
                    if (entry.Index != index || entry.Action != expectedAction || entry.BaseTick != expectedBase)
                        return false;
                }

                toSend.Add(new PvsIndex(index));
            }

            if (stateIndex != stateCount)
                return false;

            info.OutBuf = outBuf;
            _nativePlanStateOffsets[si] = at;
            _nativePlanStateCounts[si] = stateCount;
            at += stateCount * 12;

            var taskIds = _nativePlanTaskIds[si];
            if (taskIds.Length < stateCount)
                _nativePlanTaskIds[si] = new int[Math.Max(stateCount, taskIds.Length * 2)];
        }

        return at == output.Length;
    }

    private unsafe bool ReadPlanC(byte[] outBuf, long written, int first, int count)
    {
        if (Unsafe.SizeOf<PvsIndex>() != sizeof(int) || written < 4 || written > outBuf.Length
            || BinaryPrimitives.ReadInt32LittleEndian(outBuf) != count)
            return false;

        var curTick = _gameTiming.CurTick;
        var output = outBuf.AsSpan(0, (int)written);
        var metaBase = _metadataMemory.BaseAddress;
        var at = 4;
        for (var si = first; si < first + count; si++)
        {
            var session = _sessions[si];
            var slots = Math.Min(_metadataMemory.CurrentSize, session.DataMemory.CurrentSize);
            if (!TryReadNativePlanBlock(output[at..], slots, out var indexCount, out var stateCount)
                || (session.RequestedFull && stateCount != indexCount))
                return false;

            var indices = MemoryMarshal.Cast<byte, int>(output.Slice(at + 4, indexCount * 4));
            at += 8 + indexCount * 4;
            var states = MemoryMarshal.Cast<byte, NativePlanState>(output.Slice(at, stateCount * 12));
            var info = _nativeSessionPacks[si];

            // Pirate: one bit per slot. A failed plan can leave any subset of bits set.
            var seen = info.SeenBits;
            if (indexCount != 0)
            {
                var words = (int)(((uint)slots + 63) >> 6);
                if (seen.Length < words)
                    info.SeenBits = seen = new ulong[words];
                else
                    Array.Clear(seen, 0, words);
            }

            // Each state must appear in the same order as its unique toSend index.
            var dataBase = session.DataMemory.BaseAddress;
            var fromTick = session.FromTick;
            var requestedFull = session.RequestedFull;
            var stateIndex = 0;
            for (var ii = 0; ii < indices.Length; ii++)
            {
                var index = indices[ii];
                if ((uint)index >= (uint)slots)
                    return false;

                ref var word = ref seen[index >> 6];
                var bit = 1UL << (index & 63);
                if ((word & bit) != 0)
                    return false;
                word |= bit;

                // Pirate: a missing entry would advance LastSeen without sending the required state.
                ref var data = ref dataBase[index];
                ref var metadata = ref metaBase[index];
                if (data.LastSeen == curTick || metadata.LifeStage >= EntityLifeStage.Terminating)
                    return false;

                uint expectedAction;
                uint expectedBase;
                if (requestedFull)
                {
                    expectedAction = 1;
                    expectedBase = 0;
                }
                else
                {
                    var entered = fromTick == GameTick.Zero
                                  || data.LastSeen == GameTick.Zero
                                  || data.LastSeen != curTick - 1
                                  || data.EntityLastAcked == GameTick.Zero
                                  || data.EntityLastAcked < fromTick
                                  || data.LastLeftView >= fromTick;
                    if (entered)
                    {
                        expectedAction = 2;
                        expectedBase = data.EntityLastAcked.Value;
                    }
                    else if (metadata.LastModifiedTick > fromTick)
                    {
                        expectedAction = 3;
                        expectedBase = fromTick.Value;
                    }
                    else
                    {
                        expectedAction = 0;
                        expectedBase = 0;
                    }
                }

                if (expectedAction != 0)
                {
                    if (stateIndex >= states.Length)
                        return false;

                    var entry = states[stateIndex++];
                    if (entry.Index != index || entry.Action != expectedAction || entry.BaseTick != expectedBase)
                        return false;
                }
            }

            if (stateIndex != stateCount)
                return false;

            // Pirate: PvsIndex wraps one int. Copy only fully validated indices into the rented list.
            session.ToSend!.AddRange(MemoryMarshal.Cast<int, PvsIndex>(indices));
            info.OutBuf = outBuf;
            _nativePlanStateOffsets[si] = at;
            _nativePlanStateCounts[si] = stateCount;
            at += stateCount * 12;

            var taskIds = _nativePlanTaskIds[si];
            if (taskIds.Length < stateCount)
                _nativePlanTaskIds[si] = new int[Math.Max(stateCount, taskIds.Length * 2)];
        }

        return at == output.Length;
    }

    private unsafe bool ReadPlanD(byte[] outBuf, long written, int first, int count)
    {
        if (Unsafe.SizeOf<PvsIndex>() != sizeof(int) || written < 4 || written > outBuf.Length
            || BinaryPrimitives.ReadInt32LittleEndian(outBuf) != count)
            return false;

        var curTick = _gameTiming.CurTick;
        var output = outBuf.AsSpan(0, (int)written);
        var metaBase = _metadataMemory.BaseAddress;
        var at = 4;
        for (var si = first; si < first + count; si++)
        {
            var session = _sessions[si];
            var slots = Math.Min(_metadataMemory.CurrentSize, session.DataMemory.CurrentSize);
            if (!TryReadNativePlanBlock(output[at..], slots, out var indexCount, out var stateCount)
                || (session.RequestedFull && stateCount != indexCount))
                return false;

            var indices = MemoryMarshal.Cast<byte, int>(output.Slice(at + 4, indexCount * 4));
            at += 8 + indexCount * 4;
            var states = MemoryMarshal.Cast<byte, NativePlanState>(output.Slice(at, stateCount * 12));
            var info = _nativeSessionPacks[si];

            // Stage only in the rented, unpublished list. Each state must appear in
            // the same order as its unique toSend index (encode_plan_direct).
            if (info.SeenStamps.Length < slots)
                Array.Resize(ref info.SeenStamps, Math.Max(slots, info.SeenStamps.Length * 2));
            var seenGen = ++info.SeenGen;
            if (seenGen == 0)
            {
                Array.Clear(info.SeenStamps);
                seenGen = 1;
                info.SeenGen = 1;
            }

            var dataBase = session.DataMemory.BaseAddress;
            var fromTick = session.FromTick;
            var requestedFull = session.RequestedFull;
            var seen = info.SeenStamps;
            var stateIndex = 0;
            for (var ii = 0; ii < indices.Length; ii++)
            {
                var index = indices[ii];
                if ((uint)index >= (uint)slots)
                    return false;

                if (seen[index] == seenGen)
                    return false;
                seen[index] = seenGen;

                // Pirate: a missing entry would advance LastSeen without sending the required state.
                ref var data = ref dataBase[index];
                ref var metadata = ref metaBase[index];
                if (data.LastSeen == curTick || metadata.LifeStage >= EntityLifeStage.Terminating)
                    return false;

                uint expectedAction;
                uint expectedBase;
                if (requestedFull)
                {
                    expectedAction = 1;
                    expectedBase = 0;
                }
                else
                {
                    var entered = fromTick == GameTick.Zero
                                  || data.LastSeen == GameTick.Zero
                                  || data.LastSeen != curTick - 1
                                  || data.EntityLastAcked == GameTick.Zero
                                  || data.EntityLastAcked < fromTick
                                  || data.LastLeftView >= fromTick;
                    if (entered)
                    {
                        expectedAction = 2;
                        expectedBase = data.EntityLastAcked.Value;
                    }
                    else if (metadata.LastModifiedTick > fromTick)
                    {
                        expectedAction = 3;
                        expectedBase = fromTick.Value;
                    }
                    else
                    {
                        expectedAction = 0;
                        expectedBase = 0;
                    }
                }

                if (expectedAction != 0)
                {
                    if (stateIndex >= states.Length)
                        return false;

                    var entry = states[stateIndex++];
                    if (entry.Index != index || entry.Action != expectedAction || entry.BaseTick != expectedBase)
                        return false;
                }
            }

            if (stateIndex != stateCount)
                return false;

            // Pirate: PvsIndex wraps one int. Copy only fully validated indices into the rented list.
            session.ToSend!.AddRange(MemoryMarshal.Cast<int, PvsIndex>(indices));
            info.OutBuf = outBuf;
            _nativePlanStateOffsets[si] = at;
            _nativePlanStateCounts[si] = stateCount;
            at += stateCount * 12;

            var taskIds = _nativePlanTaskIds[si];
            if (taskIds.Length < stateCount)
                _nativePlanTaskIds[si] = new int[Math.Max(stateCount, taskIds.Length * 2)];
        }

        return at == output.Length;
    }

    private void ResetNativeTaskKeyMap()
    {
        _nativeTaskKeyCount = 0;
        if (_nativeTaskKeyStamps.Length == 0)
        {
            _nativeTaskKeyKeys = new ulong[1024];
            _nativeTaskKeyValues = new int[1024];
            _nativeTaskKeyStamps = new int[1024];
            _nativeTaskKeyGen = 1;
            return;
        }

        _nativeTaskKeyGen++;
        if (_nativeTaskKeyGen == 0)
        {
            Array.Clear(_nativeTaskKeyStamps);
            _nativeTaskKeyGen = 1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetNativeTaskKey(ulong key, out int value)
    {
        var stamps = _nativeTaskKeyStamps;
        var gen = _nativeTaskKeyGen;
        var mask = stamps.Length - 1;
        var slot = (int)((key * 11400714819323198485UL) >> 32) & mask;
        while (stamps[slot] == gen)
        {
            if (_nativeTaskKeyKeys[slot] == key)
            {
                value = _nativeTaskKeyValues[slot];
                return true;
            }
            slot = (slot + 1) & mask;
        }

        value = 0;
        return false;
    }

    private void GrowNativeTaskKeyMap()
    {
        var oldKeys = _nativeTaskKeyKeys;
        var oldValues = _nativeTaskKeyValues;
        var oldStamps = _nativeTaskKeyStamps;
        var oldGen = _nativeTaskKeyGen;
        var newSize = Math.Max(1024, oldStamps.Length * 2);
        var keys = new ulong[newSize];
        var values = new int[newSize];
        var stamps = new int[newSize];
        var mask = newSize - 1;
        for (var i = 0; i < oldStamps.Length; i++)
        {
            if (oldStamps[i] != oldGen)
                continue;

            var key = oldKeys[i];
            var slot = (int)((key * 11400714819323198485UL) >> 32) & mask;
            while (stamps[slot] != 0)
                slot = (slot + 1) & mask;
            stamps[slot] = 1;
            keys[slot] = key;
            values[slot] = oldValues[i];
        }

        _nativeTaskKeyKeys = keys;
        _nativeTaskKeyValues = values;
        _nativeTaskKeyStamps = stamps;
        _nativeTaskKeyGen = 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void AddNativeTaskKey(ulong key, int value)
    {
        if ((_nativeTaskKeyCount + 1) * 2 >= _nativeTaskKeyStamps.Length)
            GrowNativeTaskKeyMap();

        var stamps = _nativeTaskKeyStamps;
        var gen = _nativeTaskKeyGen;
        var mask = stamps.Length - 1;
        var slot = (int)((key * 11400714819323198485UL) >> 32) & mask;
        while (stamps[slot] == gen)
            slot = (slot + 1) & mask;
        stamps[slot] = gen;
        _nativeTaskKeyKeys[slot] = key;
        _nativeTaskKeyValues[slot] = value;
        _nativeTaskKeyCount++;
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

            return ParseNativeDirectOutput(outBuf, written, 0, sessions.Length);
        }
    }

    private void PrepareNativeSession(PvsSession session)
    {
        session.NativeExpand = null;
        UpdateSession(session);
        session.NativeExpand = RaiseExpandPvsEvent(session);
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

    private NativeWireWorker AcquireNativeWireWorker()
    {
        lock (_nativeWireWorkersLock)
        {
            if (_nativeWireWorkerPool.TryPop(out var worker))
                return worker;

            worker = new NativeWireWorker(_nativeWireWorkersAll.Count);
            _nativeWireWorkersAll.Add(worker);
            return worker;
        }
    }

    private void ReleaseNativeWireWorker(NativeWireWorker worker)
    {
        lock (_nativeWireWorkersLock)
            _nativeWireWorkerPool.Push(worker);
    }

    private Serializer? GetNativeRawSerializer()
    {
        if (_nativeRawSerializerResolved)
            return _nativeRawSerializer;

        _nativeRawSerializerResolved = true;
        for (var t = _serializer.GetType(); t != null; t = t.BaseType)
        {
            var field = t.GetField("_serializer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field?.GetValue(_serializer) is Serializer raw)
            {
                _nativeRawSerializer = raw;
                break;
            }
        }

        if (_nativeRawSerializer == null)
            Log.Warning("Could not resolve NetSerializer.Serializer for lock-free native wire serialization; falling back to IRobustSerializer.Serialize.");

        return _nativeRawSerializer;
    }

    private void BuildNativeStateTaskWithWire(int ti, NativeWireWorker worker)
    {
        var task = _nativeTasks[ti];
        var state = task.Action == 1
            ? GetFullEntityState(task.Session, task.Uid, task.Meta)
            : GetEntityState(task.Session, task.Uid, new GameTick(task.BaseTick), task.Meta);

        if (task.Action == 3 && state.Empty)
        {
            ReturnEntityState(state);
            _nativeTaskResults[ti] = null;
            _nativeTaskFragRefs[ti] = default;
            return;
        }

        _nativeTaskResults[ti] = state;
        var stream = worker.Stream;
        var start = (int)stream.Length;
        stream.Position = start;
        if (_nativeRawSerializer != null)
            _nativeRawSerializer.Serialize(stream, state);
        else
            _serializer.Serialize(stream, state);
        var len = (int)stream.Length - start;
        _nativeTaskFragRefs[ti] = new NativeFragRef(worker.BufIndex, start, len);
    }

    private static int WriteNativeVarint32(ref byte[] buf, int pos, uint value)
    {
        EnsureNativePackCapacity(ref buf, ref pos, 5);
        while (value >= 128u)
        {
            buf[pos++] = (byte)((value & 127u) | 128u);
            value >>= 7;
        }
        buf[pos++] = (byte)value;
        return pos;
    }

    private static void WriteStreamVarint32(Stream stream, uint value)
    {
        while (value >= 128u)
        {
            stream.WriteByte((byte)((value & 127u) | 128u));
            value >>= 7;
        }
        stream.WriteByte((byte)value);
    }

    private void EncodeNativeDeletionsWire()
    {
        var count = _deletedEntities.Count;
        if (count == 0)
        {
            _nativeDeletionsWireBuf[0] = 1;
            _nativeDeletionsWireLen = 1;
            return;
        }

        var buf = _nativeDeletionsWireBuf;
        var pos = WriteNativeVarint32(ref buf, 0, (uint)count + 1u);
        for (var i = 0; i < count; i++)
        {
            var id = _deletedEntities[i].Id;
            var zz = (uint)((id << 1) ^ (id >> 31));
            pos = WriteNativeVarint32(ref buf, pos, zz);
        }
        _nativeDeletionsWireBuf = buf;
        _nativeDeletionsWireLen = pos;
    }

    private void EncodeSessionPlayerStatesWire(
        PvsSession session,
        NativeSessionPack info,
        out byte[] buf,
        out int len)
    {
        var count = session.PlayerStates.Count;
        if (count == 0)
        {
            buf = EmptyNetListWire;
            len = 1;
            return;
        }

        var stream = info.PlayerStatesStream;
        stream.Position = 0;
        stream.SetLength(0);
        WriteStreamVarint32(stream, (uint)count + 1u);
        var raw = _nativeRawSerializer;
        if (raw != null)
        {
            for (var i = 0; i < count; i++)
                raw.Serialize(stream, session.PlayerStates[i]);
        }
        else
        {
            for (var i = 0; i < count; i++)
                _serializer.Serialize(stream, session.PlayerStates[i]);
        }

        buf = stream.GetBuffer();
        len = (int)stream.Length;
    }

    // Pirate: Blood already validates the fragments and measures their total before writing.
    // Only walk the list here when the per-session buffer needs to grow.
    private byte[] GrowNativeWireBuffer(int si, int playerLen)
    {
        var info = _nativeSessionPacks[si];
        var taskIds = _nativePlanTaskIds[si];
        var stateCount = _nativePlanStateCounts[si];
        var estimate = (long)_nativeDeletionsWireLen + playerLen + 64;
        for (var ei = 0; ei < stateCount; ei++)
        {
            var id = taskIds[ei];
            if ((uint)id < (uint)_nativeTaskCount)
                estimate += _nativeTaskFragRefs[id].Length;
        }

        var previous = info.WireOutBuf.Length;
        var minimum = previous + Math.Max(1024, previous / 4);
        var size = (int) Math.Min(NativeMaxWireBytes, Math.Max(minimum, estimate));
        return info.WireOutBuf = new byte[size];
    }

    private unsafe bool TryAssembleNativeWire(PvsSession session, int si)
    {
        if (_nativeAssembleDirect == null)
            return false;

        var info = _nativeSessionPacks[si];
        var stateCount = _nativePlanStateCounts[si];
        var taskIds = _nativePlanTaskIds[si];

        EncodeSessionPlayerStatesWire(session, info, out var playerBuf, out var playerLen);

        var outBuf = info.WireOutBuf;
        if (outBuf.Length == 0)
            outBuf = GrowNativeWireBuffer(si, playerLen);

        var fromTick = session.FromTick.Value;
        var toTick = _gameTiming.CurTick.Value;
        var lastInput = Math.Max(session.LastInput, session.LastMessage);

        while (true)
        {
            long written;
            fixed (byte* playerPtr = playerBuf)
            fixed (int* idsPtr = taskIds)
            fixed (byte* outPtr = outBuf)
            {
                written = _nativeAssembleDirect(
                    fromTick,
                    toTick,
                    lastInput,
                    0,
                    (byte*)_nativeDeletionsPtr,
                    (nuint)_nativeDeletionsWireLen,
                    _nativeFragSlicesPtr,
                    _nativeFragSlicesCount,
                    stateCount > 0 ? (ulong)idsPtr : 0UL,
                    (uint)stateCount,
                    playerPtr,
                    (nuint)playerLen,
                    outPtr,
                    (nuint)outBuf.Length);
            }

            if (written == -2)
            {
                if (outBuf.Length >= NativeMaxWireBytes)
                {
                    Log.Error($"Native PVS wire assembler output buffer exceeded max size (session {si}, {outBuf.Length} bytes).");
                    return false;
                }

                outBuf = GrowNativeWireBuffer(si, playerLen);
                continue;
            }

            if (written <= 0 || written > outBuf.Length)
            {
                Log.Error($"Native PVS wire assembler failed with code {written} (session {si}).");
                return false;
            }

            // Pirate: ProcessDisconnections waits for the previous send before reusing this slot.
            // MsgState reads only Length bytes via GetBuffer(), including for uncompressed updates.
            session.StateStream = new MemoryStream(outBuf, 0, (int) written, writable: false, publiclyVisible: true);
            Interlocked.Increment(ref _nativeWireAssembledSessions);
            return true;
        }
    }

    private void PopulateSessionStates(PvsSession session, int si)
    {
        session.States.Clear();
        var count = _nativePlanStateCounts[si];
        if (count <= 0)
            return;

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

    private void FinalizeNativeSession(int si)
    {
        var session = _sessions[si];
        _playerManager.GetPlayerStates(session.FromTick, session.PlayerStates);

        session.ForceSendReliably = session.RequestedFull
            || _gameTiming.CurTick > session.LastReceivedAck + (uint) ForceAckThreshold;

        InterlockedHelper.Min(ref _oldestAck, session.FromTick.Value);

        GameState? gameState = null;
        if (GameStateTestHook != null || !_nativeUseWireThisTick)
        {
            PopulateSessionStates(session, si);
            gameState = new GameState(
                session.FromTick,
                _gameTiming.CurTick,
                Math.Max(session.LastInput, session.LastMessage),
                session.States,
                session.PlayerStates,
                _deletedEntities);
            GameStateTestHook?.Invoke(session.Session, gameState);
        }

        // PVS benchmarks use dummy sessions unless ForceSerializeForBenchmarks is set.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        var sessionNeedsWire = ForceSerializeForBenchmarks || session.Session.Channel is not DummyChannel;
        if (sessionNeedsWire)
        {
            if (_nativeUseWireThisTick && TryAssembleNativeWire(session, si))
            {
                if (WireBytesTestHook != null && session.StateStream != null)
                    WireBytesTestHook(session.Session, session.StateStream.AsSpan().ToArray());
                return;
            }

            if (_nativeUseWireThisTick)
                Interlocked.Increment(ref _nativeWireFallbacks);

            if (gameState == null)
            {
                PopulateSessionStates(session, si);
                gameState = new GameState(
                    session.FromTick,
                    _gameTiming.CurTick,
                    Math.Max(session.LastInput, session.LastMessage),
                    session.States,
                    session.PlayerStates,
                    _deletedEntities);
            }

            session.StateStream = RobustMemoryManager.GetMemoryStream();
            _serializer.SerializeDirect(session.StateStream, gameState);
            if (WireBytesTestHook != null)
                WireBytesTestHook(session.Session, session.StateStream.AsSpan().ToArray());
        }
    }

    private void ClearNativeReferences()
    {
        // Task collection can fail before the results array is grown.
        for (var i = 0; i < Math.Min(_nativeTaskCount, _nativeTaskResults.Length); i++)
        {
            if (_nativeTaskResults[i] is { } state)
                ReturnEntityState(state);
            _nativeTaskResults[i] = null;
        }

        Array.Clear(_nativeTasks, 0, _nativeTaskCount);

        _nativeTaskCount = 0;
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

            // Keep ChunkSet and NativeExpand for the C# retry. The task array owns shared EntityStates.
            session.StateStream?.Dispose();
            session.StateStream = null;
            session.States.Clear();
            session.PlayerStates.Clear();
            session.Chunks.Clear();
            session.NativeShadowActive = false;
            session.NativeDataSnapshot?.Clear();
        }
    }

    private bool SerializeStatesNative()
    {
        _oldestAck = GameTick.MaxValue.Value;

        var sessions = _sessions;
        var opts = _nativeParallelOptions;
        // Pirate: automatic thread limits can report thousands of free workers. Bound Parallel.For partitions.
        opts.MaxDegreeOfParallelism = Math.Clamp(_parallelMgr.ParallelProcessCount, 1, Environment.ProcessorCount);
        var parallelSessions = opts.MaxDegreeOfParallelism > 1 && sessions.Length >= 4;
        var committing = false;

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

            PrepareNativeDirectPacks(sessions, parallelSessions);
            if (!NativePlanStatesDirect(sessions, parallelSessions, opts))
            {
                Log.Warning("Native PVS cutover planning failed; falling back to C# baseline for this tick.");
                _nativeCutoverFallbacks++;
                return false;
            }

            // Phase 2: build the unique states before publishing any visibility changes.
            _nativeTaskCount = 0;
            ResetNativeTaskKeyMap();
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
                    var entry = entries[ei];
                    stateEntries++;

                    var key = ((ulong)entry.BaseTick << 32) | ((ulong)(uint)entry.Action << 30) | (uint)entry.Index;
                    if (TryGetNativeTaskKey(key, out var existing))
                    {
                        taskIds[ei] = existing;
                        sharedHits++;
                        continue;
                    }

                    if (!TryGetNativeIndexEntity(entry.Index, out var uid, out var meta))
                        throw new InvalidOperationException($"Missing PVS entity at index {entry.Index}.");

                    var canShare = CanShareNativeEntityState(uid, meta);

                    var taskId = _nativeTaskCount;
                    if (taskId == _nativeTasks.Length)
                        Array.Resize(ref _nativeTasks, _nativeTasks.Length * 2);
                    _nativeTasks[taskId] = new NativeBuildTask(session.Session, uid, meta, entry.Action, entry.BaseTick);
                    _nativeTaskCount = taskId + 1;
                    taskIds[ei] = taskId;
                    if (canShare)
                    {
                        AddNativeTaskKey(key, taskId);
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

            var anyNeedsWire = ForceSerializeForBenchmarks;
            if (!anyNeedsWire)
            {
                for (var si = 0; si < sessions.Length; si++)
                {
                    // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
                    if (sessions[si].Session.Channel is not DummyChannel)
                    {
                        anyNeedsWire = true;
                        break;
                    }
                }
            }

            bool useNativeWire;
            unsafe
            {
                useNativeWire = anyNeedsWire
                    && _nativeAssembleDirect != null
                    && _configManager.GetCVar(PvsNativeCVars.NetPvsNativeWire);
            }

            var parallelTasks = opts.MaxDegreeOfParallelism > 1 && taskCount >= 32;
            if (useNativeWire)
            {
                GetNativeRawSerializer();
                EncodeNativeDeletionsWire();
                if (_nativeTaskFragRefs.Length < taskCount)
                {
                    var size = Math.Max(taskCount, _nativeTaskFragRefs.Length * 2);
                    _nativeTaskFragRefs = new NativeFragRef[size];
                }
                if (_nativeFragSlices.Length < taskCount)
                {
                    var size = Math.Max(taskCount, _nativeFragSlices.Length * 2);
                    _nativeFragSlices = new NativeFragSlice[size];
                }

                _nativeWireWorkerPool.Clear();
                for (var wi = _nativeWireWorkersAll.Count - 1; wi >= 0; wi--)
                {
                    var worker = _nativeWireWorkersAll[wi];
                    worker.Stream.Position = 0;
                    worker.Stream.SetLength(0);
                    _nativeWireWorkerPool.Push(worker);
                }

                if (parallelTasks)
                {
                    Parallel.For<NativeWireWorker>(
                        0,
                        taskCount,
                        opts,
                        AcquireNativeWireWorker,
                        (ti, _, worker) =>
                        {
                            BuildNativeStateTaskWithWire(ti, worker);
                            return worker;
                        },
                        ReleaseNativeWireWorker);
                }
                else
                {
                    var worker = AcquireNativeWireWorker();
                    try
                    {
                        for (var ti = 0; ti < taskCount; ti++)
                            BuildNativeStateTaskWithWire(ti, worker);
                    }
                    finally
                    {
                        ReleaseNativeWireWorker(worker);
                    }
                }
            }
            else if (parallelTasks)
            {
                Parallel.For(0, taskCount, opts, BuildNativeStateTask);
            }
            else
            {
                for (var ti = 0; ti < taskCount; ti++)
                    BuildNativeStateTask(ti);
            }

            // Phase 3: assign states / assemble wire streams and finalize GameStates.
            _nativeUseWireThisTick = useNativeWire;
            try
            {
                if (useNativeWire)
                {
                    var workerCount = _nativeWireWorkersAll.Count;
                    if (_nativeWireWorkerPtrs.Length < workerCount)
                        Array.Resize(ref _nativeWireWorkerPtrs, workerCount);
                    for (var wi = 0; wi < workerCount; wi++)
                    {
                        var worker = _nativeWireWorkersAll[wi];
                        if (worker.Stream.Length <= 0)
                        {
                            _nativeWireWorkerPtrs[wi] = 0;
                            continue;
                        }
                        _nativeWireWorkerPtrs[wi] = worker.GetPinnedBufferPtr();
                    }

                    for (var ti = 0; ti < taskCount; ti++)
                    {
                        var r = _nativeTaskFragRefs[ti];
                        if (r.Length > 0)
                        {
                            _nativeFragSlices[ti] = new NativeFragSlice
                            {
                                Ptr = _nativeWireWorkerPtrs[r.BufIndex] + (ulong)r.Offset,
                                Length = (uint)r.Length,
                                Pad = 0,
                            };
                        }
                        else
                        {
                            _nativeFragSlices[ti] = default;
                        }
                    }

                    // Keep the pin handles alive across ticks; only re-pin when a
                    // buffer is (re)allocated. This removes per-tick GCHandle churn.
                    if (!ReferenceEquals(_nativeFragSlicesPinnedBuffer, _nativeFragSlices)
                        || !_nativeFragSlicesPin.IsAllocated)
                    {
                        if (_nativeFragSlicesPin.IsAllocated)
                            _nativeFragSlicesPin.Free();
                        _nativeFragSlicesPinnedBuffer = _nativeFragSlices;
                        _nativeFragSlicesPin = GCHandle.Alloc(_nativeFragSlices, GCHandleType.Pinned);
                    }
                    _nativeFragSlicesPtr = taskCount > 0 ? (ulong)_nativeFragSlicesPin.AddrOfPinnedObject() : 0UL;
                    _nativeFragSlicesCount = (uint)taskCount;

                    if (!ReferenceEquals(_nativeDeletionsPinnedBuffer, _nativeDeletionsWireBuf)
                        || !_nativeDeletionsPin.IsAllocated)
                    {
                        if (_nativeDeletionsPin.IsAllocated)
                            _nativeDeletionsPin.Free();
                        _nativeDeletionsPinnedBuffer = _nativeDeletionsWireBuf;
                        _nativeDeletionsPin = GCHandle.Alloc(_nativeDeletionsWireBuf, GCHandleType.Pinned);
                    }
                    _nativeDeletionsPtr = (ulong)_nativeDeletionsPin.AddrOfPinnedObject();
                }

                if (parallelSessions)
                {
                    Parallel.For(0, sessions.Length, opts, FinalizeNativeSession);
                }
                else
                {
                    for (var si = 0; si < sessions.Length; si++)
                        FinalizeNativeSession(si);
                }
            }
            finally
            {
                _nativeUseWireThisTick = false;
                _nativeDeletionsPtr = 0;
                _nativeFragSlicesPtr = 0;
                _nativeFragSlicesCount = 0;
            }

            // Phase 4: all fallible planning, callbacks and serialization succeeded.
            // Until here LastSeen and PreviouslySent still describe the previous tick.
            committing = true;
            var curTick = _gameTiming.CurTick;
            foreach (var session in sessions)
            {
                foreach (var index in CollectionsMarshal.AsSpan(session.ToSend))
                    session.DataMemory.GetRef(index.Index).LastSeen = curTick;
                StoreSendHistory(session);
                session.ClearState();
            }

            _nativeCutoverTicks++;
            return true;
        }
        catch (Exception e) when (!committing)
        {
            Log.Log(LogLevel.Error, e, "Native PVS serialization failed. Retrying this tick with the C# planner.");
            _nativeCutoverFallbacks++;
            return false;
        }
        finally
        {
            if (!committing)
                AbortNativeCutoverSessions(sessions);
            ClearNativeReferences();
        }
    }
}
