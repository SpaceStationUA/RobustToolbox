using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using Robust.Server.GameStates;
using Robust.Shared;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Player;

namespace Robust.UnitTesting.Server.GameStates;

public sealed class PvsSystemTests : RobustIntegrationTest
{
    // Pirate: an old session must leave the queue even if it disconnected before receiving any states.
    [Test]
    public async Task DisconnectionsAreDrainedOnce()
    {
        var server = StartServer(new() { Pool = false });
        await server.WaitIdleAsync();
        var pvs = server.System<PvsSystem>();
        var pending = typeof(PvsSystem).GetField("_disconnected", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var staying = await server.AddDummySession("staying");
        var leaving = await server.AddDummySession("returning");
        var early = await server.AddDummySession("early");
        await server.WaitPost(() => pvs.CacheSessionData([staying, leaving]));
        var original = pvs.PlayerData[staying];

        await server.RemoveDummySession(leaving);
        await server.RemoveDummySession(early);
        var returning = await server.AddDummySession("returning");
        Assert.That(returning.UserId, Is.EqualTo(leaving.UserId));
        await server.WaitPost(() =>
        {
            Assert.That(pending.GetValue(pvs), Has.Count.EqualTo(2));
            pvs.ProcessDisconnections();
            Assert.That(pending.GetValue(pvs), Is.Empty);
            Assert.That(pvs.PlayerData.ContainsKey(leaving), Is.False);
            pvs.CacheSessionData([staying, returning]);
            pvs.ProcessDisconnections();
            Assert.That(pvs.PlayerData[staying], Is.SameAs(original));
            Assert.That(pvs.PlayerData.ContainsKey(returning), Is.True);
        });

        await server.RemoveAllDummySessions();
        await server.WaitPost(() =>
        {
            pvs.ProcessDisconnections();
            Assert.That(pending.GetValue(pvs), Is.Empty);
            Assert.That(pvs.PlayerData, Is.Empty);
        });
    }

    /// <summary>
    /// Checks that there are no issues when an entity changes PVS chunk location multiple times in a single tick.
    /// </summary>
    [Test]
    public async Task TestMultipleIndexChange()
    {
        await using var pair = await StartConnectedPair();
        var (client, server) = pair;

        var sEntMan = server.ResolveDependency<IEntityManager>();
        var confMan = server.ResolveDependency<IConfigurationManager>();
        var sPlayerMan = server.ResolveDependency<ISharedPlayerManager>();
        var xforms = sEntMan.System<SharedTransformSystem>();
        var maps = sEntMan.System<SharedMapSystem>();

        var cEntMan = client.ResolveDependency<IEntityManager>();
        var cPlayerMan = client.ResolveDependency<ISharedPlayerManager>();

        server.Post(() => confMan.SetCVar(CVars.NetPVS, true));

        await RunTicksSync(server, client, 10);

        // Set up map and grid
        EntityUid grid = default;
        EntityUid map = default;
        await server.WaitPost(() =>
        {
            map = server.System<SharedMapSystem>().CreateMap(out var mapId);
            var gridComp = maps.CreateGridEntity(mapId);
            maps.SetTile(gridComp, Vector2i.Zero, new Tile(1));
            grid = gridComp.Owner;
        });

        // Spawn player entity on grid 1
        EntityUid player = default;
        EntityUid other = default;
        TransformComponent otherXform = default!;
        var gridCoords = new EntityCoordinates(grid, new Vector2(0.5f, 0.5f));
        var mapCoords = new EntityCoordinates(map, new Vector2(2, 2));
        await server.WaitPost(() =>
        {
            player = sEntMan.SpawnAttachedTo(null, gridCoords);
            other = sEntMan.SpawnAttachedTo(null, gridCoords);
            otherXform = sEntMan.GetComponent<TransformComponent>(other);

            // Ensure map PVS chunk is not empty
            sEntMan.SpawnAttachedTo(null, mapCoords);

            // Attach player.
            var session = sPlayerMan.Sessions.First();
            server.PlayerMan.SetAttachedEntity(session, player);
            sPlayerMan.JoinGame(session);
        });

        await RunTicksSync(server, client, 10);

        // Check player got properly attached
        await client.WaitPost(() =>
        {
            var ent = cEntMan.GetNetEntity(cPlayerMan.LocalEntity);
            Assert.That(ent, Is.EqualTo(sEntMan.GetNetEntity(player)));
        });

        // Move the player off-grid and back onto the grid in the same tick
        xforms.SetCoordinates(other, otherXform, mapCoords);
        xforms.SetCoordinates(other, otherXform, gridCoords);

        // Run for a few ticks. The test just checks that no PVS asserts/errors happen.
        await RunTicksSync(server, client, 10);

        // Repeat but in the opposite direction ( map -> grid -> map )
        // first move to map and wait a bit.
        xforms.SetCoordinates(other, otherXform, mapCoords);
        await RunTicksSync(server, client, 10);

        // Move to and off grid in the same tick
        xforms.SetCoordinates(other, otherXform, gridCoords);
        xforms.SetCoordinates(other, otherXform, mapCoords);

        // wait for errors.
        await RunTicksSync(server, client, 10);

    }
}

