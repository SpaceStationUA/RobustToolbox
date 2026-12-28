using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Log;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Threading;
using Robust.Shared.Timing;

namespace Robust.Server.Physics;

internal sealed class PhysicsNativeBroadphase : IServerNativeBroadphase, IDisposable
{
    private readonly IConfigurationManager _cfg;
    private readonly IParallelManager _parallel;
    private readonly ISawmill _sawmill;
    private readonly IGameTiming _timing;

    private readonly Action<int> _modeChangedHandler;
    private readonly Action<string> _libChangedHandler;
    private readonly Action<int> _largeLeavesChangedHandler;
    private readonly Action<int> _stableTicksChangedHandler;
    private readonly Action<int> _cooldownTicksChangedHandler;

    private int _mode;
    private int _rebuildLargeLeaves = 512;
    private int _rebuildStableTicks = 150;
    private int _rebuildCooldownTicks = 450;
    private int _policyGeneration;
    private bool _disposed;
    private bool _shadowMismatchLogged;
    private int _nativeLoadWarningLogged;

    private PhysicsNativeLibrary? _nativeLib;
    private bool _nativeInitAttempted;
    private readonly object _nativeLock = new();

    private readonly ConcurrentDictionary<B2DynamicTree<FixtureProxy>, FlatBvhCache<FixtureProxy>> _fixtureCaches = new();
    private readonly ConcurrentDictionary<B2DynamicTree<EntityUid>, FlatBvhCache<EntityUid>> _uidCaches = new();
    private B2DynamicTree<FixtureProxy>? _lastPreparedTree;
    private FlatBvhCache<FixtureProxy>? _lastPreparedCache;

    internal int CachedFixtureTreeCount => _fixtureCaches.Count;
    internal int CachedUidTreeCount => _uidCaches.Count;

    private readonly PhysicsPinnedBuffer<float> _batchQMinX = new();
    private readonly PhysicsPinnedBuffer<float> _batchQMinY = new();
    private readonly PhysicsPinnedBuffer<float> _batchQMaxX = new();
    private readonly PhysicsPinnedBuffer<float> _batchQMaxY = new();
    private readonly PhysicsPinnedBuffer<uint> _batchQLayers = new();
    private readonly PhysicsPinnedBuffer<uint> _batchQMasks = new();
    private readonly PhysicsPinnedBuffer<uint> _batchQEntityIds = new();
    private readonly List<BatchSliceScratch> _batchSlices = new();
    private readonly StaticBatchJob _batchJob = new();

    // Do not track all values: retired pool threads and their pinned buffers must be collectible.
    private ThreadLocal<WorkerQueryScratch> _workerScratch = new(static () => new WorkerQueryScratch());

    private sealed class QueryFrame
    {
        public readonly PhysicsPinnedBuffer<uint> Output = new();
        public readonly PhysicsPinnedBuffer<uint> Count = new();
        public FixtureProxy[] FixtureResults = Array.Empty<FixtureProxy>();
        public EntityUid[] UidResults = Array.Empty<EntityUid>();
        public readonly HashSet<FixtureProxy> ShadowBaseline = new();
        public readonly HashSet<FixtureProxy> ShadowNative = new();
        public readonly List<FixtureProxy> ShadowBaselineOrder = new();
        public readonly HashSet<EntityUid> ShadowUidBaseline = new();
        public readonly HashSet<EntityUid> ShadowUidNative = new();
        public readonly B2DynamicTree<FixtureProxy>.TreeQueryCallback ContactShadowTreeCallback;
        public uint ShadowLayer;
        public uint ShadowMask;
        public uint ShadowEntityId;

        public QueryFrame()
        {
            ContactShadowTreeCallback = OnContactShadowTreeQuery;
        }

        public void EnsureFixtureResultCapacity(int count)
        {
            if (FixtureResults.Length < count)
                FixtureResults = new FixtureProxy[Math.Max(count, 16)];
        }

        public void EnsureUidResultCapacity(int count)
        {
            if (UidResults.Length < count)
                UidResults = new EntityUid[Math.Max(count, 16)];
        }

        private bool OnContactShadowTreeQuery(DynamicTree.Proxy proxyId, FixtureProxy userData)
        {
            if (ShadowEntityId != 0 && userData.Entity.Id == ShadowEntityId)
                return true;

            if (((ShadowMask & (uint) userData.Fixture.CollisionLayer) == 0) &&
                ((ShadowLayer & (uint) userData.Fixture.CollisionMask) == 0))
            {
                return true;
            }

            ShadowBaseline.Add(userData);
            ShadowBaselineOrder.Add(userData);
            return true;
        }
    }

    private sealed class WorkerQueryScratch
    {
        public readonly QueryFrame ContactFrame = new();
        private readonly List<QueryFrame> _frames = new();
        private int _depth;

        public QueryFrame AcquireFrame()
        {
            var idx = _depth++;
            if (idx == _frames.Count)
                _frames.Add(new QueryFrame());
            return _frames[idx];
        }

        public void ReleaseFrame()
        {
            if (_depth > 0)
                _depth--;
        }
    }

    private long _shadowChecks;
    private long _shadowMismatches;
    private long _fallbacks;
    private long _rebuilds;
    private long _singleQueries;
    private long _deferredRebuilds;
    private long _nativeContactQueries;
    private long _csharpContactQueries;
    private long _batchQueries;
    private long _nativeBuilds;
    private long _csharpBuilds;
    private long _nativeSingleQueries;
    private long _nativeBatchQueries;
    private long _csharpSingleQueries;
    private long _csharpBatchQueries;

    internal long ShadowChecks => Interlocked.Read(ref _shadowChecks);
    internal long ShadowMismatches => Interlocked.Read(ref _shadowMismatches);
    internal long Fallbacks => Interlocked.Read(ref _fallbacks);
    internal long Rebuilds => Interlocked.Read(ref _rebuilds);
    internal long SingleQueries => Interlocked.Read(ref _singleQueries);
    internal long DeferredRebuilds => Interlocked.Read(ref _deferredRebuilds);
    internal long NativeContactQueries => Interlocked.Read(ref _nativeContactQueries);
    internal long CSharpContactQueries => Interlocked.Read(ref _csharpContactQueries);
    internal long ContactQueries => NativeContactQueries + CSharpContactQueries;
    internal long BatchQueries => Interlocked.Read(ref _batchQueries);
    internal long NativeBuilds => Interlocked.Read(ref _nativeBuilds);
    internal long CSharpBuilds => Interlocked.Read(ref _csharpBuilds);
    internal long NativeSingleQueries => Interlocked.Read(ref _nativeSingleQueries);
    internal long NativeBatchQueries => Interlocked.Read(ref _nativeBatchQueries);
    internal long CSharpSingleQueries => Interlocked.Read(ref _csharpSingleQueries);
    internal long CSharpBatchQueries => Interlocked.Read(ref _csharpBatchQueries);

    internal void ResetCounters()
    {
        Interlocked.Exchange(ref _shadowChecks, 0);
        Interlocked.Exchange(ref _shadowMismatches, 0);
        Interlocked.Exchange(ref _fallbacks, 0);
        Interlocked.Exchange(ref _rebuilds, 0);
        Interlocked.Exchange(ref _singleQueries, 0);
        Interlocked.Exchange(ref _deferredRebuilds, 0);
        Interlocked.Exchange(ref _nativeContactQueries, 0);
        Interlocked.Exchange(ref _csharpContactQueries, 0);
        Interlocked.Exchange(ref _batchQueries, 0);
        Interlocked.Exchange(ref _nativeBuilds, 0);
        Interlocked.Exchange(ref _csharpBuilds, 0);
        Interlocked.Exchange(ref _nativeSingleQueries, 0);
        Interlocked.Exchange(ref _nativeBatchQueries, 0);
        Interlocked.Exchange(ref _csharpSingleQueries, 0);
        Interlocked.Exchange(ref _csharpBatchQueries, 0);
    }

    internal PhysicsNativeBroadphase(IConfigurationManager cfg, IParallelManager parallel, IGameTiming timing, ISawmill sawmill)
    {
        _cfg = cfg;
        _parallel = parallel;
        _timing = timing;
        _sawmill = sawmill;

        _modeChangedHandler = OnModeChanged;
        _libChangedHandler = OnLibChanged;
        _largeLeavesChangedHandler = OnLargeLeavesChanged;
        _stableTicksChangedHandler = OnStableTicksChanged;
        _cooldownTicksChangedHandler = OnCooldownTicksChanged;
        _cfg.OnValueChanged(PhysicsNativeCVars.BroadphaseNative, _modeChangedHandler, true);
        _cfg.OnValueChanged(PhysicsNativeCVars.NativeLib, _libChangedHandler, true);
        _cfg.OnValueChanged(PhysicsNativeCVars.BroadphaseRebuildLargeLeaves, _largeLeavesChangedHandler, true);
        _cfg.OnValueChanged(PhysicsNativeCVars.BroadphaseRebuildStableTicks, _stableTicksChangedHandler, true);
        _cfg.OnValueChanged(PhysicsNativeCVars.BroadphaseRebuildCooldownTicks, _cooldownTicksChangedHandler, true);
    }

    public bool StaticBatchEnabled
    {
        get
        {
            var mode = _mode;
            if (mode == 3)
                return true;
            if (mode == 1 || mode == 2)
                return EnsureNativeLibrary();
            return false;
        }
    }

    private void OnModeChanged(int mode)
    {
        var previous = _mode;
        _mode = mode;
        _shadowMismatchLogged = false;
        if (previous != mode)
        {
            // Drop flat BVHs and pinned buffers before rebuilding for the new backend.
            DisposeCaches();
            ResetQueryBuffers();
        }
    }

