using System.Collections.Generic;
using Robust.Shared.GameObjects;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Dynamics;

namespace Robust.Shared.Physics;

internal delegate bool NativeFixtureQueryCallback<TState>(ref TState state, in FixtureProxy value);
internal delegate bool NativeUidQueryCallback<TState>(ref TState state, in EntityUid value);

internal readonly struct StaticBatchQuery
{
    internal readonly FixtureProxy Proxy;
    internal readonly Box2 Aabb;
    internal readonly uint Layer;
    internal readonly uint Mask;
    internal readonly uint EntityId;

    internal StaticBatchQuery(FixtureProxy proxy, Box2 aabb, uint layer, uint mask, uint entityId)
    {
        Proxy = proxy;
        Aabb = aabb;
        Layer = layer;
        Mask = mask;
        EntityId = entityId;
    }
}

internal interface IServerNativeBroadphase
{
    bool StaticBatchEnabled { get; }

    bool QueryStaticTree<TState>(
        EntityUid broadphaseUid,
        B2DynamicTree<FixtureProxy> tree,
        Box2 aabb,
        bool sensors,
        ref TState state,
        NativeFixtureQueryCallback<TState> callback);

    void PrepareStaticTree(B2DynamicTree<FixtureProxy> tree);

    bool QueryStaticTreeForContact<TState>(
        B2DynamicTree<FixtureProxy> tree,
        Box2 aabb,
        uint qLayer,
        uint qMask,
        uint qEntityId,
        ref TState state,
        NativeFixtureQueryCallback<TState> callback);

    bool QueryStaticSundriesTree<TState>(
        EntityUid broadphaseUid,
        B2DynamicTree<EntityUid> tree,
        Box2 aabb,
        ref TState state,
        NativeUidQueryCallback<TState> callback);

    bool QueryStaticBatch(
        EntityUid broadphaseUid,
        B2DynamicTree<FixtureProxy> tree,
        List<StaticBatchQuery> queries,
        List<(FixtureProxy ProxyA, FixtureProxy ProxyB)> output);

    void RemoveStaticTree(B2DynamicTree<FixtureProxy> tree);

    void RemoveStaticSundriesTree(B2DynamicTree<EntityUid> tree);
}
