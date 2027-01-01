using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Robust.Shared.Collections;
using Robust.Shared.GameObjects;
using Robust.Shared.GameStates;
using Robust.Shared.Player;
using Robust.Shared.Timing;
using Robust.Shared.Utility;

namespace Robust.Server.GameStates;

// This partial class contains code for turning a list of visible entities into actual entity states.
internal sealed partial class PvsSystem
{
    /// <summary>
    /// Generates a network entity state for the given entity.
    /// </summary>
    /// <param name="player">The player to generate this state for. This may be null if the state is for replay recordings.</param>
    /// <param name="entityUid">Uid of the entity to generate the state from.</param>
    /// <param name="fromTick">Only provide delta changes from this tick.</param>
    /// <param name="meta">The entity's metadata component</param>
    /// <returns>New entity State for the given entity.</returns>
    /// <param name="full">Include prototype data for a requested full state.</param>
    /// <param name="reusable">Optional empty list reserved for one Blood task until the batch ends.</param>
    private EntityState BuildEntityState(ICommonSession? player, EntityUid entityUid, GameTick fromTick,
        MetaDataComponent meta, bool full = false, List<ComponentChange>? reusable = null)
    {
        // Pirate: on a failed ComponentGetState the caller never receives an EntityState to return.
        var changed = reusable ?? GetComponentChangeList(meta.NetComponents.Count);
        if (reusable != null && (full || fromTick == GameTick.Zero))
            changed.EnsureCapacity(meta.NetComponents.Count);
        HashSet<ushort>? netComps = null;
        try
        {
            if (full || meta.LastComponentRemoved > fromTick)
                netComps = GetNetComponentSet();

            if (full)
                AddFullComponents(player!, entityUid, meta, changed, netComps!);
            else
                AddChangedComponents(player, entityUid, fromTick, meta, changed, netComps);

            return new EntityState(meta.NetEntity, changed, meta.EntityLastModifiedTick, netComps);
        }
        catch
        {
            ReturnComponentChanges(changed, reusable != null);
            if (netComps != null)
                _netComponentSetPool.Return(netComps);
            throw;
        }
    }

    private void AddChangedComponents(ICommonSession? player, EntityUid entityUid, GameTick fromTick,
        MetaDataComponent meta, List<ComponentChange> changed, HashSet<ushort>? netComps)
    {
        var sendCompList = netComps != null;
        var stateEv = new ComponentGetState(player, fromTick);

        foreach (var (netId, component) in meta.NetComponents)
        {
            DebugTools.Assert(component.NetSyncEnabled);

            if (component.Deleted || !component.Initialized)
            {
                Log.Error($"Entity manager returned deleted or uninitialized component of type {component.GetType()} on entity {ToPrettyString(entityUid)} while generating entity state data for {player?.Name ?? "replay"}");
                continue;
            }

            // Pirate: unchanged components only need permission checks when rebuilding the visible ID set.
            var unchanged = component.LastModifiedTick <= fromTick;
            if (unchanged && !sendCompList)
                continue;

            if (component.SendOnlyToOwner && player != null && player.AttachedEntity != entityUid)
                continue;

            if (unchanged)
            {
                if (!component.SessionSpecific || player == null || EntityManager.CanGetComponentState(component, player))
                    netComps!.Add(netId);
                continue;
            }

            if (component.SessionSpecific && player != null && !EntityManager.CanGetComponentState(component, player))
                continue;

            var state = ComponentState(entityUid, component, netId, ref stateEv, out var excludeReplays);

            if (state is IComponentDeltaState && fromTick <= component.CreationTick)
            {
                var fullStateEv = new ComponentGetState(player, GameTick.Zero);
                state = ComponentState(entityUid, component, netId, ref fullStateEv, out excludeReplays);
            }

            if (excludeReplays && player == null)
                continue;

            changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));

