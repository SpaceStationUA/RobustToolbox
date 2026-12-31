using System.Collections.Generic;
using System.Numerics;
using Robust.Shared.Maths;
using Robust.Shared.Physics.Dynamics;

namespace Robust.Shared.Physics.BroadPhase;

public sealed class DynamicTreeBroadPhase : IBroadPhase
{
    private readonly B2DynamicTree<FixtureProxy> _tree;

    private readonly DynamicTree<FixtureProxy>.ExtractAabbDelegate _extractAabb = ExtractAabbFunc;

    public DynamicTreeBroadPhase(int capacity, float aabbExtendSize = 1f / 32)
    {
        _tree = new B2DynamicTree<FixtureProxy>(aabbExtendSize, capacity: capacity);
    }

    public DynamicTreeBroadPhase(float aabbExtendSize = 1f / 32)
    {
        _tree = new B2DynamicTree<FixtureProxy>(aabbExtendSize);
    }

    private static Box2 ExtractAabbFunc(in FixtureProxy proxy)
    {
        return proxy.AABB;
    }

    public int Count => _tree.NodeCount;
    public B2DynamicTree<FixtureProxy> Tree => _tree;

    public Box2 GetFatAabb(DynamicTree.Proxy proxy)
    {
        return _tree.GetFatAabb(proxy) ?? _tree.GetUserData(proxy)!.AABB;
    }

    public DynamicTree.Proxy AddProxy(ref FixtureProxy proxy)
    {
        var proxyId = _tree.CreateProxy(proxy.AABB, uint.MaxValue, proxy);
        return proxyId;
    }

    public bool MoveProxy(DynamicTree.Proxy proxy, in Box2 aabb)
    {
        return _tree.MoveProxy(proxy, in aabb);
    }

    public void RemoveProxy(DynamicTree.Proxy proxy)
    {
        _tree.DestroyProxy(proxy);
    }

    public FixtureProxy? GetProxy(DynamicTree.Proxy proxy)
    {
        return _tree.GetUserData(proxy);
    }

    public void QueryAabb(DynamicTree<FixtureProxy>.QueryCallbackDelegate callback, Box2 aabb, bool approx = false)
    {
        QueryAabb(ref callback, EasyQueryCallback, aabb, approx);
    }

    public void QueryAabb<TState>(ref TState state, DynamicTree<FixtureProxy>.QueryCallbackDelegate<TState> callback, Box2 aabb, bool approx = false)
    {
        var tuple = (state, _tree, callback, aabb, approx, _extractAabb);
        _tree.Query(ref tuple, DelegateCache<TState>.AabbQueryState, aabb);
        state = tuple.state;
    }

    public IEnumerable<FixtureProxy> QueryAabb(Box2 aabb, bool approx = false)
    {
        var list = new List<FixtureProxy>();
        return QueryAabb(list, aabb, approx);
    }

    public IEnumerable<FixtureProxy> QueryAabb(List<FixtureProxy> proxies, Box2 aabb, bool approx = false)
    {
        QueryAabb(ref proxies, static (ref List<FixtureProxy> lst, in FixtureProxy i) =>
        {
            lst.Add(i);
            return true;
        }, aabb, approx);

        return proxies;
    }

    public void QueryPoint(DynamicTree<FixtureProxy>.QueryCallbackDelegate callback, Vector2 point, bool approx = false)
    {
        QueryPoint(ref callback, EasyQueryCallback, point, approx);
    }

    public void QueryPoint<TState>(ref TState state, DynamicTree<FixtureProxy>.QueryCallbackDelegate<TState> callback, Vector2 point, bool approx = false)
    {
        var tuple = (state, _tree, callback, point, approx, _extractAabb);
        _tree.Query(ref tuple,
            static (ref (TState state, B2DynamicTree<FixtureProxy> tree, DynamicTree<FixtureProxy>.QueryCallbackDelegate<TState> callback, Vector2 point, bool approx, DynamicTree<FixtureProxy>.ExtractAabbDelegate extract) tuple,
                DynamicTree.Proxy proxy) =>
            {
                var item = tuple.tree.GetUserData(proxy)!;
                // Fattened leaf bounds must be filtered against the tight proxy bounds, while leaves
                // explicitly enlarged through EnlargeProxy keep their enlarged bounds.
                var precise = tuple.tree.GetQueryAabb(proxy, tuple.extract(item));
                if (!precise.Contains(tuple.point))
                {
                    return true;
                }

                return tuple.callback(ref tuple.state, item);
            }, Box2.CenteredAround(point, new Vector2(0.1f, 0.1f)));
        state = tuple.state;
    }

    public IEnumerable<FixtureProxy> QueryPoint(Vector2 point, bool approx = false)
    {
        var list = new List<FixtureProxy>();

        QueryPoint(ref list, static (ref List<FixtureProxy> list, in FixtureProxy i) =>
        {
            list.Add(i);
            return true;
        }, point, approx);

        return list;
    }

