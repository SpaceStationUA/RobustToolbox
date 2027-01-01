using System;
using System.Buffers;
using System.Collections.Generic;
using Microsoft.Extensions.ObjectPool;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Utility;
using SharpZstd.Interop;

namespace Robust.Server.GameStates;

// This partial class contains code for pooling objects to avoid allocations.
// This file is now blessedly small, so maybe we can just get rid of it.
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Maximum number of pooled objects.
    /// </summary>
    private const int MaxVisPoolSize = 1024;

    private readonly ObjectPool<List<PvsIndex>> _entDataListPool
        = new DefaultObjectPool<List<PvsIndex>>(new ListPolicy<PvsIndex>(), MaxVisPoolSize);

    private readonly ObjectPool<List<ComponentChange>> _componentChangeListPool
        = new DefaultObjectPool<List<ComponentChange>>(new ListPolicy<ComponentChange>(), MaxVisPoolSize);

    private readonly ObjectPool<HashSet<EntityUid>> _uidSetPool
        = new DefaultObjectPool<HashSet<EntityUid>>(new SetPolicy<EntityUid>(), MaxVisPoolSize);

    private readonly ObjectPool<HashSet<ushort>> _netComponentSetPool
        = new DefaultObjectPool<HashSet<ushort>>(new SetPolicy<ushort>(), MaxVisPoolSize);

    private readonly ObjectPool<PvsChunk> _chunkPool =
        new DefaultObjectPool<PvsChunk>(new PvsChunkPolicy(), 256);

    private sealed class PvsChunkPolicy : PooledObjectPolicy<PvsChunk>
    {
        public override PvsChunk Create()
        {
            return new PvsChunk();
        }

        public override bool Return(PvsChunk obj)
        {
            obj.Wipe();
            return true;
        }
    }

    private sealed class PvsThreadResourcesObjectPolicy(int ce) : IPooledObjectPolicy<PvsThreadResources>
    {
        PvsThreadResources IPooledObjectPolicy<PvsThreadResources>.Create()
        {
            var res = new PvsThreadResources();
            res.CompressionContext.SetParameter(ZSTD_cParameter.ZSTD_c_compressionLevel, ce);
            return res;
        }

        bool IPooledObjectPolicy<PvsThreadResources>.Return(PvsThreadResources _)
        {
            return true;
        }
    }

    private sealed class PvsThreadResources
    {
        public ZStdCompressionContext CompressionContext = new();
        private byte[]? _compressionScratch;

        public byte[] GetCompressionScratch(int requiredLength)
        {
            var current = _compressionScratch;
            if (current != null && current.Length >= requiredLength)
                return current;

            if (current != null)
            {
                // Clear before returning so a failed Rent cannot leave a dangling
                // reference that the finalizer would return a second time.
                _compressionScratch = null;
                ArrayPool<byte>.Shared.Return(current);
            }

            var rented = ArrayPool<byte>.Shared.Rent(requiredLength);
            _compressionScratch = rented;
            return rented;
        }

        ~PvsThreadResources()
        {
            var scratch = _compressionScratch;
            _compressionScratch = null;
            if (scratch != null)
                ArrayPool<byte>.Shared.Return(scratch);

            CompressionContext?.Dispose();
        }
    }

    private List<ComponentChange> GetComponentChangeList(int capacity)
    {
        var list = _componentChangeListPool.Get();
        list.EnsureCapacity(capacity);
        return list;
    }

    private HashSet<ushort> GetNetComponentSet()
    {
        return _netComponentSetPool.Get();
    }

    // Pirate: a Blood task keeps only its empty list between batches.
    private void ReturnComponentChanges(List<ComponentChange> changes, bool retained)
    {
        if (retained)
            changes.Clear();
        else
            _componentChangeListPool.Return(changes);
    }

    private void ReturnEntityState(EntityState state, bool retainChanges = false)
    {
        if (state.ComponentChanges.Value is List<ComponentChange> changes)
            ReturnComponentChanges(changes, retainChanges);

        if (state.NetComponents is { } netComps)
        {
            _netComponentSetPool.Return(netComps);
            state.NetComponents = null;
        }
    }

    internal void ClearSessionState(PvsSession session)
    {
        // Pirate: keep the recorder off the shared concurrent pool for ordinary deltas.
        // Full snapshots, unusually large lists and overflow still use the shared pool.
        var replay = session.FromTick.Value == 0 ? null : session.ReplayChanges;
        foreach (var state in session.States)
        {
            if (replay is { Count: < MaxVisPoolSize } &&
                state.ComponentChanges.Value is List<ComponentChange> { Capacity: <= 32 } changes)
            {
                ReturnEntityState(state, retainChanges: true);
                replay.Push(changes);
            }
            else
                ReturnEntityState(state);
        }

        session.ClearState();
    }
}
