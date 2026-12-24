using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Robust.Shared;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Serialization;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

// Experimental native (Blood) PVS integration.
// Shadow mode (1) builds a planner input pack and compares pvs_core_plan_pack with the real
// C# PVS result; cutover mode (2) calls pvs_core_plan_direct with direct pointers to C# memory.
internal sealed partial class PvsSystem
{
    private bool _nativeInitAttempted;
    private bool _nativeAvailable;
    private nint _nativeLib;
    private unsafe delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, long> _nativePlanPack;
    private unsafe delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, long> _nativeAssemblePack;
    private unsafe delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, long> _nativePlanStates;
    private unsafe delegate* unmanaged[Cdecl]<
        ulong, uint, ulong,
        ulong, uint, ulong, uint,
        byte*, nuint, byte*, nuint, long> _nativePlanDirect;
    private readonly object _nativeInitLock = new();
    private long _nativeShadowChecks;
    private long _nativeShadowMismatches;
    private bool _nativeShadowSuccessLogged;
    private long _nativeWireShadowChecks;
    private long _nativeWireShadowMismatches;
    private bool _nativeWireShadowSuccessLogged;

    private unsafe bool EnsureNativeLoaded()
    {
        if (_nativeInitAttempted)
            return _nativeAvailable;

        lock (_nativeInitLock)
        {
            if (_nativeInitAttempted)
                return _nativeAvailable;

            _nativeInitAttempted = true;
            var path = _configManager.GetCVar(PvsNativeCVars.NetPvsNativeLib);
            if (string.IsNullOrWhiteSpace(path))
                path = Environment.GetEnvironmentVariable("PVS_CORE_LIB") ?? string.Empty;

            if (string.IsNullOrWhiteSpace(path))
            {
                Log.Warning("net.pvs_native is enabled, but no native library path is configured (net.pvs_native_lib / PVS_CORE_LIB).");
                return false;
            }

            if (!NativeLibrary.TryLoad(path, out var handle))
            {
                Log.Error($"Failed to load native PVS library from '{path}'.");
                return false;
            }

            if (!NativeLibrary.TryGetExport(handle, "pvs_core_abi_version", out var versionPtr) ||
                !NativeLibrary.TryGetExport(handle, "pvs_core_plan_pack", out var planPtr) ||
                !NativeLibrary.TryGetExport(handle, "pvs_core_assemble_pack", out var assemblePtr) ||
                !NativeLibrary.TryGetExport(handle, "pvs_core_plan_states", out var planStatesPtr) ||
                !NativeLibrary.TryGetExport(handle, "pvs_core_plan_direct", out var planDirectPtr))
            {
                Log.Error($"Native PVS library '{path}' is missing required exports.");
                NativeLibrary.Free(handle);
                return false;
            }

            var versionFn = (delegate* unmanaged[Cdecl]<uint>)versionPtr;
            var version = versionFn();
            if (version != 2)
            {
                Log.Error($"Native PVS library '{path}' has unsupported ABI version {version} (expected 2).");
                NativeLibrary.Free(handle);
                return false;
            }

            _nativeLib = handle;
            _nativePlanPack = (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, long>)planPtr;
            _nativeAssemblePack = (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, long>)assemblePtr;
            _nativePlanStates = (delegate* unmanaged[Cdecl]<byte*, nuint, byte*, nuint, long>)planStatesPtr;
            _nativePlanDirect = (delegate* unmanaged[Cdecl]<
                ulong, uint, ulong,
                ulong, uint, ulong, uint,
                byte*, nuint, byte*, nuint, long>)planDirectPtr;
            _nativeAvailable = true;
            Log.Info($"Loaded native PVS library '{path}' (ABI {version}).");
            return true;
        }
    }

    private sealed class NativeExpandGroup
    {
        public List<int> Chain = new();
        public List<(int Index, int Depth)> Nodes = new();
    }

    private PvsData[] SnapshotNativePvsData(PvsSession session)
    {
        var size = session.DataMemory.CurrentSize;
        var snapshot = new PvsData[size];
        for (var i = 0; i < size; i++)
            snapshot[i] = session.DataMemory.GetRef(i);
        return snapshot;
    }