    private static readonly DynamicTree<FixtureProxy>.QueryCallbackDelegate<DynamicTree<FixtureProxy>.QueryCallbackDelegate> EasyQueryCallback =
        (ref DynamicTree<FixtureProxy>.QueryCallbackDelegate s, in FixtureProxy v) => s(v);

    public void QueryRay<TState>(ref TState state, DynamicTree<FixtureProxy>.RayQueryCallbackDelegate<TState> callback, in Ray ray, bool approx = false)
    {
        QueryRayCore(ref state, callback, ray, float.PositiveInfinity);
    }

    // Pirate: preserve the public unbounded query and leave final distance checks to the caller.
    internal static void QueryRayLimited(IBroadPhase broadphase,
        DynamicTree<FixtureProxy>.RayQueryCallbackDelegate callback, in Ray ray, float maxLength)
    {
        if (broadphase is DynamicTreeBroadPhase tree)
            tree.QueryRayCore(ref callback, RayQueryDelegateCallbackInst, ray, maxLength);
        else
            broadphase.QueryRay(callback, ray);
    }

    private void QueryRayCore<TState>(ref TState state,
        DynamicTree<FixtureProxy>.RayQueryCallbackDelegate<TState> callback, in Ray ray, float maxLength)
    {
        // Fattened leaf bounds can let extra proxies reach the callback; filter on tight bounds.
        var tuple = (state, callback, _tree, _extractAabb, ray);
        _tree.RayCast(ref tuple, DelegateCache<TState>.RayQueryState, ray, maxLength);
        state = tuple.state;
    }

    public void Rebuild(bool fullBuild)
    {
        _tree.Rebuild(fullBuild);
    }

    public void RebuildBottomUp()
    {
        _tree.RebuildBottomUp();
    }

    private static bool AabbQueryStateCallback<TState>(ref (TState state, B2DynamicTree<FixtureProxy> tree, DynamicTree<FixtureProxy>.QueryCallbackDelegate<TState> callback, Box2 aabb, bool approx, DynamicTree<FixtureProxy>.ExtractAabbDelegate extract) tuple, DynamicTree.Proxy proxy)
    {
        var item = tuple.tree.GetUserData(proxy)!;
        // Fattened leaf bounds can let extra proxies reach the callback; filter on tight bounds so
        // both approximate and precise queries return exactly the same set as unfattened trees.
        // Explicitly enlarged leaves still query with their enlarged bounds.
        var precise = tuple.tree.GetQueryAabb(proxy, tuple.extract(item));
        if (!precise.Intersects(tuple.aabb))
        {
            return true;
        }

        return tuple.callback(ref tuple.state, item);
    }

    private static bool RayQueryStateCallback<TState>(ref (TState state, DynamicTree<FixtureProxy>.RayQueryCallbackDelegate<TState> callback, B2DynamicTree<FixtureProxy> tree, DynamicTree<FixtureProxy>.ExtractAabbDelegate extract, Ray srcRay) tuple, DynamicTree.Proxy proxy, in Vector2 hitPos, float distance)
    {
        var item = tuple.tree.GetUserData(proxy)!;
        var hit = hitPos;

        {
            var precise = tuple.tree.GetQueryAabb(proxy, tuple.extract(item));
            if (!tuple.srcRay.Intersects(precise, out distance, out hit))
            {
                return true;
            }
        }

        return tuple.callback(ref tuple.state, item, hit, distance);
    }

    public void QueryRay(DynamicTree<FixtureProxy>.RayQueryCallbackDelegate callback, in Ray ray, bool approx = false)
    {
        QueryRay(ref callback, RayQueryDelegateCallbackInst, ray, approx);
    }

    private static readonly DynamicTree<FixtureProxy>.RayQueryCallbackDelegate<DynamicTree<FixtureProxy>.RayQueryCallbackDelegate> RayQueryDelegateCallbackInst = RayQueryDelegateCallback;

    private static bool RayQueryDelegateCallback(ref DynamicTree<FixtureProxy>.RayQueryCallbackDelegate state, in FixtureProxy value, in Vector2 point, float distFromOrigin)
    {
        return state(value, point, distFromOrigin);
    }

    private static class DelegateCache<TState>
    {
        public static readonly
            B2DynamicTree<FixtureProxy>.QueryCallback<(TState state, B2DynamicTree<FixtureProxy> tree, DynamicTree<FixtureProxy>.QueryCallbackDelegate<TState> callback, Box2 aabb, bool approx, DynamicTree<FixtureProxy>.ExtractAabbDelegate extract)> AabbQueryState =
                AabbQueryStateCallback;

        public static readonly
            B2DynamicTree<FixtureProxy>.RayQueryCallback<(TState state, DynamicTree<FixtureProxy>.RayQueryCallbackDelegate<TState> callback,
                B2DynamicTree<FixtureProxy> tree, DynamicTree<FixtureProxy>.ExtractAabbDelegate extract, Ray srcRay)> RayQueryState =
                RayQueryStateCallback;
    }
}
