using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Robust.Server.GameStates;

// Server-only diagnostic control for benchmarking:
// C# planner plus the same shared EntityState cache used by the native cutover.
// Disabled by default via net.pvs_csharp_shared_cache.
internal sealed partial class PvsSystem
{
    private const int CSharpSharedShardCount = 64;

    private sealed class CSharpSharedShard
    {
        private const int InitialCapacity = 64;
        public int[] Uids = new int[InitialCapacity];
        public uint[] FromTicks = new uint[InitialCapacity];
        public bool[] Fulls = new bool[InitialCapacity];
        public EntityState?[] States = new EntityState?[InitialCapacity];
        public int[] Stamps = new int[InitialCapacity];
        public int Generation = 1;
        public int Count;
        public readonly object Gate = new();

        public void Begin()
        {
            Generation++;
            if (Generation == 0)
            {
                Array.Clear(Stamps);
                Generation = 1;
            }

            Count = 0;
            Array.Clear(States);
        }

        public void End() => Array.Clear(States);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryGet(int uid, uint fromTick, bool full, uint hash, out EntityState? state)
        {
            var stamps = Stamps;
            var mask = stamps.Length - 1;
            var slot = (int)(hash >> 16) & mask;
            var gen = Generation;
            while (stamps[slot] == gen)
            {
                if (Uids[slot] == uid && FromTicks[slot] == fromTick && Fulls[slot] == full)
                {
                    state = States[slot];
                    return true;
                }

                slot = (slot + 1) & mask;
            }

            state = null;
            return false;
        }

        public void Insert(int uid, uint fromTick, bool full, uint hash, EntityState state)
        {
            if ((Count + 1) * 2 >= Stamps.Length)
                Grow();

            var stamps = Stamps;
            var mask = stamps.Length - 1;
            var slot = (int)(hash >> 16) & mask;
            var gen = Generation;
            while (stamps[slot] == gen)
                slot = (slot + 1) & mask;
            stamps[slot] = gen;
            Uids[slot] = uid;
            FromTicks[slot] = fromTick;
            Fulls[slot] = full;
            States[slot] = state;
            Count++;
        }

        private void Grow()
        {
            var oldUids = Uids;
            var oldFromTicks = FromTicks;
            var oldFulls = Fulls;
            var oldStates = States;
            var oldStamps = Stamps;
            var oldGen = Generation;
            var newSize = oldStamps.Length * 2;
            var uids = new int[newSize];
            var fromTicks = new uint[newSize];
            var fulls = new bool[newSize];
            var states = new EntityState?[newSize];
            var stamps = new int[newSize];
            var mask = newSize - 1;
            for (var i = 0; i < oldStamps.Length; i++)
            {
                if (oldStamps[i] != oldGen)
                    continue;

                var hash = CSharpSharedHash(oldUids[i], oldFromTicks[i], oldFulls[i]);
                var slot = (int)(hash >> 16) & mask;
                while (stamps[slot] != 0)
                    slot = (slot + 1) & mask;
                stamps[slot] = 1;
                uids[slot] = oldUids[i];
                fromTicks[slot] = oldFromTicks[i];
                fulls[slot] = oldFulls[i];
                states[slot] = oldStates[i];
            }

            Uids = uids;
            FromTicks = fromTicks;
            Fulls = fulls;
            States = states;
            Stamps = stamps;
            Generation = 1;
        }
    }

    private CSharpSharedShard[]? _csharpSharedShards;
    private readonly List<EntityState> _csharpSharedStates = new(4096);
    private readonly HashSet<EntityState> _csharpSharedStateSet = new(ReferenceEqualityComparer.Instance);
    private readonly object _csharpSharedAddLock = new();
    private bool _csharpSharedCacheActive;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint CSharpSharedHash(int uid, uint fromTick, bool full)
    {
        var h = (uint)uid * 2654435761u;
        h ^= fromTick * 2246822519u;
        h ^= full ? 0x9e3779b9u : 0u;
        h ^= h >> 16;
        h *= 0x7feb352du;
        h ^= h >> 15;
        return h;
    }

    private void BeginCSharpSharedCache()
    {
        _csharpSharedShards ??= CreateCSharpSharedShards();
        _csharpSharedStates.Clear();
        _csharpSharedStateSet.Clear();
        for (var i = 0; i < _csharpSharedShards.Length; i++)
            _csharpSharedShards[i].Begin();
        _csharpSharedCacheActive = true;
    }

    private static CSharpSharedShard[] CreateCSharpSharedShards()
    {
        var shards = new CSharpSharedShard[CSharpSharedShardCount];
        for (var i = 0; i < shards.Length; i++)
            shards[i] = new CSharpSharedShard();
        return shards;
    }

    private void EndCSharpSharedCache()
    {
        _csharpSharedCacheActive = false;
        var shards = _csharpSharedShards;
        var set = _csharpSharedStateSet;
        set.Clear();
        for (var i = 0; i < _csharpSharedStates.Count; i++)
            set.Add(_csharpSharedStates[i]);

        for (var i = 0; i < _sessions.Length; i++)
        {
            var session = _sessions[i];
            foreach (var state in session.States)
            {
                if (!set.Contains(state))
                    ReturnEntityState(state);
            }
            session.ClearState();
        }

        for (var i = 0; i < _csharpSharedStates.Count; i++)
            ReturnEntityState(_csharpSharedStates[i]);
        _csharpSharedStates.Clear();
        set.Clear();
        if (shards != null)
        {
            for (var i = 0; i < shards.Length; i++)
                shards[i].End();
        }
    }

    private EntityState GetSharedCSharpState(
        ICommonSession player, EntityUid uid, GameTick fromTick, MetaDataComponent meta, bool full)
    {
        var shards = _csharpSharedShards!;
        var tick = full ? 0u : fromTick.Value;
        var hash = CSharpSharedHash(uid.Id, tick, full);
        var shard = shards[(int)(hash >> 8) & (CSharpSharedShardCount - 1)];

        lock (shard.Gate)
        {
            if (shard.TryGet(uid.Id, tick, full, hash, out var cached))
                return cached!;
        }

        var built = full
            ? BuildFullEntityState(player, uid, meta)
            : BuildEntityState(player, uid, fromTick, meta);
        if (built.Empty)
            return built;

        lock (shard.Gate)
        {
            if (shard.TryGet(uid.Id, tick, full, hash, out var existing))
            {
                ReturnEntityState(built);
                return existing!;
            }

            shard.Insert(uid.Id, tick, full, hash, built);
        }

        lock (_csharpSharedAddLock)
            _csharpSharedStates.Add(built);
        return built;
    }

    private EntityState GetEntityState(ICommonSession? player, EntityUid uid, GameTick fromTick, MetaDataComponent meta)
    {
        if (!_csharpSharedCacheActive
            || player == null
            || _csharpSharedShards == null
            || !CanShareNativeEntityState(uid, meta))
        {
            return BuildEntityState(player, uid, fromTick, meta);
        }

        return GetSharedCSharpState(player, uid, fromTick, meta, full: false);
    }

    private EntityState GetFullEntityState(ICommonSession player, EntityUid uid, MetaDataComponent meta)
    {
        if (!_csharpSharedCacheActive
            || _csharpSharedShards == null
            || !CanShareNativeEntityState(uid, meta))
        {
            return BuildFullEntityState(player, uid, meta);
        }

        return GetSharedCSharpState(player, uid, GameTick.Zero, meta, full: true);
    }
}