    /// <summary>
    /// Resolves RecursivelyAddOverride(uid, addChildren: false, mask) up to its static checks.
    /// AddEntity budget/life-stage failures are handled at runtime by the native planner.
    /// </summary>
    private List<int> CollectNativeChain(
        EntityUid uid,
        int mask,
        ISet<int>? indexSet,
        out TransformComponent? reachedXform)
    {
        reachedXform = null;
        var path = new List<(EntityUid Uid, TransformComponent Xform)>();
        var cur = uid;
        while (cur.IsValid())
        {
            if (!_xformQuery.TryGetComponent(cur, out var xform))
                return new List<int>();

            path.Add((cur, xform));
            cur = xform.ParentUid;
        }

        path.Reverse();
        var chain = new List<int>(path.Count);
        foreach (var (u, xform) in path)
        {
            if (!_metaQuery.TryGetComponent(u, out var meta))
                break;
            if ((mask & meta.VisibilityMask) != meta.VisibilityMask)
                break;

            var idx = meta.PvsData.Index;
            if (idx < 0)
                break;

            chain.Add(idx);
            indexSet?.Add(idx);
            if (u == uid)
                reachedXform = xform;
        }

        return chain;
    }

    /// <summary>
    /// Pre-resolves RecursivelyAddChildren into a DFS pre-order (index, depth) stream.
    /// Runtime budget cuts are replayed by the native planner.
    /// </summary>
    private void CollectNativeChildTree(
        TransformComponent xform,
        int mask,
        List<(int Index, int Depth)> nodes,
        ISet<int>? indexSet,
        int depth)
    {
        foreach (var child in xform._children)
        {
            if (!_xformQuery.TryGetComponent(child, out var childXform))
                continue;
            if (!_metaQuery.TryGetComponent(child, out var meta))
                continue;
            if ((mask & meta.VisibilityMask) != meta.VisibilityMask)
                continue;

            var idx = meta.PvsData.Index;
            if (idx < 0)
                continue;

            nodes.Add((idx, depth));
            indexSet?.Add(idx);
            CollectNativeChildTree(childXform, mask, nodes, indexSet, depth + 1);
        }
    }

    private List<int>[] CollectNativeFlatCalls(
        IEnumerable<EntityUid>? uids,
        int mask,
        ISet<int>? indexSet)
    {
        if (uids == null)
            return Array.Empty<List<int>>();

        var calls = new List<List<int>>();
        foreach (var uid in uids)
        {
            var chain = CollectNativeChain(uid, mask, indexSet, out _);
            if (chain.Count > 0)
                calls.Add(chain);
        }
        return calls.ToArray();
    }

    private NativeExpandGroup[] CollectNativeGroups(
        IEnumerable<EntityUid>? uids,
        int mask,
        ISet<int>? indexSet)
    {
        if (uids == null)
            return Array.Empty<NativeExpandGroup>();

        var groups = new List<NativeExpandGroup>();
        foreach (var uid in uids)
        {
            var group = new NativeExpandGroup();
            group.Chain = CollectNativeChain(uid, mask, indexSet, out var reachedXform);
            if (reachedXform != null)
                CollectNativeChildTree(reachedXform, mask, group.Nodes, indexSet, 0);
            if (group.Chain.Count > 0 || group.Nodes.Count > 0)
                groups.Add(group);
        }
        return groups.ToArray();
    }

    private static void WriteNativeChain(BinaryWriter w, List<int> chain)
    {
        w.Write((uint)chain.Count);
        foreach (var idx in chain)
            w.Write((uint)idx);
    }

    private static void WriteNativeGroup(BinaryWriter w, NativeExpandGroup group)
    {
        WriteNativeChain(w, group.Chain);
        w.Write((uint)group.Nodes.Count);
        foreach (var (idx, depth) in group.Nodes)
        {
            w.Write((uint)idx);
            w.Write((uint)depth);
        }
    }

