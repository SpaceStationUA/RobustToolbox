using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
    private readonly record struct CSharpSharedStateKey(EntityUid Uid, uint FromTick, bool Full);

    private ConcurrentDictionary<CSharpSharedStateKey, EntityState>? _csharpSharedStateCache;
    private ConcurrentDictionary<EntityState, byte>? _csharpSharedStateSet;
    private bool _csharpSharedCacheActive;

    private void BeginCSharpSharedCache()
    {
        _csharpSharedStateCache = new ConcurrentDictionary<CSharpSharedStateKey, EntityState>();
        _csharpSharedStateSet = new ConcurrentDictionary<EntityState, byte>(ReferenceEqualityComparer.Instance);
        _csharpSharedCacheActive = true;
    }

    private void EndCSharpSharedCache()
    {
        _csharpSharedCacheActive = false;
        var shared = _csharpSharedStateSet;

        for (var i = 0; i < _sessions.Length; i++)
        {
            var session = _sessions[i];
            foreach (var state in session.States)
            {
                if (shared == null || !shared.ContainsKey(state))
                    ReturnEntityState(state);
            }
            session.ClearState();
        }

        if (shared != null)
        {
            foreach (var state in shared.Keys)
                ReturnEntityState(state);
        }

        _csharpSharedStateCache?.Clear();
        shared?.Clear();
        _csharpSharedStateCache = null;
        _csharpSharedStateSet = null;
    }

    private EntityState GetEntityState(ICommonSession? player, EntityUid uid, GameTick fromTick, MetaDataComponent meta)
    {
        if (!_csharpSharedCacheActive
            || player == null
            || _csharpSharedStateCache == null
            || _csharpSharedStateSet == null
            || !CanShareNativeEntityState(uid, meta))
        {
            return BuildEntityState(player, uid, fromTick, meta);
        }

        var key = new CSharpSharedStateKey(uid, fromTick.Value, false);
        if (_csharpSharedStateCache.TryGetValue(key, out var cached))
            return cached;

        var built = BuildEntityState(player, uid, fromTick, meta);
        if (built.Empty)
            return built;

        if (_csharpSharedStateCache.TryAdd(key, built))
            _csharpSharedStateSet.TryAdd(built, 0);

        return built;
    }

    private EntityState GetFullEntityState(ICommonSession player, EntityUid uid, MetaDataComponent meta)
    {
        if (!_csharpSharedCacheActive
            || _csharpSharedStateCache == null
            || _csharpSharedStateSet == null
            || !CanShareNativeEntityState(uid, meta))
        {
            return BuildFullEntityState(player, uid, meta);
        }

        var key = new CSharpSharedStateKey(uid, 0, true);
        if (_csharpSharedStateCache.TryGetValue(key, out var cached))
            return cached;

        var built = BuildFullEntityState(player, uid, meta);
        if (built.Empty)
            return built;

        if (_csharpSharedStateCache.TryAdd(key, built))
            _csharpSharedStateSet.TryAdd(built, 0);

        return built;
    }
}
