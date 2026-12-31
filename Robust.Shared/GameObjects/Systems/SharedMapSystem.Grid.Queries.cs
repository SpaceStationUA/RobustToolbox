using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Map.Enumerators;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Collision.Shapes;
using Robust.Shared.Physics.Shapes;
using Transform = Robust.Shared.Physics.Transform;

namespace Robust.Shared.GameObjects;

public abstract partial class SharedMapSystem
{

    /// <summary>
    /// Whether <see cref="FindGridsIntersecting"/> and its extended family should only approximately check for intersection by default.
    /// </summary>
    public const bool Approximate = false;

    /// <summary>
    /// Whether <see cref="FindGridsIntersecting"/> and its extended family should also check the map itself by default.
    /// </summary>
    public const bool IncludeMap = true;

    #region TryFindGridAt

    /// <summary>
    /// Attempts to find a grid which overlaps with a given position on a given map.
    /// If the map is itself a grid and there is no other grid overlapping with the given position this will return the map itself as such a grid.
    /// </summary>
    /// <param name="mapEnt">The uid of the map to search for a valid grid.</param>
    /// <param name="worldPos">The exact position within and relative to the map to search for a valid grid.</param>
    /// <param name="uid">Returns the uid of the grid found, if any.</param>
    /// <param name="grid">Returns the component of the grid found, if any.</param>
    /// <returns>True if a grid overlapping with the given position within the given map was found, or false otherwise.</returns>
    public bool TryFindGridAt(EntityUid mapEnt, Vector2 worldPos, out EntityUid uid, [NotNullWhen(true)] out MapGridComponent? grid)
    {
        // Pirate: grid traversal checks every moving body. Preserve the approximate query's
        // bounds, chunk filter and tree order, but reuse its inverse matrix and first chunk.
        if (_gridTreeQuery.TryGetComponent(mapEnt, out var gridTree))
        {
            var range = new Vector2(0.2f);
            var bounds = new Box2(worldPos - range, worldPos + range);
            var query = new GridPointQuery(this, gridTree, bounds, worldPos, EntityUid.Invalid, null);

            gridTree.Tree.Query(ref query, static (ref GridPointQuery state, DynamicTree.Proxy proxy) =>
            {
                var data = state.GridTree.Tree.GetUserData(proxy);
                var matrix = state.MapSystem._transform.GetInvWorldMatrix(data.Uid);
                var localAabb = matrix.TransformBox(state.Bounds);
                var chunks = state.MapSystem.GetLocalMapChunks(data.Uid, data.Grid, localAabb);
                if (!chunks.MoveNext(out var chunk))
                    return true;

                var localPos = Vector2.Transform(state.WorldPos, matrix);
                var indices = GetChunkIndices(localPos, data.Grid.ChunkSize);
                if (chunk.Indices != indices && !data.Grid.Chunks.TryGetValue(indices, out chunk))
                    return true;

                if (chunk.GetTile(GetChunkRelative(localPos, data.Grid.ChunkSize)).IsEmpty)
                    return true;

                state.Uid = data.Uid;
                state.Grid = data.Grid;
                return false;
            }, bounds);

            if (query.Grid != null)
            {
                uid = query.Uid;
                grid = query.Grid;
                return true;
            }
        }

        if (_gridQuery.TryGetComponent(mapEnt, out grid))
        {
            uid = mapEnt;
            return true;
        }

        uid = EntityUid.Invalid;
        grid = null;
        return false;
    }

    private record struct GridPointQuery(
        SharedMapSystem MapSystem,
        GridTreeComponent GridTree,
        Box2 Bounds,
        Vector2 WorldPos,
        EntityUid Uid,
        MapGridComponent? Grid);

    /// <inheritdoc cref="TryFindGridAt(EntityUid, Vector2, out EntityUid, out MapGridComponent?)"/>
    /// <param name="mapId">The id of the map to search for a valid grid.</param>
    public bool TryFindGridAt(MapId mapId, Vector2 worldPos, out EntityUid uid, [NotNullWhen(true)] out MapGridComponent? grid)
    {
        if (TryGetMap(mapId, out var map))
            return TryFindGridAt(map.Value, worldPos, out uid, out grid);

        uid = default;
        grid = null;
        return false;
    }