    private unsafe byte[] BuildNativePlanPack(PvsSession session, PvsData[] pvsDataSnapshot)
    {
        var curTick = _gameTiming.CurTick;

        // Visible chunks for this session.
        var sessionChunks = session.Chunks;
        var chunkIds = new Dictionary<PvsChunk, int>(ReferenceEqualityComparer.Instance);
        var chunkList = new List<PvsChunk>(sessionChunks.Count);
        foreach (var (chunk, _) in sessionChunks)
        {
            if (chunkIds.TryAdd(chunk, chunkList.Count))
                chunkList.Add(chunk);
        }

        var indexSet = new SortedSet<int>();

        // Build chunk records and collect entity indices.
        var chunkRecords = new List<(int MapIdx, int RootIdx, bool SameRootMap, int Lod0, List<int> Contents)>(chunkList.Count);
        foreach (var chunk in chunkList)
        {
            var mapIdx = chunk.Map.Comp.PvsData.Index;
            var rootIdx = chunk.Root.Comp.PvsData.Index;
            if (mapIdx >= 0) indexSet.Add(mapIdx);
            if (rootIdx >= 0) indexSet.Add(rootIdx);

            var contents = new List<int>(chunk.Contents.Count);
            foreach (var ce in chunk.Contents)
            {
                var idx = ce.Ptr.Index;
                if (idx < 0)
                    continue;
                contents.Add(idx);
                indexSet.Add(idx);
            }

            var same = chunk.Map.Owner == chunk.Root.Owner;
            chunkRecords.Add((mapIdx, rootIdx, same, chunk.LodCounts[0], contents));
        }

        var forceIdx = new List<int>(_cachedForceOverride.Count);
        foreach (var ent in _cachedForceOverride)
        {
            var idx = ent.Ptr.Index;
            if (idx >= 0)
            {
                forceIdx.Add(idx);
                indexSet.Add(idx);
            }
        }

        var globalIdx = new List<int>(_cachedGlobalOverride.Count);
        foreach (var ent in _cachedGlobalOverride)
        {
            var idx = ent.Ptr.Index;
            if (idx >= 0)
            {
                globalIdx.Add(idx);
                indexSet.Add(idx);
            }
        }

        // Viewer forced chains, then SessionForceSend chains (RecursivelyAddOverride with all bits).
        var forcedChains = new List<List<int>>();
        foreach (var viewer in session.Viewers)
        {
            var chain = CollectNativeChain(viewer.Owner, -1, indexSet, out _);
            if (chain.Count > 0)
                forcedChains.Add(chain);
        }
        if (_pvsOverride.SessionForceSend.TryGetValue(session.Session, out var sessionForce))
        {
            foreach (var uid in sessionForce)
            {
                var chain = CollectNativeChain(uid, -1, indexSet, out _);
                if (chain.Count > 0)
                    forcedChains.Add(chain);
            }
        }

        // ExpandPvsEvent results captured during the real AddAllOverrides pass.
        var expandMask = session.NativeExpandCaptured ? session.NativeExpandMask : session.VisMask;
        var expandFlat = CollectNativeFlatCalls(
            session.NativeExpandCaptured ? session.NativeExpandEntities : null,
            expandMask,
            indexSet);
        var expandGroups = CollectNativeGroups(
            session.NativeExpandCaptured ? session.NativeExpandRecursiveEntities : null,
            expandMask,
            indexSet);

        // Session overrides resolved in AddAllOverrides order with the expanded mask.
        NativeExpandGroup[] sessionOverrideGroups = Array.Empty<NativeExpandGroup>();
        if (_pvsOverride.SessionOverrides.TryGetValue(session.Session, out var sessionOverrides))
            sessionOverrideGroups = CollectNativeGroups(sessionOverrides, expandMask, indexSet);

        var entityIndices = new List<int>(indexSet);

        using var ms = new MemoryStream(1024 * 64 + entityIndices.Count * 40);
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Encoding.ASCII.GetBytes("PVSPLAN1"));
            w.Write((uint)2);
            w.Write(curTick.Value);
            w.Write(_viewSize);
            w.Write(ChunkSize);

            w.Write((uint)entityIndices.Count);
            foreach (var idx in entityIndices)
            {
                ref var meta = ref _metadataMemory.GetRef(idx);
                w.Write((uint)idx);
                w.Write((uint)meta.NetEntity.Id);
                w.Write(meta.LastModifiedTick.Value);
                w.Write(meta.VisMask);
                w.Write((byte)meta.LifeStage);
                w.Write((byte)(meta.IsChunkEntity ? 1 : 0));
                w.Write((byte)0);
                w.Write((byte)0);
            }