            if (state != null)
            {
                DebugTools.Assert(fromTick > component.CreationTick || state is not IComponentDeltaState,
                    $"Expected full state for {ToPrettyString(entityUid)} / {EntityManager.ComponentFactory.CompName(component.GetType())}; got {state.GetType().Name}. From={fromTick}, event from={stateEv.FromTick}, creation={component.CreationTick}, modified={component.LastModifiedTick}.");
            }

            if (sendCompList)
                netComps!.Add(netId);
        }

        DebugTools.Assert(meta.EntityLastModifiedTick >= meta.LastComponentRemoved);
        DebugTools.Assert(GetEntity(meta.NetEntity) == entityUid);
    }

    private IComponentState? ComponentState(EntityUid uid, IComponent comp, ushort netId, ref ComponentGetState stateEv, out bool excludeReplays)
    {
        DebugTools.Assert(comp.NetSyncEnabled, $"Attempting to get component state for an un-synced component: {comp.GetType()}");
        // Reset the ComponentGetState data.
        stateEv.State = null;
        stateEv.ExcludeReplays = false;

        _getStateHandlers![netId]?.Invoke(uid, comp, ref Unsafe.As<ComponentGetState, EntityEventBus.Unit>(ref stateEv));

        var state = stateEv.State;
        excludeReplays = stateEv.ExcludeReplays;
        return state;
    }

    /// <summary>
    /// Variant of <see cref="GetEntityState"/> that includes all entity data, including data that can be inferred implicitly from the entity prototype.
    /// </summary>
    private EntityState BuildFullEntityState(ICommonSession player, EntityUid entityUid, MetaDataComponent meta)
    {
        return BuildEntityState(player, entityUid, GameTick.Zero, meta, full: true);
    }

    private void AddFullComponents(ICommonSession player, EntityUid entityUid, MetaDataComponent meta,
        List<ComponentChange> changed, HashSet<ushort> netComps)
    {
        var bus = EntityManager.EventBusInternal;
        var stateEv = new ComponentGetState(player, GameTick.Zero);

        foreach (var (netId, component) in meta.NetComponents)
        {
            DebugTools.Assert(component.NetSyncEnabled);

            if (component.SendOnlyToOwner && player.AttachedEntity != entityUid)
                continue;

            if (component.SessionSpecific && !EntityManager.CanGetComponentState(bus, component, player))
                continue;

            var state = ComponentState(entityUid, component, netId, ref stateEv, out _);
            DebugTools.Assert(state is not IComponentDeltaState);
            changed.Add(new ComponentChange(netId, state, component.LastModifiedTick));
            netComps.Add(netId);
        }
    }

    /// <summary>
    /// Gets all entity states that have been modified after and including the provided tick.
    /// </summary>
    private void GetAllEntityStates(PvsSession pvsSession)
    {
        var session = pvsSession.Session;
        var toTick = _gameTiming.CurTick;
        var fromTick = pvsSession.FromTick;

        var chunkStates = new ValueList<EntityState>();
        bool enumerateAll = false;
        DebugTools.AssertEqual(toTick, _gameTiming.CurTick);
        DebugTools.Assert(toTick > fromTick);

        // Null sessions imply this is a replay.
        // ReSharper disable once ConditionIsAlwaysTrueOrFalseAccordingToNullableAPIContract
        if (session == null)
        {
            enumerateAll = fromTick == GameTick.Zero;
        }
        else if (!_seenAllEnts.Contains(session))
        {
            enumerateAll = true;
            fromTick = GameTick.Zero;
        }

        if (toTick.Value - fromTick.Value > DirtyBufferSize)
        {
            // Fall back to enumerating over all entities.
            enumerateAll = true;
        }

        if (enumerateAll)
        {
            var query = AllEntityQuery<MetaDataComponent>();
            while (query.MoveNext(out var uid, out var md))
            {
                DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                if (md.EntityLastModifiedTick <= fromTick)
                    continue;

                // Full-state requests must include implicit prototype-backed component data, not just deltas.
                var state = pvsSession.RequestedFull && session != null
                    ? GetFullEntityState(session, uid, md)
                    : GetEntityState(session, uid, fromTick, md);

                if (state.Empty)
                {
                    Log.Error($@"{nameof(GetEntityState)} returned an empty state while enumerating entities.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                }

                AddOrderedState(pvsSession, state, md, ref chunkStates);
            }
        }
        else
        {
            // Pirate: OnEntityDirty excludes newly added entities. For a one-tick replay
            // delta the two sets are already unique, even if a component changed repeatedly.
            var singleReplayTick = session == null && toTick.Value - fromTick.Value == 1;
            var toSend = singleReplayTick ? null : _uidSetPool.Get();
            DebugTools.Assert(toSend == null || toSend.Count == 0);

            EntityState GetDeltaState(EntityUid uid, MetaDataComponent md)
            {
                if (pvsSession.ReplayChanges?.TryPop(out var changes) == true)
                    return BuildEntityState(null, uid, fromTick, md, reusable: changes);

                return GetEntityState(session, uid, fromTick, md);
            }

            for (var i = fromTick.Value + 1; i <= toTick.Value; i++)
            {
                if (!TryGetDirtyEntities(new GameTick(i), out var add, out var dirty))
                {
                    // This should be unreachable if `enumerateAll` is false.
                    throw new Exception($"Failed to get tick dirty data. tick: {i}, from: {fromTick}, to {toTick}, buffer: {DirtyBufferSize}");
                }

                foreach (var uid in add)
                {
                    if ((toSend != null && !toSend.Add(uid)) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    var state = GetDeltaState(uid, md);

                    if (state.Empty)
                    {
                        Log.Error($@"{nameof(GetEntityState)} returned an empty state for a new entity.
Tick: {fromTick}--{toTick}
Entity: {ToPrettyString(uid)}
Last modified: {md.EntityLastModifiedTick}
Metadata last modified: {md.LastModifiedTick}
Transform last modified: {Transform(uid).LastModifiedTick}");
                        ReturnEntityState(state);
                        continue;
                    }

                    AddOrderedState(pvsSession, state, md, ref chunkStates);
                }

                foreach (var uid in dirty)
                {
                    DebugTools.Assert(!add.Contains(uid));
                    if ((toSend != null && !toSend.Add(uid)) || !_metaQuery.TryGetComponent(uid, out var md))
                        continue;

                    DebugTools.Assert(md.EntityLifeStage >= EntityLifeStage.Initialized, $"Entity {ToPrettyString(uid)} has not been initialized");
                    DebugTools.Assert(md.EntityLifeStage < EntityLifeStage.Terminating, $"Entity {ToPrettyString(uid)} is/has been terminated");
                    DebugTools.Assert(md.EntityLastModifiedTick >= md.CreationTick, $"Entity {ToPrettyString(uid)} last modified tick is less than creation tick");
                    DebugTools.Assert(md.EntityLastModifiedTick > fromTick, $"Entity {ToPrettyString(uid)} last modified tick is less than from tick");

                    var state = GetDeltaState(uid, md);
                    if (!state.Empty)
                        AddOrderedState(pvsSession, state, md, ref chunkStates);
                    else
                        ReturnEntityState(state);
                }
            }

            if (toSend != null)
                _uidSetPool.Return(toSend);
        }

        pvsSession.States.AddRange(chunkStates);
    }

    private static void AddOrderedState(
        PvsSession pvsSession,
        EntityState state,
        MetaDataComponent meta,
        ref ValueList<EntityState> chunkStates)
    {
        if ((meta.Flags & MetaDataFlags.ChunkEntity) != 0)
        {
            chunkStates.Add(state);
            return;
        }

        // Chunk entities are nullspace entities, so their root relationship is not captured by the client's
        // transform-parent state sort. Keep all-game-state emission consistent with PVS chunk emission: roots first,
        // attached chunk entities second.
        pvsSession.States.Add(state);
    }
}