    private void OnLibChanged(string _)
    {
        lock (_nativeLock)
        {
            _nativeLib = null;
            _nativeInitAttempted = false;
            Interlocked.Exchange(ref _nativeLoadWarningLogged, 0);
        }
    }

    private void OnLargeLeavesChanged(int value)
    {
        Volatile.Write(ref _rebuildLargeLeaves, Math.Max(0, value));
        Interlocked.Increment(ref _policyGeneration);
    }

    private void OnStableTicksChanged(int value)
    {
        Volatile.Write(ref _rebuildStableTicks, value);
        Interlocked.Increment(ref _policyGeneration);
    }

    private void OnCooldownTicksChanged(int value)
    {
        Volatile.Write(ref _rebuildCooldownTicks, Math.Max(0, value));
        Interlocked.Increment(ref _policyGeneration);
    }

    private string ResolveLibraryPath()
    {
        return PhysicsNativeLibrary.ResolveLibraryPath(_cfg);
    }

    private bool EnsureNativeLibrary()
    {
        if (_nativeLib != null && _nativeLib.IsLoaded)
            return true;

        lock (_nativeLock)
        {
            if (_nativeLib != null && _nativeLib.IsLoaded)
                return true;
            if (_nativeInitAttempted)
            {
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            _nativeInitAttempted = true;
            var path = ResolveLibraryPath();
            if (!PhysicsNativeLibrary.TryLoad(path, out var lib, out var error))
            {
                if (Interlocked.Exchange(ref _nativeLoadWarningLogged, 1) == 0)
                {
                    _sawmill.Warning($"physics.broadphase_native requested native physics-core, but loading failed: {error}");
                }
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            _nativeLib = lib;
            _sawmill.Info($"Loaded native physics-core library '{path}' (ABI {PhysicsCoreAbi.AbiVersion}).");
            return true;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        try
        {
            _cfg.UnsubValueChanged(PhysicsNativeCVars.BroadphaseNative, _modeChangedHandler);
            _cfg.UnsubValueChanged(PhysicsNativeCVars.NativeLib, _libChangedHandler);
            _cfg.UnsubValueChanged(PhysicsNativeCVars.BroadphaseRebuildLargeLeaves, _largeLeavesChangedHandler);
            _cfg.UnsubValueChanged(PhysicsNativeCVars.BroadphaseRebuildStableTicks, _stableTicksChangedHandler);
            _cfg.UnsubValueChanged(PhysicsNativeCVars.BroadphaseRebuildCooldownTicks, _cooldownTicksChangedHandler);
        }
        catch
        {
            // Configuration manager may already be shutting down.
        }

        DisposeCaches();
        ResetQueryBuffers();

        lock (_nativeLock)
        {
            _nativeLib = null;
            _nativeInitAttempted = false;
        }
    }

    public void RemoveStaticTree(B2DynamicTree<FixtureProxy> tree)
    {
        if (ReferenceEquals(_lastPreparedTree, tree))
        {
            _lastPreparedTree = null;
            _lastPreparedCache = null;
        }

        if (_fixtureCaches.TryRemove(tree, out var cache))
            DisposeCacheSafe(cache);
    }

    public void RemoveStaticSundriesTree(B2DynamicTree<EntityUid> tree)
    {
        if (_uidCaches.TryRemove(tree, out var cache))
            DisposeCacheSafe(cache);
    }

    private static void DisposeCacheSafe<TLeaf>(FlatBvhCache<TLeaf> cache)
    {
        cache.Lock.EnterWriteLock();
        try
        {
            if (!cache.Disposed)
            {
                cache.Disposed = true;
                cache.DisposeBuffers();
            }
        }
        finally
        {
            cache.Lock.ExitWriteLock();
        }
    }

    private void DisposeCaches()
    {
        _lastPreparedTree = null;
        _lastPreparedCache = null;

        foreach (var key in _fixtureCaches.Keys)
        {
            if (_fixtureCaches.TryRemove(key, out var cache))
                DisposeCacheSafe(cache);
        }

        foreach (var key in _uidCaches.Keys)
        {
            if (_uidCaches.TryRemove(key, out var cache))
                DisposeCacheSafe(cache);
        }
    }

    private void ResetQueryBuffers()
    {
        _batchQMinX.Dispose();
        _batchQMinY.Dispose();
        _batchQMaxX.Dispose();
        _batchQMaxY.Dispose();
        _batchQLayers.Dispose();
        _batchQMasks.Dispose();
        _batchQEntityIds.Dispose();
        foreach (var slice in _batchSlices)
            slice.Dispose();
        _batchSlices.Clear();

        _workerScratch.Dispose();
        if (!_disposed)
            _workerScratch = new ThreadLocal<WorkerQueryScratch>(static () => new WorkerQueryScratch());
    }

    private bool RunWorkerNativeQuery(
        PhysicsNativeLibrary lib,
        FlatBvhCache<FixtureProxy> cache,
        QueryFrame frame,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        uint filterMode,
        out int count) =>
        RunWorkerNativeQueryCore(lib, cache, frame, aabb, qLayer, qMask, qEntityId, filterMode, out count);

    private bool RunWorkerNativeQueryCore<TLeaf>(
        PhysicsNativeLibrary lib,
        FlatBvhCache<TLeaf> cache,
        QueryFrame frame,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        uint filterMode,
        out int count)
    {
        count = 0;
        if (cache.NodeCount == 0)
            return true;

        if (frame.Output.Capacity == 0)
            frame.Output.EnsureCapacity(64);
        if (frame.Count.Capacity == 0)
            frame.Count.EnsureCapacity(1);

        for (;;)
        {
            var outCap = frame.Output.Capacity;
            var args = new RawBvhQueryArgs
            {
                NodesPtr = cache.Nodes.Ptr,
                LeafEntityIdsPtr = cache.LeafEntityIds.Ptr,
                OutPayloadIdsPtr = frame.Output.Ptr,
                OutCountPtr = frame.Count.Ptr,
                QMinX = aabb.Left,
                QMinY = aabb.Bottom,
                QMaxX = aabb.Right,
                QMaxY = aabb.Top,
                QLayer = qLayer,
                QMask = qMask,
                QEntityId = qEntityId,
                FilterMode = filterMode,
                NodeCount = (uint) cache.NodeCount,
                OutCap = (uint) outCap,
            };

            var status = lib.BvhQueryAabb(ref args);
            if (status is not (PhysicsCoreAbi.StatusOk or PhysicsCoreAbi.StatusOverflow) ||
                frame.Count.Items[0] > (uint) cache.LeafCount)
            {
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            var total = (int) frame.Count.Items[0];
            if (status == PhysicsCoreAbi.StatusOverflow && total > outCap)
            {
                frame.Output.EnsureCapacity(total);
                continue;
            }

            if (status != PhysicsCoreAbi.StatusOk || total > outCap)
            {
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            for (var i = 0; i < total; i++)
            {
                if (frame.Output.Items[i] < (uint) cache.LeafCount)
                    continue;
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            count = total;
            return true;
        }
    }

    private int RunWorkerCSharpQuery<TLeaf>(
        FlatBvhCache<TLeaf> cache,
        QueryFrame frame,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        uint filterMode)
    {
        if (cache.NodeCount == 0)
            return 0;

        if (frame.Output.Capacity == 0)
            frame.Output.EnsureCapacity(64);

        var firstCap = frame.Output.Capacity;
        var count = QueryFlatOneCount(cache, aabb, qLayer, qMask, qEntityId, filterMode,
            null, frame.Output.Items, 0, firstCap, 0);
        if (count > firstCap)
        {
            frame.Output.EnsureCapacity(count);
            count = QueryFlatOneCount(cache, aabb, qLayer, qMask, qEntityId, filterMode,
                null, frame.Output.Items, 0, frame.Output.Capacity, 0);
        }

        return count;
    }

    private sealed class FlatBvhCache<TLeaf>
    {
        public readonly ReaderWriterLockSlim Lock = new(LockRecursionPolicy.NoRecursion);
        public bool Disposed;
        public B2DynamicTree<TLeaf> Tree = default!;
        public long BuiltVersion = -1;
        public long PendingVersion = -1;
        public GameTick PendingTick;
        public GameTick RebuildAfterTick;
        public bool RebuildBlocked;
        public GameTick LastBuildTick;
        public bool HasBuiltTick;
        public int PendingPolicyGeneration;
        public bool BuiltNative;
        public int LeafCount;
        public int NodeCount;
        public TLeaf[] Leaves = Array.Empty<TLeaf>();

        public readonly PhysicsPinnedBuffer<float> LeafMinX = new();
        public readonly PhysicsPinnedBuffer<float> LeafMinY = new();
        public readonly PhysicsPinnedBuffer<float> LeafMaxX = new();
        public readonly PhysicsPinnedBuffer<float> LeafMaxY = new();
        public readonly PhysicsPinnedBuffer<uint> LeafPayloadIds = new();
        public readonly PhysicsPinnedBuffer<uint> LeafLayers = new();
        public readonly PhysicsPinnedBuffer<uint> LeafMasks = new();
        public readonly PhysicsPinnedBuffer<byte> LeafFlags = new();
        public readonly PhysicsPinnedBuffer<uint> ScratchIndices = new();
        public readonly PhysicsPinnedBuffer<float> ScratchCentroidsX = new();
        public readonly PhysicsPinnedBuffer<float> ScratchCentroidsY = new();
        public readonly PhysicsPinnedBuffer<BvhNode> Nodes = new();
        public readonly PhysicsPinnedBuffer<uint> OutNodeCount = new();
        public readonly PhysicsPinnedBuffer<uint> LeafEntityIds = new();

        public void EnsureCapacity(int leafCount)
        {
            if (leafCount < LeafCount)
                Array.Clear(Leaves, leafCount, LeafCount - leafCount);

            if (leafCount <= 0)
            {
                Nodes.EnsureCapacity(1);
                OutNodeCount.EnsureCapacity(1);
                return;
            }

            if (Leaves.Length < leafCount)
                Leaves = new TLeaf[Math.Max(leafCount, Math.Max(16, Leaves.Length * 2))];

            LeafMinX.EnsureCapacity(leafCount);
            LeafMinY.EnsureCapacity(leafCount);
            LeafMaxX.EnsureCapacity(leafCount);
            LeafMaxY.EnsureCapacity(leafCount);
            LeafPayloadIds.EnsureCapacity(leafCount);
            LeafLayers.EnsureCapacity(leafCount);
            LeafMasks.EnsureCapacity(leafCount);
            LeafFlags.EnsureCapacity(leafCount);
            ScratchIndices.EnsureCapacity(leafCount);
            ScratchCentroidsX.EnsureCapacity(leafCount);
            ScratchCentroidsY.EnsureCapacity(leafCount);
            LeafEntityIds.EnsureCapacity(leafCount);
            OutNodeCount.EnsureCapacity(1);
            Nodes.EnsureCapacity(2 * leafCount - 1);
        }

        public void DisposeBuffers()
        {
            LeafMinX.Dispose();
            LeafMinY.Dispose();
            LeafMaxX.Dispose();
            LeafMaxY.Dispose();
            LeafPayloadIds.Dispose();
            LeafLayers.Dispose();
            LeafMasks.Dispose();
            LeafFlags.Dispose();
            ScratchIndices.Dispose();
            ScratchCentroidsX.Dispose();
            ScratchCentroidsY.Dispose();
            Nodes.Dispose();
            OutNodeCount.Dispose();
            LeafEntityIds.Dispose();
            Leaves = Array.Empty<TLeaf>();
            LeafCount = 0;
            NodeCount = 0;
            BuiltVersion = -1;
            PendingVersion = -1;
            PendingTick = default;
            RebuildAfterTick = default;
            RebuildBlocked = false;
            LastBuildTick = default;
            HasBuiltTick = false;
            PendingPolicyGeneration = 0;
        }
    }

    private bool TryAcquireFixturesCache(
        B2DynamicTree<FixtureProxy> tree,
        bool native,
        bool allowBuild,
        out FlatBvhCache<FixtureProxy>? cache)
    {
        cache = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var version = tree.MutationVersion;
            if (_fixtureCaches.TryGetValue(tree, out var existing))
            {
                existing.Lock.EnterReadLock();
                if (!existing.Disposed &&
                    existing.BuiltVersion == version &&
                    existing.BuiltNative == native &&
                    (!native || (_nativeLib != null && _nativeLib.IsLoaded)))
                {
                    cache = existing;
                    return true;
                }

                var wasDisposed = existing.Disposed;
                var curTick = _timing.CurTick;
                var policyGen = Volatile.Read(ref _policyGeneration);
                var pending = existing.PendingVersion == version &&
                              existing.PendingPolicyGeneration == policyGen &&
                              (existing.RebuildBlocked || (curTick >= existing.PendingTick && curTick < existing.RebuildAfterTick));
                existing.Lock.ExitReadLock();
                if (pending && !wasDisposed)
                    return false;

                if (wasDisposed)
                {
                    _fixtureCaches.TryRemove(new KeyValuePair<B2DynamicTree<FixtureProxy>, FlatBvhCache<FixtureProxy>>(tree, existing));
                    if (!allowBuild)
                        return false;
                    continue;
                }
            }

            if (!allowBuild)
                return false;

            if (native && !EnsureNativeLibrary())
                return false;

            var candidate = _fixtureCaches.GetOrAdd(tree, static _ => new FlatBvhCache<FixtureProxy>());
            candidate.Lock.EnterWriteLock();
            var needsRetry = false;
            var buildOk = false;
            try
            {
                if (candidate.Disposed)
                {
                    _fixtureCaches.TryRemove(new KeyValuePair<B2DynamicTree<FixtureProxy>, FlatBvhCache<FixtureProxy>>(tree, candidate));
                    needsRetry = true;
                }
                else
                {
                    var targetVersion = tree.MutationVersion;
                    if (candidate.BuiltVersion == targetVersion &&
                        candidate.BuiltNative == native &&
                        (!native || (_nativeLib != null && _nativeLib.IsLoaded)))
                    {
                        buildOk = true;
                    }
                    else
                    {
                        buildOk = RebuildFixturesCacheLocked(candidate, tree, native, targetVersion);
                    }
                }
            }
            finally
            {
                candidate.Lock.ExitWriteLock();
            }

            if (needsRetry)
                continue;

            if (!buildOk)
                return false;

            candidate.Lock.EnterReadLock();
            if (!candidate.Disposed &&
                candidate.BuiltVersion == tree.MutationVersion &&
                candidate.BuiltNative == native &&
                (!native || (_nativeLib != null && _nativeLib.IsLoaded)))
            {
                cache = candidate;
                return true;
            }

            candidate.Lock.ExitReadLock();
        }

        return false;
    }

    // Pirate: doors and construction can invalidate large station grids frequently.
    // Query the up-to-date B2 tree until a changed version stays stable and clears cooldown.
    // Called only while holding the cache write lock.
    private bool DeferRebuild<TLeaf>(FlatBvhCache<TLeaf> cache, long targetVersion, int leafCount)
    {
        if (cache.BuiltVersion < 0 || _mode == 1)
            return false;

        var curTick = _timing.CurTick;
        var policyGen = Volatile.Read(ref _policyGeneration);
        var largeLeaves = Volatile.Read(ref _rebuildLargeLeaves);
        var stableTicks = Volatile.Read(ref _rebuildStableTicks);
        var cooldownTicks = Volatile.Read(ref _rebuildCooldownTicks);
        var isLarge = leafCount > 0 && leafCount >= largeLeaves;

        var versionChanged = cache.PendingVersion != targetVersion;
        var tickRegressed = !versionChanged && curTick < cache.PendingTick;
        var policyChanged = !versionChanged && cache.PendingPolicyGeneration != policyGen;

        if (versionChanged || tickRegressed || policyChanged)
        {
            if (cache.PendingVersion < 0)
                Array.Clear(cache.Leaves, 0, cache.LeafCount);

            if (versionChanged || tickRegressed)
            {
                cache.PendingVersion = targetVersion;
                cache.PendingTick = curTick;
                Interlocked.Increment(ref _deferredRebuilds);
            }

            cache.PendingPolicyGeneration = policyGen;
            var baseTick = cache.PendingTick;

            if (!isLarge)
            {
                cache.RebuildBlocked = false;
                var next = (ulong) baseTick.Value + 1UL;
                cache.RebuildAfterTick = new GameTick(next >= uint.MaxValue ? uint.MaxValue : (uint) next);
            }
            else if (stableTicks < 0)
            {
                cache.RebuildBlocked = true;
                cache.RebuildAfterTick = new GameTick(uint.MaxValue);
            }
            else
            {
                cache.RebuildBlocked = false;
                var stableTarget = (ulong) baseTick.Value + (uint) Math.Max(1, stableTicks);
                var cooldownTarget = 0UL;
                if (cooldownTicks > 0 && cache.HasBuiltTick && curTick >= cache.LastBuildTick)
                    cooldownTarget = (ulong) cache.LastBuildTick.Value + (uint) cooldownTicks;

                var target = Math.Max(stableTarget, cooldownTarget);
                cache.RebuildAfterTick = new GameTick(target >= uint.MaxValue ? uint.MaxValue : (uint) target);
            }
        }

        if (cache.RebuildBlocked || curTick < cache.RebuildAfterTick)
            return true;

        cache.PendingVersion = -1;
        cache.RebuildBlocked = false;
        return false;
    }

    private bool RebuildFixturesCacheLocked(
        FlatBvhCache<FixtureProxy> cache,
        B2DynamicTree<FixtureProxy> tree,
        bool native,
        long targetVersion)
    {
        if (DeferRebuild(cache, targetVersion, tree.ProxyCount))
            return false;

        cache.PendingVersion = -1;
        cache.RebuildBlocked = false;
        cache.BuiltVersion = -1;
        cache.Tree = tree;
        cache.BuiltNative = native;
        FillFixtureLeaves(cache, tree);

        if (native)
        {
            if (!BuildNative(cache))
                return false;
            Interlocked.Increment(ref _nativeBuilds);
        }
        else
        {
            BuildCSharp(cache);
            Interlocked.Increment(ref _csharpBuilds);
        }

        cache.BuiltVersion = targetVersion;
        cache.LastBuildTick = _timing.CurTick;
        cache.HasBuiltTick = true;
        Interlocked.Increment(ref _rebuilds);
        return true;
    }

    private bool TryAcquireUidCache(
        B2DynamicTree<EntityUid> tree,
        bool native,
        bool allowBuild,
        out FlatBvhCache<EntityUid>? cache)
    {
        cache = null;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var version = tree.MutationVersion;
            if (_uidCaches.TryGetValue(tree, out var existing))
            {
                existing.Lock.EnterReadLock();
                if (!existing.Disposed &&
                    existing.BuiltVersion == version &&
                    existing.BuiltNative == native &&
                    (!native || (_nativeLib != null && _nativeLib.IsLoaded)))
                {
                    cache = existing;
                    return true;
                }

                var wasDisposed = existing.Disposed;
                var curTick = _timing.CurTick;
                var policyGen = Volatile.Read(ref _policyGeneration);
                var pending = existing.PendingVersion == version &&
                              existing.PendingPolicyGeneration == policyGen &&
                              (existing.RebuildBlocked || (curTick >= existing.PendingTick && curTick < existing.RebuildAfterTick));
                existing.Lock.ExitReadLock();
                if (pending && !wasDisposed)
                    return false;

                if (wasDisposed)
                {
                    _uidCaches.TryRemove(new KeyValuePair<B2DynamicTree<EntityUid>, FlatBvhCache<EntityUid>>(tree, existing));
                    if (!allowBuild)
                        return false;
                    continue;
                }
            }

            if (!allowBuild)
                return false;

            if (native && !EnsureNativeLibrary())
                return false;

            var candidate = _uidCaches.GetOrAdd(tree, static _ => new FlatBvhCache<EntityUid>());
            candidate.Lock.EnterWriteLock();
            var needsRetry = false;
            var buildOk = false;
            try
            {
                if (candidate.Disposed)
                {
                    _uidCaches.TryRemove(new KeyValuePair<B2DynamicTree<EntityUid>, FlatBvhCache<EntityUid>>(tree, candidate));
                    needsRetry = true;
                }
                else
                {
                    var targetVersion = tree.MutationVersion;
                    if (candidate.BuiltVersion == targetVersion &&
                        candidate.BuiltNative == native &&
                        (!native || (_nativeLib != null && _nativeLib.IsLoaded)))
                    {
                        buildOk = true;
                    }
                    else
                    {
                        buildOk = RebuildUidCacheLocked(candidate, tree, native, targetVersion);
                    }
                }
            }
            finally
            {
                candidate.Lock.ExitWriteLock();
            }

            if (needsRetry)
                continue;

            if (!buildOk)
                return false;

            candidate.Lock.EnterReadLock();
            if (!candidate.Disposed &&
                candidate.BuiltVersion == tree.MutationVersion &&
                candidate.BuiltNative == native &&
                (!native || (_nativeLib != null && _nativeLib.IsLoaded)))
            {
                cache = candidate;
                return true;
            }

            candidate.Lock.ExitReadLock();
        }

        return false;
    }

    private bool RebuildUidCacheLocked(
        FlatBvhCache<EntityUid> cache,
        B2DynamicTree<EntityUid> tree,
        bool native,
        long targetVersion)
    {
        if (DeferRebuild(cache, targetVersion, tree.ProxyCount))
            return false;

        cache.PendingVersion = -1;
        cache.RebuildBlocked = false;
        cache.BuiltVersion = -1;
        cache.Tree = tree;
        cache.BuiltNative = native;
        FillUidLeaves(cache, tree);

        if (native)
        {
            if (!BuildNative(cache))
                return false;
            Interlocked.Increment(ref _nativeBuilds);
        }
        else
        {
            BuildCSharp(cache);
            Interlocked.Increment(ref _csharpBuilds);
        }

        cache.BuiltVersion = targetVersion;
        cache.LastBuildTick = _timing.CurTick;
        cache.HasBuiltTick = true;
        Interlocked.Increment(ref _rebuilds);
        return true;
    }

    private struct FixtureLeafFillState
    {
        public FixtureProxy[] Leaves;
        public float[] MinX;
        public float[] MinY;
        public float[] MaxX;
        public float[] MaxY;
        public uint[] Payloads;
        public uint[] Layers;
        public uint[] Masks;
        public byte[] Flags;
        public uint[] EntityIds;
        public int Index;
    }

    private struct UidLeafFillState
    {
        public EntityUid[] Leaves;
        public float[] MinX;
        public float[] MinY;
        public float[] MaxX;
        public float[] MaxY;
        public uint[] Payloads;
        public uint[] Layers;
        public uint[] Masks;
        public byte[] Flags;
        public uint[] EntityIds;
        public int Index;
    }

    private static readonly B2DynamicTree<FixtureProxy>.LeafCallback<FixtureLeafFillState> FillFixtureLeafCallback =
        FillFixtureLeaf;

    private static readonly B2DynamicTree<EntityUid>.LeafCallback<UidLeafFillState> FillUidLeafCallback =
        FillUidLeaf;

    private static void FillFixtureLeaf(
        ref FixtureLeafFillState state,
        DynamicTree.Proxy proxy,
        in Box2 aabb,
        in FixtureProxy userData)
    {
        var i = state.Index++;
        state.Leaves[i] = userData;
        state.MinX[i] = aabb.Left;
        state.MinY[i] = aabb.Bottom;
        state.MaxX[i] = aabb.Right;
        state.MaxY[i] = aabb.Top;
        state.Payloads[i] = (uint) i;
        state.Layers[i] = (uint) userData.Fixture.CollisionLayer;
        state.Masks[i] = (uint) userData.Fixture.CollisionMask;
        state.Flags[i] = userData.Fixture.Hard ? PhysicsCoreAbi.LeafFlagHard : (byte) 0;
        state.EntityIds[i] = (uint) userData.Entity.Id;
    }

    private static void FillUidLeaf(
        ref UidLeafFillState state,
        DynamicTree.Proxy proxy,
        in Box2 aabb,
        in EntityUid userData)
    {
        var i = state.Index++;
        state.Leaves[i] = userData;
        state.MinX[i] = aabb.Left;
        state.MinY[i] = aabb.Bottom;
        state.MaxX[i] = aabb.Right;
        state.MaxY[i] = aabb.Top;
        state.Payloads[i] = (uint) i;
        state.Layers[i] = 0;
        state.Masks[i] = 0;
        state.Flags[i] = 0;
        state.EntityIds[i] = (uint) userData.Id;
    }

    private static void FillFixtureLeaves(FlatBvhCache<FixtureProxy> cache, B2DynamicTree<FixtureProxy> tree)
    {
        var leafCount = tree.ProxyCount;
        cache.EnsureCapacity(leafCount);

        var state = new FixtureLeafFillState
        {
            Leaves = cache.Leaves,
            MinX = cache.LeafMinX.Items,
            MinY = cache.LeafMinY.Items,
            MaxX = cache.LeafMaxX.Items,
            MaxY = cache.LeafMaxY.Items,
            Payloads = cache.LeafPayloadIds.Items,
            Layers = cache.LeafLayers.Items,
            Masks = cache.LeafMasks.Items,
            Flags = cache.LeafFlags.Items,
            EntityIds = cache.LeafEntityIds.Items,
            Index = 0,
        };

        tree.ForEachLeaf(ref state, FillFixtureLeafCallback);
        cache.LeafCount = state.Index;
    }

    private static void FillUidLeaves(FlatBvhCache<EntityUid> cache, B2DynamicTree<EntityUid> tree)
    {
        var leafCount = tree.ProxyCount;
        cache.EnsureCapacity(leafCount);

        var state = new UidLeafFillState
        {
            Leaves = cache.Leaves,
            MinX = cache.LeafMinX.Items,
            MinY = cache.LeafMinY.Items,
            MaxX = cache.LeafMaxX.Items,
            MaxY = cache.LeafMaxY.Items,
            Payloads = cache.LeafPayloadIds.Items,
            Layers = cache.LeafLayers.Items,
            Masks = cache.LeafMasks.Items,
            Flags = cache.LeafFlags.Items,
            EntityIds = cache.LeafEntityIds.Items,
            Index = 0,
        };

        tree.ForEachLeaf(ref state, FillUidLeafCallback);
        cache.LeafCount = state.Index;
    }

    private bool BuildNative<TLeaf>(FlatBvhCache<TLeaf> cache)
    {
        var lib = _nativeLib;
        if (lib == null)
        {
            Interlocked.Increment(ref _fallbacks);
            return false;
        }

        var leafCount = cache.LeafCount;
        if (leafCount == 0)
        {
            cache.NodeCount = 0;
            return true;
        }

        cache.OutNodeCount.Items[0] = 0;
        var args = new RawBvhBuildArgs
        {
            LeafMinXPtr = cache.LeafMinX.Ptr,
            LeafMinYPtr = cache.LeafMinY.Ptr,
            LeafMaxXPtr = cache.LeafMaxX.Ptr,
            LeafMaxYPtr = cache.LeafMaxY.Ptr,
            LeafPayloadIdsPtr = cache.LeafPayloadIds.Ptr,
            LeafLayersPtr = cache.LeafLayers.Ptr,
            LeafMasksPtr = cache.LeafMasks.Ptr,
            LeafFlagsPtr = cache.LeafFlags.Ptr,
            ScratchIndicesPtr = cache.ScratchIndices.Ptr,
            ScratchCentroidsXPtr = cache.ScratchCentroidsX.Ptr,
            ScratchCentroidsYPtr = cache.ScratchCentroidsY.Ptr,
            OutNodesPtr = cache.Nodes.Ptr,
            OutNodeCountPtr = cache.OutNodeCount.Ptr,
            LeafCount = (uint) leafCount,
            NodeCap = (uint) cache.Nodes.Capacity,
        };

        var status = lib.BvhBuild(ref args);
        if (status != PhysicsCoreAbi.StatusOk)
        {
            cache.NodeCount = 0;
            Interlocked.Increment(ref _fallbacks);
            return false;
        }

        var nodeCount = (int) cache.OutNodeCount.Items[0];
        if (nodeCount != 2 * leafCount - 1)
        {
            cache.NodeCount = 0;
            Interlocked.Increment(ref _fallbacks);
            return false;
        }

        cache.NodeCount = nodeCount;
        return true;
    }

    private static float MinF(float a, float b) => a < b ? a : b;

    private static float MaxF(float a, float b) => a > b ? a : b;

    private static int CentroidBin(float c, float cmin, float extent)
    {
        var rel = c - cmin;
        var scaled = (rel / extent) * 8.0f;
        var b = MathF.Floor(scaled);
        if (!(b > 0f))
            return 0;
        if (b >= 7f)
            return 7;
        return (int) b;
    }

    private static int SplitRange<TLeaf>(FlatBvhCache<TLeaf> cache, int start, int count, int depth)
    {
        var indices = cache.ScratchIndices.Items;
        var centroidsX = cache.ScratchCentroidsX.Items;
        var centroidsY = cache.ScratchCentroidsY.Items;
        var leafMinX = cache.LeafMinX.Items;
        var leafMinY = cache.LeafMinY.Items;
        var leafMaxX = cache.LeafMaxX.Items;
        var leafMaxY = cache.LeafMaxY.Items;

        var firstId = (int) indices[start];
        var cminX = centroidsX[firstId];
        var cmaxX = cminX;
        var cminY = centroidsY[firstId];
        var cmaxY = cminY;

        for (var p = 1; p < count; p++)
        {
            var id = (int) indices[start + p];
            var cx = centroidsX[id];
            var cy = centroidsY[id];
            cminX = MinF(cminX, cx);
            cmaxX = MaxF(cmaxX, cx);
            cminY = MinF(cminY, cy);
            cmaxY = MaxF(cmaxY, cy);
        }

        var extX = cmaxX - cminX;
        var extY = cmaxY - cminY;
        var useX = extX >= extY;
        var extent = useX ? extX : extY;

        if (depth >= 30 || !(extent > 0.0f))
            return count / 2;

        var cminAxis = useX ? cminX : cminY;
        const float negMax = 0.0f - float.MaxValue;

        Span<int> binCount = stackalloc int[8];
        Span<float> binMinX = stackalloc float[8];
        Span<float> binMinY = stackalloc float[8];
        Span<float> binMaxX = stackalloc float[8];
        Span<float> binMaxY = stackalloc float[8];
        for (var b = 0; b < 8; b++)
        {
            binCount[b] = 0;
            binMinX[b] = float.MaxValue;
            binMinY[b] = float.MaxValue;
            binMaxX[b] = negMax;
            binMaxY[b] = negMax;
        }

        for (var i = 0; i < count; i++)
        {
            var id = (int) indices[start + i];
            var c = useX ? centroidsX[id] : centroidsY[id];
            var b = CentroidBin(c, cminAxis, extent);
            binCount[b] = binCount[b] + 1;
            binMinX[b] = MinF(binMinX[b], leafMinX[id]);
            binMinY[b] = MinF(binMinY[b], leafMinY[id]);
            binMaxX[b] = MaxF(binMaxX[b], leafMaxX[id]);
            binMaxY[b] = MaxF(binMaxY[b], leafMaxY[id]);
        }

        var bestK = 0;
        var bestCost = float.MaxValue;
        for (var k = 1; k < 8; k++)
        {
            var lc = 0;
            var rc = 0;
            var lminX = float.MaxValue;
            var lminY = float.MaxValue;
            var lmaxX = negMax;
            var lmaxY = negMax;
            var rminX = float.MaxValue;
            var rminY = float.MaxValue;
            var rmaxX = negMax;
            var rmaxY = negMax;

            for (var b = 0; b < 8; b++)
            {
                var cnt = binCount[b];
                if (b < k)
                {
                    lc += cnt;
                    if (cnt > 0)
                    {
                        lminX = MinF(lminX, binMinX[b]);
                        lminY = MinF(lminY, binMinY[b]);
                        lmaxX = MaxF(lmaxX, binMaxX[b]);
                        lmaxY = MaxF(lmaxY, binMaxY[b]);
                    }
                }
                else
                {
                    rc += cnt;
                    if (cnt > 0)
                    {
                        rminX = MinF(rminX, binMinX[b]);
                        rminY = MinF(rminY, binMinY[b]);
                        rmaxX = MaxF(rmaxX, binMaxX[b]);
                        rmaxY = MaxF(rmaxY, binMaxY[b]);
                    }
                }
            }

            if (lc > 0 && rc > 0)
            {
                var lper = (lmaxX - lminX) + (lmaxY - lminY);
                var rper = (rmaxX - rminX) + (rmaxY - rminY);
                var cost = lper * lc + rper * rc;
                if (cost < bestCost)
                {
                    bestCost = cost;
                    bestK = k;
                }
            }
        }

        if (bestK == 0)
            return count / 2;

        var lo = 0;
        var hi = count;
        var leftCount = 0;
        while (lo < hi)
        {
            var id = indices[start + lo];
            var c = useX ? centroidsX[id] : centroidsY[id];
            var b = CentroidBin(c, cminAxis, extent);
            if (b < bestK)
            {
                leftCount++;
                lo++;
            }
            else
            {
                hi--;
                var other = indices[start + hi];
                indices[start + hi] = id;
                indices[start + lo] = other;
            }
        }

        if (leftCount == 0 || leftCount >= count)
            return count / 2;
        return leftCount;
    }

    private static void BuildCSharp<TLeaf>(FlatBvhCache<TLeaf> cache)
    {
        var leafCount = cache.LeafCount;
        if (leafCount == 0)
        {
            cache.NodeCount = 0;
            return;
        }

        var nodeCount = 2 * leafCount - 1;
        var nodes = cache.Nodes.Items;
        var indices = cache.ScratchIndices.Items;
        var centroidsX = cache.ScratchCentroidsX.Items;
        var centroidsY = cache.ScratchCentroidsY.Items;
        var minX = cache.LeafMinX.Items;
        var minY = cache.LeafMinY.Items;
        var maxX = cache.LeafMaxX.Items;
        var maxY = cache.LeafMaxY.Items;
        var payloads = cache.LeafPayloadIds.Items;
        var layers = cache.LeafLayers.Items;
        var masks = cache.LeafMasks.Items;
        var flags = cache.LeafFlags.Items;

        for (var i = 0; i < leafCount; i++)
        {
            indices[i] = (uint) i;
            centroidsX[i] = (minX[i] + maxX[i]) * 0.5f;
            centroidsY[i] = (minY[i] + maxY[i]) * 0.5f;
        }

        Span<int> stackStart = stackalloc int[64];
        Span<int> stackCount = stackalloc int[64];
        Span<int> stackNode = stackalloc int[64];
        Span<int> stackDepth = stackalloc int[64];
        var sp = 1;
        stackStart[0] = 0;
        stackCount[0] = leafCount;
        stackNode[0] = 0;
        stackDepth[0] = 0;

        while (sp > 0)
        {
            sp--;
            var start = stackStart[sp];
            var count = stackCount[sp];
            var nodeIdx = stackNode[sp];
            var depth = stackDepth[sp];

            if (count == 1)
            {
                var leafId = (int) indices[start];
                var hard = (flags[leafId] & PhysicsCoreAbi.LeafFlagHard) != 0;
                var leafTag = hard
                    ? PhysicsCoreAbi.TagLeaf | PhysicsCoreAbi.TagHasHard
                    : PhysicsCoreAbi.TagLeaf;
                nodes[nodeIdx] = new BvhNode
                {
                    MinX = minX[leafId],
                    MinY = minY[leafId],
                    MaxX = maxX[leafId],
                    MaxY = maxY[leafId],
                    RightOrLeaf = payloads[leafId],
                    Tag = leafTag,
                    Layer = layers[leafId],
                    Mask = masks[leafId],
                };
            }
            else
            {
                var leftCount = SplitRange(cache, start, count, depth);
                var rightIdx = nodeIdx + 2 * leftCount;
                nodes[nodeIdx] = new BvhNode
                {
                    MinX = 0.0f,
                    MinY = 0.0f,
                    MaxX = 0.0f,
                    MaxY = 0.0f,
                    RightOrLeaf = (uint) rightIdx,
                    Tag = 0,
                    Layer = 0,
                    Mask = 0,
                };

                if (sp + 2 <= 64)
                {
                    stackStart[sp] = start + leftCount;
                    stackCount[sp] = count - leftCount;
                    stackNode[sp] = rightIdx;
                    stackDepth[sp] = depth + 1;
                    sp++;

                    stackStart[sp] = start;
                    stackCount[sp] = leftCount;
                    stackNode[sp] = nodeIdx + 1;
                    stackDepth[sp] = depth + 1;
                    sp++;
                }
            }
        }

        for (var j = nodeCount - 1; j >= 0; j--)
        {
            var node = nodes[j];
            if ((node.Tag & PhysicsCoreAbi.TagLeaf) != 0)
                continue;

            var left = nodes[j + 1];
            var right = nodes[node.RightOrLeaf];
            nodes[j] = new BvhNode
            {
                MinX = MinF(left.MinX, right.MinX),
                MinY = MinF(left.MinY, right.MinY),
                MaxX = MaxF(left.MaxX, right.MaxX),
                MaxY = MaxF(left.MaxY, right.MaxY),
                RightOrLeaf = node.RightOrLeaf,
                Tag = ((left.Tag | right.Tag) & PhysicsCoreAbi.TagHasHard) != 0
                    ? PhysicsCoreAbi.TagHasHard
                    : 0,
                Layer = left.Layer | right.Layer,
                Mask = left.Mask | right.Mask,
            };
        }

        cache.NodeCount = nodeCount;
    }

    private static int QueryFlatOneCount<TLeaf>(
        FlatBvhCache<TLeaf> cache,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        uint filterMode,
        uint[]? outQuery,
        uint[] outPayload,
        int outOffset,
        int writeLimit,
        uint qi)
    {
        if (cache.NodeCount == 0)
            return 0;

        var nodes = cache.Nodes.Items;
        var leafEntityIds = cache.LeafEntityIds.Items;
        Span<uint> stack = stackalloc uint[64];
        var sp = 1;
        stack[0] = 0;
        var matches = 0;
        var written = 0;

        var qMinX = aabb.Left;
        var qMinY = aabb.Bottom;
        var qMaxX = aabb.Right;
        var qMaxY = aabb.Top;
        var nodeCount = cache.NodeCount;

        while (sp > 0)
        {
            var idx = stack[--sp];
            if (idx >= nodeCount)
                continue;

            var node = nodes[idx];
            var overlap = node.MinX <= qMaxX &&
                          node.MaxX >= qMinX &&
                          node.MinY <= qMaxY &&
                          node.MaxY >= qMinY;
            if (!overlap)
                continue;

            bool filterOk;
            if (filterMode == PhysicsCoreAbi.FilterHardOnly)
            {
                filterOk = (node.Tag & PhysicsCoreAbi.TagHasHard) != 0;
            }
            else if (filterMode == PhysicsCoreAbi.FilterShouldCollide)
            {
                filterOk = ((qMask & node.Layer) != 0) || ((qLayer & node.Mask) != 0);
            }
            else
            {
                filterOk = true;
            }

            if (!filterOk)
                continue;

            if ((node.Tag & PhysicsCoreAbi.TagLeaf) != 0)
            {
                var payload = node.RightOrLeaf;
                var skip = filterMode == PhysicsCoreAbi.FilterShouldCollide &&
                           qEntityId != 0 &&
                           leafEntityIds[payload] == qEntityId;
                if (skip)
                    continue;

                if (written < writeLimit)
                {
                    outPayload[outOffset + written] = payload;
                    if (outQuery != null)
                        outQuery[outOffset + written] = qi;
                    written++;
                }

                matches++;
            }
            else
            {
                var left = idx + 1;
                var right = node.RightOrLeaf;
                if (sp + 2 <= 64)
                {
                    stack[sp++] = right;
                    stack[sp++] = left;
                }
            }
        }

        return matches;
    }

    private bool RunSingleQuery<TLeaf>(
        FlatBvhCache<TLeaf> cache,
        QueryFrame frame,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        uint filterMode,
        bool native,
        out int count)
    {
        count = 0;
        if (cache.NodeCount == 0)
            return true;

        if (native)
        {
            var lib = _nativeLib;
            if (lib == null || !lib.IsLoaded)
            {
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            return RunWorkerNativeQueryCore(lib, cache, frame, aabb, qLayer, qMask, qEntityId, filterMode, out count);
        }

        count = RunWorkerCSharpQuery(cache, frame, aabb, qLayer, qMask, qEntityId, filterMode);
        return true;
    }

    public void PrepareStaticTree(B2DynamicTree<FixtureProxy> tree)
    {
        var mode = _mode;
        if (mode != 1 && mode != 2 && mode != 3)
            return;

        if (TryAcquireFixturesCache(tree, mode != 3, allowBuild: true, out var cache) && cache != null)
        {
            _lastPreparedTree = tree;
            _lastPreparedCache = cache;
            cache.Lock.ExitReadLock();
        }
    }

    public bool QueryStaticTree<TState>(
        EntityUid broadphaseUid,
        B2DynamicTree<FixtureProxy> tree,
        Box2 aabb,
        bool sensors,
        ref TState state,
        NativeFixtureQueryCallback<TState> callback)
    {
        var mode = _mode;
        if (mode != 1 && mode != 2 && mode != 3)
            return false;

        var native = mode != 3;
        if (!TryAcquireFixturesCache(tree, native, allowBuild: true, out var cache) || cache == null)
            return false;

        var lockHeld = true;
        var scratch = _workerScratch.Value!;
        var frame = scratch.AcquireFrame();
        try
        {
            if (cache.NodeCount == 0)
                return true;

            if (mode == 1)
                return RunFixtureShadow(tree, cache, frame, aabb, sensors, ref state, callback, ref lockHeld);

            var filterMode = sensors ? PhysicsCoreAbi.FilterNone : PhysicsCoreAbi.FilterHardOnly;
            if (!RunSingleQuery(cache, frame, aabb, 0, 0, 0, filterMode, native, out var count))
                return false;

            frame.EnsureFixtureResultCapacity(count);
            var payloads = frame.Output.Items;
            var leaves = cache.Leaves;
            var results = frame.FixtureResults;
            for (var i = 0; i < count; i++)
                results[i] = leaves[payloads[i]];

            lockHeld = false;
            cache.Lock.ExitReadLock();

            if (native)
            {
                Interlocked.Increment(ref _nativeSingleQueries);
                Interlocked.Increment(ref _singleQueries);
            }
            else
            {
                Interlocked.Increment(ref _csharpSingleQueries);
                Interlocked.Increment(ref _singleQueries);
            }

            try
            {
                for (var i = 0; i < count; i++)
                {
                    var value = results[i];
                    if (!callback(ref state, in value))
                        break;
                }
            }
            finally
            {
                if (count > 0)
                    Array.Clear(results, 0, count);
            }

            return true;
        }
        finally
        {
            if (lockHeld)
                cache.Lock.ExitReadLock();
            scratch.ReleaseFrame();
        }
    }

    public bool QueryStaticTreeForContact<TState>(
        B2DynamicTree<FixtureProxy> tree,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        ref TState state,
        NativeFixtureQueryCallback<TState> callback)
    {
        var mode = _mode;
        if (mode != 1 && mode != 2 && mode != 3)
            return false;

        var native = mode != 3;
        FlatBvhCache<FixtureProxy>? cache;
        if (ReferenceEquals(tree, _lastPreparedTree))
            cache = _lastPreparedCache;
        else
            _fixtureCaches.TryGetValue(tree, out cache);

        if (cache == null ||
            cache.Disposed ||
            cache.BuiltVersion != tree.MutationVersion ||
            cache.BuiltNative != native ||
            (native && (_nativeLib == null || !_nativeLib.IsLoaded)))
        {
            return false;
        }

        var frame = _workerScratch.Value!.ContactFrame;
        if (frame.Output.Capacity == 0)
            frame.Output.EnsureCapacity(64);
        if (frame.Count.Capacity == 0)
            frame.Count.EnsureCapacity(1);

        if (mode == 1)
        {
            return RunContactShadow(tree, cache, frame, aabb, qLayer, qMask, qEntityId,
                ref state, callback);
        }

        const uint filterMode = PhysicsCoreAbi.FilterShouldCollide;
        int count;
        if (native)
        {
            var lib = _nativeLib;
            if (lib == null || !lib.IsLoaded)
                return false;

            if (!RunWorkerNativeQuery(lib, cache, frame, aabb, qLayer, qMask, qEntityId, filterMode,
                    out count))
            {
                return false;
            }

            Interlocked.Increment(ref _nativeContactQueries);
        }
        else
        {
            count = RunWorkerCSharpQuery(cache, frame, aabb, qLayer, qMask, qEntityId, filterMode);
            Interlocked.Increment(ref _csharpContactQueries);
        }


        var payloads = frame.Output.Items;
        var leaves = cache.Leaves;
        var leafCount = (uint) cache.LeafCount;
        for (var i = 0; i < count; i++)
        {
            var payload = (int) payloads[i];
            if ((uint) payload >= leafCount)
                continue;
            var value = leaves[payload];
            if (!callback(ref state, in value))
                break;
        }

        return true;
    }

    private bool RunContactShadow<TState>(
        B2DynamicTree<FixtureProxy> tree,
        FlatBvhCache<FixtureProxy> cache,
        QueryFrame frame,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        ref TState state,
        NativeFixtureQueryCallback<TState> callback)
    {
        var lib = _nativeLib;
        if (lib == null || !lib.IsLoaded)
            return false;

        if (!RunWorkerNativeQuery(lib, cache, frame, aabb, qLayer, qMask, qEntityId,
                PhysicsCoreAbi.FilterShouldCollide, out var nativeCount))
        {
            return false;
        }

        Interlocked.Increment(ref _nativeContactQueries);

        try
        {
            frame.ShadowNative.Clear();
            var nativePayloads = frame.Output.Items;
            var leaves = cache.Leaves;
            var leafCount = (uint) cache.LeafCount;
            for (var i = 0; i < nativeCount; i++)
            {
                var payload = (int) nativePayloads[i];
                if ((uint) payload < leafCount)
                    frame.ShadowNative.Add(leaves[payload]);
            }

            frame.ShadowBaseline.Clear();
            frame.ShadowBaselineOrder.Clear();
            frame.ShadowLayer = qLayer;
            frame.ShadowMask = qMask;
            frame.ShadowEntityId = qEntityId;
            tree.Query(aabb, uint.MaxValue, frame.ContactShadowTreeCallback);

            Interlocked.Increment(ref _shadowChecks);
            if (frame.ShadowBaseline.Count != frame.ShadowNative.Count ||
                !frame.ShadowBaseline.SetEquals(frame.ShadowNative))
            {
                Interlocked.Increment(ref _shadowMismatches);
                if (!_shadowMismatchLogged)
                {
                    _shadowMismatchLogged = true;
                    _sawmill.Warning("Physics broadphase shadow mismatch on StaticTree contact query.");
                }
            }

            var baselineOrder = frame.ShadowBaselineOrder;
            for (var i = 0; i < baselineOrder.Count; i++)
            {
                var value = baselineOrder[i];
                if (!callback(ref state, in value))
                    break;
            }

            return true;
        }
        finally
        {
            frame.ShadowNative.Clear();
            frame.ShadowBaseline.Clear();
            frame.ShadowBaselineOrder.Clear();
        }
    }

    public bool QueryStaticSundriesTree<TState>(
        EntityUid broadphaseUid,
        B2DynamicTree<EntityUid> tree,
        Box2 aabb,
        ref TState state,
        NativeUidQueryCallback<TState> callback)
    {
        var mode = _mode;
        if (mode != 1 && mode != 2 && mode != 3)
            return false;

        var native = mode != 3;
        if (!TryAcquireUidCache(tree, native, allowBuild: true, out var cache) || cache == null)
            return false;

        var lockHeld = true;
        var scratch = _workerScratch.Value!;
        var frame = scratch.AcquireFrame();
        try
        {
            if (cache.NodeCount == 0)
                return true;

            if (mode == 1)
                return RunUidShadow(tree, cache, frame, aabb, ref state, callback, ref lockHeld);

            if (!RunSingleQuery(cache, frame, aabb, 0, 0, 0, PhysicsCoreAbi.FilterNone, native, out var count))
                return false;

            frame.EnsureUidResultCapacity(count);
            var payloads = frame.Output.Items;
            var leaves = cache.Leaves;
            var results = frame.UidResults;
            for (var i = 0; i < count; i++)
                results[i] = leaves[payloads[i]];

            lockHeld = false;
            cache.Lock.ExitReadLock();

            if (native)
            {
                Interlocked.Increment(ref _nativeSingleQueries);
                Interlocked.Increment(ref _singleQueries);
            }
            else
            {
                Interlocked.Increment(ref _csharpSingleQueries);
                Interlocked.Increment(ref _singleQueries);
            }

            for (var i = 0; i < count; i++)
            {
                var value = results[i];
                if (!callback(ref state, in value))
                    break;
            }

            return true;
        }
        finally
        {
            if (lockHeld)
                cache.Lock.ExitReadLock();
            scratch.ReleaseFrame();
        }
    }

    private sealed class FixtureShadowState<TState>
    {
        public TState State = default!;
        public NativeFixtureQueryCallback<TState> Callback = default!;
        public B2DynamicTree<FixtureProxy> Tree = default!;
    }

    private bool RunFixtureShadow<TState>(
        B2DynamicTree<FixtureProxy> tree,
        FlatBvhCache<FixtureProxy> cache,
        QueryFrame frame,
        Box2 aabb,
        bool sensors,
        ref TState state,
        NativeFixtureQueryCallback<TState> callback,
        ref bool lockHeld)
    {
        var filterMode = sensors ? PhysicsCoreAbi.FilterNone : PhysicsCoreAbi.FilterHardOnly;
        if (!RunSingleQuery(cache, frame, aabb, 0, 0, 0, filterMode, true, out var nativeCount))
            return false;

        Interlocked.Increment(ref _nativeSingleQueries);
        Interlocked.Increment(ref _singleQueries);

        try
        {
            frame.ShadowNative.Clear();
            var nativePayloads = frame.Output.Items;
            var leaves = cache.Leaves;
            for (var i = 0; i < nativeCount; i++)
                frame.ShadowNative.Add(leaves[nativePayloads[i]]);

            lockHeld = false;
            cache.Lock.ExitReadLock();

            frame.ShadowBaseline.Clear();
            var baselineState = new FixtureShadowState<TState>
            {
                State = state,
                Callback = callback,
                Tree = tree,
            };

            tree.Query(aabb, uint.MaxValue, (proxyId, userData) =>
            {
                if (!sensors && !userData.Fixture.Hard)
                    return true;
                frame.ShadowBaseline.Add(userData);
                return baselineState.Callback(ref baselineState.State, in userData);
            });

            state = baselineState.State;
            Interlocked.Increment(ref _shadowChecks);
            if (frame.ShadowBaseline.Count != frame.ShadowNative.Count ||
                !frame.ShadowBaseline.SetEquals(frame.ShadowNative))
            {
                Interlocked.Increment(ref _shadowMismatches);
                if (!_shadowMismatchLogged)
                {
                    _shadowMismatchLogged = true;
                    _sawmill.Warning("Physics broadphase shadow mismatch on StaticTree query.");
                }
            }

            return true;
        }
        finally
        {
            frame.ShadowNative.Clear();
            frame.ShadowBaseline.Clear();
        }
    }

    private bool RunUidShadow<TState>(
        B2DynamicTree<EntityUid> tree,
        FlatBvhCache<EntityUid> cache,
        QueryFrame frame,
        Box2 aabb,
        ref TState state,
        NativeUidQueryCallback<TState> callback,
        ref bool lockHeld)
    {
        if (!RunSingleQuery(cache, frame, aabb, 0, 0, 0, PhysicsCoreAbi.FilterNone, true, out var nativeCount))
            return false;

        Interlocked.Increment(ref _nativeSingleQueries);
        Interlocked.Increment(ref _singleQueries);

        try
        {
            frame.ShadowUidNative.Clear();
            var nativePayloads = frame.Output.Items;
            var leaves = cache.Leaves;
            for (var i = 0; i < nativeCount; i++)
                frame.ShadowUidNative.Add(leaves[nativePayloads[i]]);

            lockHeld = false;
            cache.Lock.ExitReadLock();

            frame.ShadowUidBaseline.Clear();
            var baselineState = new UidShadowState<TState>
            {
                State = state,
                Callback = callback,
                Tree = tree,
            };

            tree.Query(aabb, uint.MaxValue, (proxyId, userData) =>
            {
                frame.ShadowUidBaseline.Add(userData);
                return baselineState.Callback(ref baselineState.State, in userData);
            });

            state = baselineState.State;
            Interlocked.Increment(ref _shadowChecks);
            if (frame.ShadowUidBaseline.Count != frame.ShadowUidNative.Count ||
                !frame.ShadowUidBaseline.SetEquals(frame.ShadowUidNative))
            {
                Interlocked.Increment(ref _shadowMismatches);
                if (!_shadowMismatchLogged)
                {
                    _shadowMismatchLogged = true;
                    _sawmill.Warning("Physics broadphase shadow mismatch on StaticSundriesTree query.");
                }
            }

            return true;
        }
        finally
        {
            frame.ShadowUidNative.Clear();
            frame.ShadowUidBaseline.Clear();
        }
    }

    private sealed class UidShadowState<TState>
    {
        public TState State = default!;
        public NativeUidQueryCallback<TState> Callback = default!;
        public B2DynamicTree<EntityUid> Tree = default!;
    }

    private sealed class BatchSliceScratch : IDisposable
    {
        public readonly PhysicsPinnedBuffer<uint> OutQueryIndices = new();
        public readonly PhysicsPinnedBuffer<uint> OutPayloadIds = new();
        public readonly PhysicsPinnedBuffer<uint> OutPairCount = new();
        public readonly List<(FixtureProxy ProxyA, FixtureProxy ProxyB)> Pairs = new();
        public readonly HashSet<FixtureProxy> BaselineSet = new();
        public readonly List<FixtureProxy> BaselinePairs = new();
        public readonly HashSet<FixtureProxy> NativeSet = new();
        public FixtureProxy CurrentProxy = default!;
        public readonly B2DynamicTree<FixtureProxy>.TreeQueryCallback TreeCallback;

        public BatchSliceScratch()
        {
            TreeCallback = OnTreeQuery;
        }

        private bool OnTreeQuery(DynamicTree.Proxy proxyId, FixtureProxy userData)
        {
            if (userData.Entity == CurrentProxy.Entity)
                return true;
            if (!SharedPhysicsSystem.ShouldCollide(CurrentProxy.Fixture, userData.Fixture))
                return true;

            BaselineSet.Add(userData);
            BaselinePairs.Add(userData);
            return true;
        }

        public void EnsureInitial()
        {
            if (OutQueryIndices.Capacity == 0)
                EnsurePairCapacity(64);
            OutPairCount.EnsureCapacity(1);
        }

        public void EnsurePairCapacity(int capacity)
        {
            OutQueryIndices.EnsureCapacity(capacity);
            OutPayloadIds.EnsureCapacity(capacity);
        }

        public void Dispose()
        {
            OutQueryIndices.Dispose();
            OutPayloadIds.Dispose();
            OutPairCount.Dispose();
            Pairs.Clear();
            BaselineSet.Clear();
            BaselinePairs.Clear();
            NativeSet.Clear();
            CurrentProxy = default!;
        }
    }

    private sealed class StaticBatchJob : IParallelRobustJob
    {
        public PhysicsNativeBroadphase Owner = default!;
        public FlatBvhCache<FixtureProxy> Cache = default!;
        public B2DynamicTree<FixtureProxy> Tree = default!;
        public List<StaticBatchQuery> Queries = default!;
        public int SliceSize = 1;
        public int Mode;
        public int Failed;

        public int BatchSize => SliceSize;

        public void Execute(int index)
        {
            ExecuteRange(index, index + 1);
        }

        public void ExecuteRange(int startIndex, int endIndex)
        {
            var sliceIndex = SliceSize > 0 ? startIndex / SliceSize : 0;
            Owner.ExecuteStaticBatchSlice(this, sliceIndex, startIndex, endIndex);
        }
    }

    public bool QueryStaticBatch(
        EntityUid broadphaseUid,
        B2DynamicTree<FixtureProxy> tree,
        List<StaticBatchQuery> queries,
        List<(FixtureProxy ProxyA, FixtureProxy ProxyB)> output)
    {
        var mode = _mode;
        if (mode != 1 && mode != 2 && mode != 3)
            return false;
        if (queries.Count == 0)
            return true;

        var native = mode != 3;
        if (!TryAcquireFixturesCache(tree, native, allowBuild: true, out var cache) || cache == null)
            return false;

        try
        {
            var queryCount = queries.Count;
            _batchQMinX.EnsureCapacity(queryCount);
            _batchQMinY.EnsureCapacity(queryCount);
            _batchQMaxX.EnsureCapacity(queryCount);
            _batchQMaxY.EnsureCapacity(queryCount);
            _batchQLayers.EnsureCapacity(queryCount);
            _batchQMasks.EnsureCapacity(queryCount);
            _batchQEntityIds.EnsureCapacity(queryCount);

            var qMinX = _batchQMinX.Items;
            var qMinY = _batchQMinY.Items;
            var qMaxX = _batchQMaxX.Items;
            var qMaxY = _batchQMaxY.Items;
            var qLayers = _batchQLayers.Items;
            var qMasks = _batchQMasks.Items;
            var qEntityIds = _batchQEntityIds.Items;
            for (var i = 0; i < queryCount; i++)
            {
                var q = queries[i];
                qMinX[i] = q.Aabb.Left;
                qMinY[i] = q.Aabb.Bottom;
                qMaxX[i] = q.Aabb.Right;
                qMaxY[i] = q.Aabb.Top;
                qLayers[i] = q.Layer;
                qMasks[i] = q.Mask;
                qEntityIds[i] = q.EntityId;
            }

            var parallelCount = Math.Max(1, _parallel.ParallelProcessCount);
            var sliceSize = Math.Max(1, (queryCount + parallelCount - 1) / parallelCount);
            var sliceCount = (queryCount + sliceSize - 1) / sliceSize;

            while (_batchSlices.Count < sliceCount)
                _batchSlices.Add(new BatchSliceScratch());

            for (var i = 0; i < sliceCount; i++)
            {
                var slice = _batchSlices[i];
                slice.Pairs.Clear();
                slice.EnsureInitial();
            }

            var job = _batchJob;
            job.Owner = this;
            job.Cache = cache;
            job.Tree = tree;
            job.Queries = queries;
            job.SliceSize = sliceSize;
            job.Mode = mode;
            job.Failed = 0;

            _parallel.ProcessNow(job, queryCount);

            if (Volatile.Read(ref job.Failed) != 0)
            {
                for (var i = 0; i < sliceCount; i++)
                    _batchSlices[i].Pairs.Clear();
                Interlocked.Increment(ref _fallbacks);
                return false;
            }

            for (var i = 0; i < sliceCount; i++)
            {
                var slice = _batchSlices[i];
                for (var j = 0; j < slice.Pairs.Count; j++)
                    output.Add(slice.Pairs[j]);
            }

            Interlocked.Add(ref _batchQueries, queryCount);
            if (mode == 2)
            {
                Interlocked.Add(ref _nativeBatchQueries, queryCount);
            }
            else if (mode == 3)
            {
                Interlocked.Add(ref _csharpBatchQueries, queryCount);
            }
            else
            {
                Interlocked.Add(ref _nativeBatchQueries, queryCount);
            }

            return true;
        }
        finally
        {
            cache.Lock.ExitReadLock();
        }
    }

    private void ExecuteStaticBatchSlice(StaticBatchJob job, int sliceIndex, int start, int end)
    {
        if (Volatile.Read(ref job.Failed) != 0)
            return;

        if (sliceIndex < 0 || sliceIndex >= _batchSlices.Count)
        {
            Interlocked.Exchange(ref job.Failed, 1);
            return;
        }

        var scratch = _batchSlices[sliceIndex];
        scratch.Pairs.Clear();

        if (job.Mode == 1)
        {
            if (!ExecuteShadowBatchSlice(job, scratch, start, end))
                Interlocked.Exchange(ref job.Failed, 1);
            return;
        }

        var native = job.Mode == 2;
        int total;
        if (native)
        {
            total = RunNativeBatchSlice(job, scratch, start, end);
            if (total < 0)
            {
                Interlocked.Exchange(ref job.Failed, 1);
                return;
            }
        }
        else
        {
            total = RunCSharpBatchSlice(job.Cache, job.Queries, start, end, scratch);
            if (total > scratch.OutQueryIndices.Capacity)
            {
                scratch.EnsurePairCapacity(total);
                total = RunCSharpBatchSlice(job.Cache, job.Queries, start, end, scratch);
            }
            if (total < 0)
            {
                Interlocked.Exchange(ref job.Failed, 1);
                return;
            }
        }

        var outQuery = scratch.OutQueryIndices.Items;
        var outPayload = scratch.OutPayloadIds.Items;
        for (var i = 0; i < total; i++)
        {
            var qi = (int) outQuery[i];
            var payload = (int) outPayload[i];
            if (qi < 0 || qi >= job.Queries.Count || payload < 0 || payload >= job.Cache.LeafCount)
                continue;
            scratch.Pairs.Add((job.Queries[qi].Proxy, job.Cache.Leaves[payload]));
        }
    }

    private bool ExecuteShadowBatchSlice(StaticBatchJob job, BatchSliceScratch scratch, int start, int end)
    {
        var total = RunNativeBatchSlice(job, scratch, start, end);
        if (total < 0)
            return false;

        var outQuery = scratch.OutQueryIndices.Items;
        var outPayload = scratch.OutPayloadIds.Items;
        var queries = job.Queries;
        var cache = job.Cache;
        var pos = 0;

        for (var qi = start; qi < end; qi++)
        {
            var query = queries[qi];
            scratch.NativeSet.Clear();
            while (pos < total && (int) outQuery[pos] == qi)
            {
                var payload = (int) outPayload[pos];
                if (payload >= 0 && payload < cache.LeafCount)
                    scratch.NativeSet.Add(cache.Leaves[payload]);
                pos++;
            }

            scratch.BaselineSet.Clear();
            scratch.BaselinePairs.Clear();
            scratch.CurrentProxy = query.Proxy;
            job.Tree.Query(query.Aabb, uint.MaxValue, scratch.TreeCallback);

            Interlocked.Increment(ref _shadowChecks);
            if (scratch.BaselineSet.Count != scratch.NativeSet.Count ||
                !scratch.BaselineSet.SetEquals(scratch.NativeSet))
            {
                Interlocked.Increment(ref _shadowMismatches);
                if (!_shadowMismatchLogged)
                {
                    _shadowMismatchLogged = true;
                    _sawmill.Warning("Physics broadphase shadow mismatch on StaticTree batch query.");
                }
            }

            for (var i = 0; i < scratch.BaselinePairs.Count; i++)
                scratch.Pairs.Add((query.Proxy, scratch.BaselinePairs[i]));
        }

        if (pos != total)
        {
            Interlocked.Increment(ref _shadowMismatches);
            if (!_shadowMismatchLogged)
            {
                _shadowMismatchLogged = true;
                _sawmill.Warning("Physics broadphase shadow batch output contained unexpected query indices.");
            }
        }

        return true;
    }

    private int RunNativeBatchSlice(StaticBatchJob job, BatchSliceScratch scratch, int start, int end)
    {
        var lib = _nativeLib;
        if (lib == null)
            return -1;

        scratch.EnsureInitial();
        for (;;)
        {
            var cap = scratch.OutQueryIndices.Capacity;
            var args = new RawBvhBatchQueryArgs
            {
                NodesPtr = job.Cache.Nodes.Ptr,
                LeafEntityIdsPtr = job.Cache.LeafEntityIds.Ptr,
                QMinXPtr = _batchQMinX.Ptr,
                QMinYPtr = _batchQMinY.Ptr,
                QMaxXPtr = _batchQMaxX.Ptr,
                QMaxYPtr = _batchQMaxY.Ptr,
                QLayersPtr = _batchQLayers.Ptr,
                QMasksPtr = _batchQMasks.Ptr,
                QEntityIdsPtr = _batchQEntityIds.Ptr,
                OutQueryIndicesPtr = scratch.OutQueryIndices.Ptr,
                OutPayloadIdsPtr = scratch.OutPayloadIds.Ptr,
                OutPairCountPtr = scratch.OutPairCount.Ptr,
                QueryCount = (uint) job.Queries.Count,
                QueryStart = (uint) start,
                QueryEnd = (uint) end,
                NodeCount = (uint) job.Cache.NodeCount,
                FilterMode = PhysicsCoreAbi.FilterShouldCollide,
                OutCap = (uint) cap,
            };

            var status = lib.BvhQueryBatch(ref args);
            if (status is not (PhysicsCoreAbi.StatusOk or PhysicsCoreAbi.StatusOverflow) ||
                scratch.OutPairCount.Items[0] > (long) (end - start) * job.Cache.LeafCount)
                return -1;

            var total = (int) scratch.OutPairCount.Items[0];
            if (status == PhysicsCoreAbi.StatusOverflow && total > cap)
            {
                scratch.EnsurePairCapacity(total);
                continue;
            }

            if (status != PhysicsCoreAbi.StatusOk || total < 0 || total > cap)
                return -1;
            return total;
        }
    }

    private static int RunCSharpBatchSlice(
        FlatBvhCache<FixtureProxy> cache,
        List<StaticBatchQuery> queries,
        int start,
        int end,
        BatchSliceScratch scratch)
    {
        if (cache.NodeCount == 0)
            return 0;

        scratch.EnsureInitial();
        var cap = scratch.OutQueryIndices.Capacity;
        var outQuery = scratch.OutQueryIndices.Items;
        var outPayload = scratch.OutPayloadIds.Items;
        var written = 0;
        var total = 0;

        for (var qi = start; qi < end; qi++)
        {
            var q = queries[qi];
            var remaining = written < cap ? cap - written : 0;
            var matches = QueryFlatOneCount(cache, q.Aabb, q.Layer, q.Mask, q.EntityId,
                PhysicsCoreAbi.FilterShouldCollide, outQuery, outPayload, written, remaining, (uint) qi);
            total += matches;
            if (remaining > 0)
            {
                var add = matches < remaining ? matches : remaining;
                written += add;
            }
        }

        return total;
    }
}