            w.Write((uint)forceIdx.Count);
            foreach (var idx in forceIdx) w.Write((uint)idx);
            w.Write((uint)globalIdx.Count);
            foreach (var idx in globalIdx) w.Write((uint)idx);

            w.Write((uint)chunkRecords.Count);
            foreach (var rec in chunkRecords)
            {
                w.Write((uint)rec.MapIdx);
                w.Write((uint)rec.RootIdx);
                w.Write((byte)(rec.SameRootMap ? 1 : 0));
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((byte)0);
                w.Write((uint)rec.Lod0);
                w.Write((uint)rec.Contents.Count);
                foreach (var idx in rec.Contents) w.Write((uint)idx);
            }

            // One session: this one (format v2).
            w.Write((uint)1);
            w.Write((uint)session.VisMask);
            w.Write(session.FromTick.Value);
            w.Write((byte)(session.RequestedFull ? 1 : 0));
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((byte)0);

            int newLimit;
            int enterLimit;
            if (session.Channel != null)
            {
                newLimit = _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityBudget);
                enterLimit = _netConfigManager.GetClientCVar(session.Channel, CVars.NetPVSEntityEnterBudget);
            }
            else
            {
                newLimit = CVars.NetPVSEntityBudget.DefaultValue;
                enterLimit = CVars.NetPVSEntityEnterBudget.DefaultValue;
            }
            w.Write((uint)newLimit);
            w.Write((uint)enterLimit);

            w.Write((uint)forcedChains.Count);
            foreach (var chain in forcedChains)
                WriteNativeChain(w, chain);

            w.Write((uint)expandMask);
            w.Write((uint)expandFlat.Length);
            foreach (var chain in expandFlat)
                WriteNativeChain(w, chain);

            w.Write((uint)expandGroups.Length);
            foreach (var group in expandGroups)
                WriteNativeGroup(w, group);

            w.Write((uint)sessionOverrideGroups.Length);
            foreach (var group in sessionOverrideGroups)
                WriteNativeGroup(w, group);

            w.Write((uint)sessionChunks.Count);
            foreach (var (chunk, distance) in sessionChunks)
            {
                w.Write((uint)chunkIds[chunk]);
                w.Write(distance);
            }

            w.Write((uint)entityIndices.Count);
            foreach (var idx in entityIndices)
            {
                ref var data = ref pvsDataSnapshot[idx];
                w.Write((uint)idx);
                w.Write(data.LastSeen.Value);
                w.Write(data.LastLeftView.Value);
                w.Write(data.EntityLastAcked.Value);
            }

            // Expected output is not used by the native planner export.
            w.Write((uint)0);
        }

        return ms.ToArray();
    }

    private unsafe void NativeShadowCheck(PvsSession session, byte[] pack)
    {
        var expected = new List<int>();
        if (session.PreviouslySent.TryGetValue(_gameTiming.CurTick, out var sent) && sent != null)
        {
            foreach (var ptr in sent)
                expected.Add(ptr.Index);
        }

        var outBuf = new byte[Math.Max(1024, 16 + Math.Max(expected.Count, 64) * 8)];
        long written;
        fixed (byte* inPtr = pack)
        fixed (byte* outPtr = outBuf)
        {
            written = _nativePlanPack(inPtr, (nuint)pack.Length, outPtr, (nuint)outBuf.Length);
        }

        Interlocked.Increment(ref _nativeShadowChecks);
        if (written <= 0)
        {
            Interlocked.Increment(ref _nativeShadowMismatches);
            Log.Error($"Native PVS planner failed with code {written}.");
            return;
        }

        var at = 0;
        uint sessionCount = BitConverter.ToUInt32(outBuf, at); at += 4;
        if (sessionCount != 1 || written < 8)
        {
            Interlocked.Increment(ref _nativeShadowMismatches);
            Log.Error($"Native PVS planner returned unexpected session count {sessionCount}.");
            return;
        }

        var actualCount = (int)BitConverter.ToUInt32(outBuf, at); at += 4;
        var mismatch = actualCount != expected.Count;
        var firstDiff = -1;
        var max = Math.Min(actualCount, expected.Count);
        for (var i = 0; i < max; i++)
        {
            var actual = (int)BitConverter.ToUInt32(outBuf, at); at += 4;
            if (!mismatch && actual != expected[i])
            {
                mismatch = true;
                firstDiff = i;
            }
        }

        if (mismatch)
        {
            Interlocked.Increment(ref _nativeShadowMismatches);
            if (firstDiff >= 0)
                Log.Error($"Native PVS planner mismatch: actual={actualCount}, expected={expected.Count}, first diff at {firstDiff}");
            else
                Log.Error($"Native PVS planner mismatch: actual={actualCount}, expected={expected.Count}");
            return;
        }

        if (!_nativeShadowSuccessLogged)
        {
            _nativeShadowSuccessLogged = true;
            Log.Info($"Native PVS planner shadow check passed for {sessionCount} session ({expected.Count} entities).");
        }
    }

    private byte[] BuildNativeGameStatePack(GameState state)
    {
        var deletions = state.EntityDeletions.Value;
        var entityStates = state.EntityStates.Value;
        var playerStates = state.PlayerStates.Value;

        using var ms = new MemoryStream(256 + entityStates.Count * 64);
        using var fragMs = new MemoryStream(256);
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(Encoding.ASCII.GetBytes("PVSFIX1\0"));
            w.Write((uint)1);
            w.Write(state.FromSequence.Value);
            w.Write(state.ToSequence.Value);
            w.Write(state.LastProcessedInput);
            w.Write((byte)(state.ForceSendReliably ? 1 : 0));

            w.Write((uint)deletions.Count);
            foreach (var del in deletions)
                w.Write(del.Id);

            w.Write((uint)entityStates.Count);
            foreach (var es in entityStates)
            {
                fragMs.SetLength(0);
                _serializer.Serialize(fragMs, es);
                var frag = fragMs.ToArray();
                w.Write((uint)frag.Length);
                w.Write(frag);
            }

            w.Write((uint)playerStates.Count);
            foreach (var ps in playerStates)
            {
                fragMs.SetLength(0);
                _serializer.Serialize(fragMs, ps);
                var frag = fragMs.ToArray();
                w.Write((uint)frag.Length);
                w.Write(frag);
            }
        }

        return ms.ToArray();
    }

    private unsafe void NativeGameStateShadowCheck(GameState state)
    {
        var pack = BuildNativeGameStatePack(state);

        using var actualMs = new MemoryStream(pack.Length);
        _serializer.SerializeDirect(actualMs, state);
        var actual = actualMs.GetBuffer();
        var actualLen = (int)actualMs.Length;

        var outBuf = new byte[Math.Max(1024, actualLen + 256)];
        long written;
        fixed (byte* inPtr = pack)
        fixed (byte* outPtr = outBuf)
        {
            written = _nativeAssemblePack(inPtr, (nuint)pack.Length, outPtr, (nuint)outBuf.Length);
        }

        Interlocked.Increment(ref _nativeWireShadowChecks);
        if (written <= 0)
        {
            Interlocked.Increment(ref _nativeWireShadowMismatches);
            Log.Error($"Native PVS GameState assembler failed with code {written}.");
            return;
        }

        var nativeLen = (int)written;
        if (nativeLen != actualLen)
        {
            Interlocked.Increment(ref _nativeWireShadowMismatches);
            Log.Error($"Native PVS GameState wire mismatch: native={nativeLen}, actual={actualLen}");
            return;
        }

        for (var i = 0; i < actualLen; i++)
        {
            if (outBuf[i] == actual[i])
                continue;

            Interlocked.Increment(ref _nativeWireShadowMismatches);
            Log.Error($"Native PVS GameState wire mismatch at byte {i}: native=0x{outBuf[i]:X2}, actual=0x{actual[i]:X2} (len={actualLen})");
            return;
        }

        if (!_nativeWireShadowSuccessLogged)
        {
            _nativeWireShadowSuccessLogged = true;
            Log.Info($"Native PVS GameState wire shadow check passed ({actualLen} bytes, {state.EntityStates.Value?.Count ?? 0} entities).");
        }
    }
}