    /// <inheritdoc cref="TryFindGridAt(EntityUid, Vector2, out EntityUid, out MapGridComponent?)"/>
    /// <param name="mapCoordinates">The map position to search for a valid grid.</param>
    public bool TryFindGridAt(MapCoordinates mapCoordinates, out EntityUid uid, [NotNullWhen(true)] out MapGridComponent? grid)
    {
        return TryFindGridAt(mapCoordinates.MapId, mapCoordinates.Position, out uid, out grid);
    }

    #endregion

    #region MapId

    /// <summary>
    /// Adds every grid on the specified map which intersects the given region to the provided collection.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    public void FindGridsIntersecting<TShape>(
        MapId mapId,
        TShape shape,
        Transform transform,
        ref List<Entity<MapGridComponent>> grids,
        bool approx = Approximate,
        bool includeMap = IncludeMap) where TShape : IPhysShape
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, shape, transform, ref grids, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    public void FindGridsIntersecting<TShape>(
        MapId mapId,
        TShape shape,
        Transform transform,
        GridCallback callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap) where TShape : IPhysShape
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, shape, transform, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    public void FindGridsIntersecting<TShape, TState>(
        MapId mapId,
        TShape shape,
        Transform transform,
        ref TState state,
        GridCallback<TState> callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap) where TShape : IPhysShape
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, shape, transform, ref state, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    public void FindGridsIntersecting(
        MapId mapId,
        Box2 worldAABB,
        GridCallback callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, worldAABB, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    public void FindGridsIntersecting<TState>(
        MapId mapId,
        Box2 worldAABB,
        ref TState state,
        GridCallback<TState> callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        if (TryGetMap(mapId, out var map))
            FindGridsIntersecting(map.Value, worldAABB, ref state, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given region to the provided collection.
    /// </summary>
    public void FindGridsIntersecting(
        MapId mapId,
        Box2 worldAABB,
        ref List<Entity<MapGridComponent>> grids,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        if (TryGetMap(mapId, out var map))
            FindGridsIntersecting(map.Value, worldAABB, ref grids, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    public void FindGridsIntersecting(
        MapId mapId,
        Box2Rotated worldBounds,
        GridCallback callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, worldBounds, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    public void FindGridsIntersecting<TState>(
        MapId mapId,
        Box2Rotated worldBounds,
        ref TState state,
        GridCallback<TState> callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, worldBounds, ref state, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given region to the provided collection.
    /// </summary>
    public void FindGridsIntersecting(
        MapId mapId,
        Box2Rotated worldBounds,
        ref List<Entity<MapGridComponent>> grids,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        if (TryGetMap(mapId, out var mapEnt))
            FindGridsIntersecting(mapEnt.Value, worldBounds, ref grids, approx: approx, includeMap: includeMap);
    }

    #endregion

    #region EntityUid

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    public void FindGridsIntersecting<TShape>(
        EntityUid mapEnt,
        TShape shape,
        Transform transform,
        GridCallback callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap) where TShape : IPhysShape
    {
        FindGridsIntersecting(mapEnt, shape, shape.ComputeAABB(transform, 0), transform, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    public void FindGridsIntersecting<TShape, TState>(
        EntityUid mapEnt,
        TShape shape,
        Transform transform,
        ref TState state,
        GridCallback<TState> callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap) where TShape : IPhysShape
    {
        FindGridsIntersecting(mapEnt, shape, shape.ComputeAABB(transform, 0), transform, ref state, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given region to the provided list.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    public void FindGridsIntersecting<TShape>(
        EntityUid mapEnt,
        TShape shape,
        Transform transform,
        ref List<Entity<MapGridComponent>> grids,
        bool approx = Approximate,
        bool includeMap = IncludeMap) where TShape : IPhysShape
    {
        FindGridsIntersecting(mapEnt, shape, shape.ComputeAABB(transform, 0), transform, ref grids, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given regions to the provided collection.
    /// </summary>
    /// <param name="shapes">A set of regions to check.</param>
    /// <param name="transform">The transform, relative to the map, of the regions to check.</param>
    public void FindGridsIntersecting(
        EntityUid mapEnt,
        List<IPhysShape> shapes,
        Transform transform,
        ref List<Entity<MapGridComponent>> entities,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        foreach (var shape in shapes)
        {
            FindGridsIntersecting(mapEnt, shape, transform, ref entities, approx: approx, includeMap: includeMap);
        }
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    public void FindGridsIntersecting(
        EntityUid mapEnt,
        Box2 worldAABB,
        GridCallback callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        var shape = new SlimPolygon(worldAABB);
        FindGridsIntersecting(mapEnt, shape, worldAABB, Robust.Shared.Physics.Transform.Empty, callback, approx: approx, includeMap: includeMap);
    }

    private struct GridBoundsQuery<TState>(
        TState initial,
        GridCallback<TState> callback,
        SharedMapSystem maps,
        GridTreeComponent tree,
        Box2 bounds)
    {
        public TState State = initial;

        public bool Visit(DynamicTree.Proxy proxy)
        {
            var data = tree.Tree.GetUserData(proxy);
            var localBounds = maps._transform.GetInvWorldMatrix(data.Uid).TransformBox(bounds);
            var chunks = maps.GetLocalMapChunks(data.Uid, data.Grid, localBounds);
            return !chunks.MoveNext(out _) || callback(data.Uid, data.Grid, ref State);
        }
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    public void FindGridsIntersecting<TState>(
        EntityUid mapEnt,
        Box2 worldAABB,
        ref TState state,
        GridCallback<TState> callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        // Pirate: approximate lookups need only the chunk overlap, not a polygon or shape transform.
        if (approx)
        {
            if (!_gridTreeQuery.TryGetComponent(mapEnt, out var gridTree))
                return;

            if (includeMap && _gridQuery.TryGetComponent(mapEnt, out var mapGrid))
                callback(mapEnt, mapGrid, ref state);

            var query = new GridBoundsQuery<TState>(state, callback, this, gridTree, worldAABB);
            gridTree.Tree.Query(ref query, static (ref GridBoundsQuery<TState> q, DynamicTree.Proxy proxy) =>
                q.Visit(proxy), worldAABB);
            state = query.State;
            return;
        }

        var shape = new SlimPolygon(worldAABB);
        FindGridsIntersecting(mapEnt, shape, worldAABB, Robust.Shared.Physics.Transform.Empty, ref state, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given regions to the provided list.
    /// </summary>
    public void FindGridsIntersecting(
        EntityUid mapEnt,
        Box2 worldAABB,
        ref List<Entity<MapGridComponent>> grids,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        var shape = new SlimPolygon(worldAABB);
        FindGridsIntersecting(mapEnt, shape, worldAABB, Robust.Shared.Physics.Transform.Empty, ref grids, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    public void FindGridsIntersecting(
        EntityUid mapEnt,
        Box2Rotated worldBounds,
        GridCallback callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        var shape = new SlimPolygon(worldBounds);
        FindGridsIntersecting(mapEnt, shape, Robust.Shared.Physics.Transform.Empty, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    public void FindGridsIntersecting<TState>(
        EntityUid mapEnt,
        Box2Rotated worldBounds,
        ref TState state,
        GridCallback<TState> callback,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        var shape = new SlimPolygon(worldBounds);
        FindGridsIntersecting(mapEnt, shape, Robust.Shared.Physics.Transform.Empty, ref state, callback, approx: approx, includeMap: includeMap);
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given regions to the provided list.
    /// </summary>
    public void FindGridsIntersecting(
        EntityUid mapEnt,
        Box2Rotated worldBounds,
        ref List<Entity<MapGridComponent>> grids,
        bool approx = Approximate,
        bool includeMap = IncludeMap)
    {
        var shape = new SlimPolygon(worldBounds);
        FindGridsIntersecting(mapEnt, shape, Robust.Shared.Physics.Transform.Empty, ref grids, approx: approx, includeMap: includeMap);
    }

    #endregion

    /// <summary>
    /// Enumerates all of the grids located on a given map.
    /// </summary>
    public AllGridsEnumerator GetAllGrids(MapId mapId)
    {
        return new AllGridsEnumerator(mapId, AllEntityQuery<MapGridComponent, TransformComponent>());
    }

    /// <remarks>
    /// This version only provides the component without the uid and should not be used.
    /// </remarks>
    /// <inheritdoc cref="GetAllGrids(MapId)"/>
    [Obsolete("use GetAllGrids instead")]
    public AllMapGridsEnumerator GetAllMapGrids(MapId mapId)
    {
        return new AllMapGridsEnumerator(GetAllGrids(mapId));
    }

    public struct AllGridsEnumerator : IEnumerable<Entity<MapGridComponent>>, IEnumerator<Entity<MapGridComponent>>
    {
        private readonly MapId _mapId;
        private AllEntityQueryEnumerator<MapGridComponent, TransformComponent> _query;
        private Entity<MapGridComponent> _current;

        internal AllGridsEnumerator(MapId mapId, AllEntityQueryEnumerator<MapGridComponent, TransformComponent> query)
        {
            _mapId = mapId;
            _query = query;
            _current = default;
        }

        public readonly AllGridsEnumerator GetEnumerator() => this;

        public readonly Entity<MapGridComponent> Current => _current;

        readonly object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            while (_query.MoveNext(out var uid, out var grid, out var xform))
            {
                if (xform.MapID != _mapId)
                    continue;

                _current = (uid, grid);
                return true;
            }

            return false;
        }

        readonly IEnumerator<Entity<MapGridComponent>> IEnumerable<Entity<MapGridComponent>>.GetEnumerator()
        {
            return GetEnumerator();
        }

        readonly IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public void Dispose()
        {
            _query.Dispose();
        }

        public void Reset()
        {
            throw new NotSupportedException();
        }
    }

    [Obsolete("Use AllGridsEnumerator instead.")]
    public struct AllMapGridsEnumerator : IEnumerable<MapGridComponent>, IEnumerator<MapGridComponent>
    {
        private AllGridsEnumerator _grids;
        private MapGridComponent _current;

        internal AllMapGridsEnumerator(AllGridsEnumerator grids)
        {
            _grids = grids;
            _current = default!;
        }

        public readonly AllMapGridsEnumerator GetEnumerator() => this;

        public readonly MapGridComponent Current => _current;

        readonly object IEnumerator.Current => Current;

        public bool MoveNext()
        {
            if (!_grids.MoveNext())
                return false;

            _current = _grids.Current.Comp;
            return true;
        }

        readonly IEnumerator<MapGridComponent> IEnumerable<MapGridComponent>.GetEnumerator()
        {
            return GetEnumerator();
        }

        readonly IEnumerator IEnumerable.GetEnumerator()
        {
            return GetEnumerator();
        }

        public void Dispose()
        {
            _grids.Dispose();
        }

        public void Reset()
        {
            throw new NotSupportedException();
        }
    }

    /// <summary>
    /// Adds every grid on the specified map which intersects the given regions to the provided list.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="worldAABB">The world-local axis aligned bounding box of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    private void FindGridsIntersecting<TShape>(
        EntityUid mapEnt,
        TShape shape,
        Box2 worldAABB,
        Transform transform,
        ref List<Entity<MapGridComponent>> grids,
        bool approx,
        bool includeMap) where TShape : IPhysShape
    {
        var state = grids;
        FindGridsIntersecting(mapEnt, shape, worldAABB, transform, ref state,
            static (EntityUid uid, MapGridComponent grid, ref List<Entity<MapGridComponent>> state) =>
            {
                state.Add((uid, grid));
                return true;
            },
            approx, includeMap
        );
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="worldAABB">The world-local axis aligned bounding box of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    private void FindGridsIntersecting<TShape>(
        EntityUid mapEnt,
        TShape shape,
        Box2 worldAABB,
        Transform transform,
        GridCallback callback,
        bool approx,
        bool includeMap) where TShape : IPhysShape
    {
        var state = callback;
        FindGridsIntersecting(mapEnt, shape, worldAABB, transform, ref state,
            static (EntityUid uid, MapGridComponent grid, ref GridCallback state) => state.Invoke(uid, grid),
            approx, includeMap
        );
    }

    /// <summary>
    /// Invokes the provided callback on every grid on the specified map which intersect the given region.
    /// Allows providing some additional <paramref name="state"/> to pass to the callback when it is invoked.
    /// </summary>
    /// <param name="shape">The shape of the region to check.</param>
    /// <param name="worldAABB">The world-local axis aligned bounding box of the region to check.</param>
    /// <param name="transform">The transform, relative to the map, of the region to check.</param>
    private void FindGridsIntersecting<TShape, TState>(
        EntityUid mapEnt,
        TShape shape,
        Box2 worldAABB,
        Transform transform,
        ref TState state,
        GridCallback<TState> callback,
        bool approx,
        bool includeMap) where TShape : IPhysShape
    {
        if (!_gridTreeQuery.TryGetComponent(mapEnt, out var gridTree))
            return;

        if (includeMap && _gridQuery.TryGetComponent(mapEnt, out var mapGrid))
        {
            callback(mapEnt, mapGrid, ref state);
        }

        var gridState = new GridQueryState<TShape, TState>(
            callback,
            state,
            worldAABB,
            shape,
            transform,
            gridTree.Tree,
            this,
            _transform,
            approx);

        gridTree.Tree.Query(ref gridState, static (ref GridQueryState<TShape, TState> state, DynamicTree.Proxy proxy) =>
        {
            // Even for approximate we'll check if any chunks roughly overlap.
            var data = state.Tree.GetUserData(proxy);
            var gridInvMatrix = state.TransformSystem.GetInvWorldMatrix(data.Uid);
            var localAABB = gridInvMatrix.TransformBox(state.WorldAABB);

            var overlappingChunks = state.MapSystem.GetLocalMapChunks(data.Uid, data.Grid, localAABB);

            if (state.Approximate)
            {
                if (!overlappingChunks.MoveNext(out _))
                    return true;
            }
            else if (!state.MapSystem.IsIntersecting(overlappingChunks, state.Shape, state.Transform, (data.Uid, data.Fixtures)))
            {
                return true;
            }

            var callbackState = state.State;
            var result = state.Callback(data.Uid, data.Grid, ref callbackState);
            state.State = callbackState;

            return result;
        }, worldAABB);

        // By-ref things
        state = gridState.State;
    }

    /// <summary>
    /// Tests whether any of a collection of grid chunks intersect with a given region.
    /// </summary>
    private bool IsIntersecting<TShape>(
        ChunkEnumerator enumerator,
        TShape shape,
        Transform shapeTransform,
        Entity<FixturesComponent> grid) where TShape : IPhysShape
    {
        var gridTransform = _physics.GetPhysicsTransform(grid);

        while (enumerator.MoveNext(out var chunk))
        {
            foreach (var id in chunk.Fixtures)
            {
                var fixture = grid.Comp.Fixtures[id];

                for (var j = 0; j < fixture.Shape.ChildCount; j++)
                {
                    if (_manifolds.TestOverlap(shape, 0, fixture.Shape, j, shapeTransform, gridTransform))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private record struct GridQueryState<TShape, TState>(
        GridCallback<TState> Callback,
        TState State,
        Box2 WorldAABB,
        TShape Shape,
        Transform Transform,
        B2DynamicTree<(EntityUid Uid, FixturesComponent Fixtures, MapGridComponent Grid)> Tree,
        SharedMapSystem MapSystem,
        SharedTransformSystem TransformSystem,
        bool Approximate
    ) where TShape : IPhysShape;
}

public delegate bool GridCallback(EntityUid gridUid, MapGridComponent gridComp);
public delegate bool GridCallback<TState>(EntityUid gridUid, MapGridComponent gridComp, ref TState state);
