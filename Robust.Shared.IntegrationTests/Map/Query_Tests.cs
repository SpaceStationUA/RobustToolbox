using System;
using System.Collections.Generic;
using System.Numerics;
using NUnit.Framework;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Map.Components;
using Robust.Shared.Maths;
using Robust.UnitTesting.Server;

namespace Robust.UnitTesting.Shared.Map;

[TestFixture]
internal sealed class Query_Tests
{
    // Pirate: the point query can overlap both chunks, including an empty tile on one side.
    [Test]
    public void FindGridAtRotatedChunkEdge()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var transforms = entities.System<SharedTransformSystem>();
        var map = maps.CreateMap();
        var grid = maps.CreateGridEntity(map);
        maps.SetTile(grid, new Vector2i(-1, 0), new Tile(1));
        maps.SetTile(grid, Vector2i.Zero, new Tile(1));
        maps.SetTile(grid, new Vector2i(0, 1), new Tile(1));
        transforms.SetWorldRotation(grid.Owner, MathF.PI / 4f);
        var matrix = transforms.GetWorldMatrix(grid.Owner);

        var empty = Vector2.Transform(new Vector2(-0.05f, 1.5f), matrix);
        var occupied = Vector2.Transform(new Vector2(0.05f, 1.5f), matrix);
        Assert.That(maps.TryFindGridAt(map, empty, out var uid, out var found), Is.False);
        Assert.That(uid, Is.EqualTo(EntityUid.Invalid));
        Assert.That(found, Is.Null);

        var fallback = entities.AddComponent<MapGridComponent>(map);
        Assert.That(maps.TryFindGridAt(map, occupied, out uid, out found), Is.True);
        Assert.That(uid, Is.EqualTo(grid.Owner));
        Assert.That(found, Is.SameAs(grid.Comp));
        Assert.That(maps.TryFindGridAt(map, empty, out uid, out found), Is.True);
        Assert.That(uid, Is.EqualTo(map));
        Assert.That(found, Is.SameAs(fallback));
    }

    // Pirate: approximate traversal must commit the caller's state even when it stops early.
    [Test]
    public void ApproximateGridQueryStopsAfterFirstHit()
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();
        var entities = sim.Resolve<IEntityManager>();
        var maps = entities.System<SharedMapSystem>();
        var map = maps.CreateMap();
        var a = maps.CreateGridEntity(map);
        var b = maps.CreateGridEntity(map);
        maps.SetTile(a, Vector2i.Zero, new Tile(1));
        maps.SetTile(b, Vector2i.Zero, new Tile(1));

        var hits = new List<Entity<MapGridComponent>>();
        maps.FindGridsIntersecting(map, Box2.UnitCentered, ref hits, approx: true, includeMap: false);
        Assert.That(hits, Has.Count.EqualTo(2));

        var state = (Count: 0, First: EntityUid.Invalid);
        maps.FindGridsIntersecting(map, Box2.UnitCentered, ref state,
            static (EntityUid uid, MapGridComponent _, ref (int Count, EntityUid First) current) =>
            {
                current.Count++;
                current.First = uid;
                return false;
            }, approx: true, includeMap: false);

        Assert.That(state.Count, Is.EqualTo(1));
        Assert.That(state.First, Is.EqualTo(hits[0].Owner));
    }

    private static readonly TestCaseData[] Box2Data = new[]
    {
        new TestCaseData(
            Vector2.Zero,
            0f,
            Box2.UnitCentered.Translated(new Vector2(0f, 10f)),
            true
        ),

        new TestCaseData(
            Vector2.Zero,
            MathF.PI,
            Box2.UnitCentered.Translated(new Vector2(0f, 10f)),
            false
        ),

        new TestCaseData(
            Vector2.Zero,
            MathF.PI,
            Box2.UnitCentered.Translated(new Vector2(0f, -10f)),
            true
        ),

        new TestCaseData(
            Vector2.Zero,
            MathF.PI / 2f,
            Box2.UnitCentered.Translated(new Vector2(-10f, 0f)),
            true
        ),

        new TestCaseData(
            Vector2.Zero,
            MathF.PI / 4f,
            Box2.UnitCentered.Translated(new Vector2(-5f, 5f)),
            true
        ),
    };

    [Test, TestCaseSource(nameof(Box2Data))]
    public void TestBox2GridIntersection(Vector2 position, float radians, Box2 worldAABB, bool result)
    {
        var sim = RobustServerSimulation.NewSimulation().InitializeInstance();

        var entManager = sim.Resolve<IEntityManager>();
        var mapSystem = entManager.System<SharedMapSystem>();
        var xformSystem = entManager.System<SharedTransformSystem>();

        var map = mapSystem.CreateMap();
        var grid = mapSystem.CreateGridEntity(map);

        for (var i = 0; i < 10; i++)
        {
            mapSystem.SetTile(grid, new Vector2i(0, i), new Tile(1));
        }

        xformSystem.SetWorldRotation(grid.Owner, radians);

        var grids = new List<Entity<MapGridComponent>>();
        mapSystem.FindGridsIntersecting(map, worldAABB, ref grids);

        Assert.That(grids.Count > 0, Is.EqualTo(result));
    }
}
