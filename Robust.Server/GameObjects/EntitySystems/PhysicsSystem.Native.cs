using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using Robust.Server.Physics;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Maths;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Components;
using Robust.Shared.Physics.Dynamics;
using Robust.Shared.Physics.Dynamics.Contacts;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Threading;

namespace Robust.Server.GameObjects;

public sealed partial class PhysicsSystem
{
    private const float ShadowTolerance = 1e-4f;

    [Dependency] private IParallelManager _nativeParallel = default!;

    private int _solverNativeMode;
    private Action<int>? _solverModeChangedHandler;
    private Action<string>? _nativeLibChangedHandler;

    private PhysicsNativeLibrary? _nativePhysicsLibrary;
    private bool _nativeLibraryInitAttempted;
    private int _nativeLibraryWarningLogged;
    private readonly object _nativeLibraryLock = new();

    private readonly PhysicsSoaBuffers _soa = new();
    private readonly List<SolverSliceScratch> _solverSlices = new();
    private readonly SolverSliceJob _solverSliceJob = new();
    private int[] _packedIslandToIsland = Array.Empty<int>();
    private bool _solverShadowMismatchLogged;

    private long _solverShadowChecks;
    private long _solverShadowMismatches;
    private float _solverMaxPosDiff;
    private float _solverMaxAngleDiff;
    private float _solverMaxVelDiff;
    private float _solverMaxImpulseDiff;
    private long _solverFallbacks;
    private long _solverSolvedIslands;
    private long _solverNativeIslands;
    private long _solverCSharpIslands;

    internal long ShadowChecks => Interlocked.Read(ref _solverShadowChecks);
    internal long ShadowMismatches => Interlocked.Read(ref _solverShadowMismatches);
    internal float MaxPosDiff => Volatile.Read(ref _solverMaxPosDiff);
    internal float MaxAngleDiff => Volatile.Read(ref _solverMaxAngleDiff);
    internal float MaxVelDiff => Volatile.Read(ref _solverMaxVelDiff);
    internal float MaxImpulseDiff => Volatile.Read(ref _solverMaxImpulseDiff);
    internal long Fallbacks => Interlocked.Read(ref _solverFallbacks);
    internal long SolvedIslands => Interlocked.Read(ref _solverSolvedIslands);
    internal long NativeIslands => Interlocked.Read(ref _solverNativeIslands);
    internal long CSharpIslands => Interlocked.Read(ref _solverCSharpIslands);

    internal void ResetNativeCounters()
    {
        Interlocked.Exchange(ref _solverShadowChecks, 0);
        Interlocked.Exchange(ref _solverShadowMismatches, 0);
        Volatile.Write(ref _solverMaxPosDiff, 0f);
        Volatile.Write(ref _solverMaxAngleDiff, 0f);
        Volatile.Write(ref _solverMaxVelDiff, 0f);
        Volatile.Write(ref _solverMaxImpulseDiff, 0f);
        Interlocked.Exchange(ref _solverFallbacks, 0);
        Interlocked.Exchange(ref _solverSolvedIslands, 0);
        Interlocked.Exchange(ref _solverNativeIslands, 0);
        Interlocked.Exchange(ref _solverCSharpIslands, 0);
    }

    private void InitializeNative()
    {
        _solverModeChangedHandler = OnSolverNativeModeChanged;
        _nativeLibChangedHandler = OnNativeLibChanged;
        _configurationManager.OnValueChanged(PhysicsNativeCVars.SolverNative, _solverModeChangedHandler, true);
        _configurationManager.OnValueChanged(PhysicsNativeCVars.NativeLib, _nativeLibChangedHandler, true);
    }

    private void ShutdownNative()
    {
        if (_solverModeChangedHandler != null)
        {
            try
            {
                _configurationManager.UnsubValueChanged(PhysicsNativeCVars.SolverNative, _solverModeChangedHandler);
                if (_nativeLibChangedHandler != null)
                    _configurationManager.UnsubValueChanged(PhysicsNativeCVars.NativeLib, _nativeLibChangedHandler);
            }
            catch
            {
                // Configuration manager may already be shutting down.
            }

            _solverModeChangedHandler = null;
            _nativeLibChangedHandler = null;
        }

        DisposeNativeResources();

        lock (_nativeLibraryLock)
        {
            _nativePhysicsLibrary?.Dispose();
            _nativePhysicsLibrary = null;
            _nativeLibraryInitAttempted = false;
        }
    }

    private void OnSolverNativeModeChanged(int mode)
    {
        var previous = _solverNativeMode;
        _solverNativeMode = mode;
        _solverShadowMismatchLogged = false;
        if (previous != mode)
        {
            // Release every pinned GCHandle on runtime mode changes.
            DisposeNativeResources();
        }
    }

    private void OnNativeLibChanged(string _)
    {
        lock (_nativeLibraryLock)
        {
            _nativePhysicsLibrary?.Dispose();
            _nativePhysicsLibrary = null;
            _nativeLibraryInitAttempted = false;
            Interlocked.Exchange(ref _nativeLibraryWarningLogged, 0);
        }
    }

    private void DisposeNativeResources()
    {
        _soa.Dispose();
        foreach (var slice in _solverSlices)
            slice.Dispose();
        _solverSlices.Clear();
        Array.Clear(_packedIslandToIsland, 0, _packedIslandToIsland.Length);
    }

    private string ResolveNativeLibraryPath()
    {
        var configured = _configurationManager.GetCVar(PhysicsNativeCVars.NativeLib);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;
        return Environment.GetEnvironmentVariable("PHYSICS_CORE_LIB") ?? string.Empty;
    }

    private bool EnsureNativeLibrary()
    {
        if (_nativePhysicsLibrary != null && _nativePhysicsLibrary.IsLoaded)
            return true;

        lock (_nativeLibraryLock)
        {
            if (_nativePhysicsLibrary != null && _nativePhysicsLibrary.IsLoaded)
                return true;
            if (_nativeLibraryInitAttempted)
                return false;

            _nativeLibraryInitAttempted = true;
            var path = ResolveNativeLibraryPath();
            if (!PhysicsNativeLibrary.TryLoad(path, out var lib, out var error))
            {
                if (Interlocked.Exchange(ref _nativeLibraryWarningLogged, 1) == 0)
                {
                    Log.Warning($"physics.solver_native requested native physics-core, but loading failed: {error}");
                }

                Interlocked.Increment(ref _solverFallbacks);
                return false;
            }

            _nativePhysicsLibrary = lib;
            Log.Info($"Loaded native physics-core library '{path}' (ABI {PhysicsCoreAbi.AbiVersion}).");
            return true;
        }
    }

    internal readonly struct SolveSettings
    {
        public readonly Vector2 Gravity;
        public readonly float FrameTime;
        public readonly float DtRatio;
        public readonly float InvDt;
        public readonly float MaxLinearCorrection;
        public readonly float MaxAngularCorrection;
        public readonly float MaxTranslation;
        public readonly float MaxRotation;
        public readonly float VelocityThreshold;
        public readonly float Baumgarte;
        public readonly float LinearSlop;
        public readonly float LinearTolSqr;
        public readonly float AngularTolSqr;
        public readonly float TimeToSleep;
        public readonly uint VelocityIterations;
        public readonly uint PositionIterations;
        public readonly uint WarmStarting;
        public readonly uint SleepAllowed;
        public readonly uint Prediction;
        public readonly uint DoFinalise;

        public SolveSettings(in SolverData data, Vector2 gravity, bool prediction)
        {
            Gravity = gravity;
            FrameTime = data.FrameTime;
            DtRatio = data.DtRatio;
            InvDt = data.InvDt;
            MaxLinearCorrection = data.MaxLinearCorrection;
            MaxAngularCorrection = data.MaxAngularCorrection;
            MaxTranslation = data.MaxTranslation;
            MaxRotation = data.MaxRotation;
            VelocityThreshold = data.VelocityThreshold;
            Baumgarte = data.Baumgarte;
            LinearSlop = PhysicsConstants.LinearSlop;
            LinearTolSqr = data.LinTolSqr;
            AngularTolSqr = data.AngTolSqr;
            TimeToSleep = data.TimeToSleep;
            VelocityIterations = (uint) Math.Max(0, data.VelocityIterations);
            PositionIterations = (uint) Math.Max(0, data.PositionIterations);
            WarmStarting = data.WarmStarting ? 1u : 0u;
            SleepAllowed = data.SleepAllowed ? 1u : 0u;
            Prediction = prediction ? 1u : 0u;
            DoFinalise = 1u;
        }
    }

    private sealed class SolverSliceScratch : IDisposable
    {
        public readonly PhysicsPinnedBuffer<RawContactScratch> Contacts = new();
        public void Dispose() => Contacts.Dispose();
    }

    private sealed class SolverSliceJob : IParallelRobustJob
    {
        public PhysicsSystem System = default!;
        public int SliceSize = 1;
        public int Mode;
        public RawIslandSolveArgs BaseArgs;
        public SolveSettings Settings;
        public int ScratchCap;
        public int Failed;
        public Vector2[] SolvedPositions = Array.Empty<Vector2>();
        public float[] SolvedAngles = Array.Empty<float>();
        public Vector2[] LinearVelocities = Array.Empty<Vector2>();
        public float[] AngularVelocities = Array.Empty<float>();
        public bool[] SleepStatus = Array.Empty<bool>();

        public int BatchSize => SliceSize;

        public void Execute(int index)
        {
            ExecuteRange(index, index + 1);
        }

        public void ExecuteRange(int startIndex, int endIndex)
        {
            var sliceIndex = SliceSize > 0 ? startIndex / SliceSize : 0;
            System.ExecuteSolverSlice(this, sliceIndex, startIndex, endIndex);
        }
    }

    private void ExecuteSolverSlice(SolverSliceJob job, int sliceIndex, int startIndex, int endIndex)
    {
        if (Volatile.Read(ref job.Failed) != 0)
            return;
        if (sliceIndex < 0 || sliceIndex >= _solverSlices.Count)
        {
            Interlocked.Exchange(ref job.Failed, 1);
            return;
        }

        if (job.Mode != 1)
        {
            if (!PackIslandRange(startIndex, endIndex, validate: true))
            {
                Interlocked.Exchange(ref job.Failed, 1);
                return;
            }
        }

        if (job.Mode == 3)
        {
            PhysicsSoaSolver.SolveRange(_soa, in job.Settings, startIndex, endIndex,
                _solverSlices[sliceIndex].Contacts.Items);
            CopyBackIslandRange(startIndex, endIndex, job.SolvedPositions, job.SolvedAngles,
                job.LinearVelocities, job.AngularVelocities, job.SleepStatus);
            return;
        }

        var lib = _nativePhysicsLibrary;
        if (lib == null)
        {
            Interlocked.Exchange(ref job.Failed, 1);
            return;
        }

        var args = job.BaseArgs;
        args.IslandStart = (uint) startIndex;
        args.IslandEnd = (uint) endIndex;
        args.ScratchContactsPtr = _solverSlices[sliceIndex].Contacts.Ptr;
        var status = lib.SolveIslands(ref args);
        if (status != PhysicsCoreAbi.StatusOk)
        {
            Interlocked.Exchange(ref job.Failed, 1);
            return;
        }

        if (job.Mode == 2)
        {
            CopyBackIslandRange(startIndex, endIndex, job.SolvedPositions, job.SolvedAngles,
                job.LinearVelocities, job.AngularVelocities, job.SleepStatus);
        }
    }

    private RawIslandSolveArgs BuildBaseSolveArgs(
        in SolveSettings settings,
        int totalIslands,
        int totalBodies,
        int totalContacts,
        int scratchCap)
    {
        return new RawIslandSolveArgs
        {
            IslandBodyOffsetsPtr = _soa.IslandBodyOffsets.Ptr,
            IslandBodyCountsPtr = _soa.IslandBodyCounts.Ptr,
            IslandContactOffsetsPtr = _soa.IslandContactOffsets.Ptr,
            IslandContactCountsPtr = _soa.IslandContactCounts.Ptr,
            IslandFlagsPtr = _soa.IslandFlags.Ptr,
            OutIslandPosSolvedPtr = _soa.OutIslandPosSolved.Ptr,

            BodyPosXPtr = _soa.BodyPosX.Ptr,
            BodyPosYPtr = _soa.BodyPosY.Ptr,
            BodyAnglePtr = _soa.BodyAngle.Ptr,
            BodyLinVelXPtr = _soa.BodyLinVelX.Ptr,
            BodyLinVelYPtr = _soa.BodyLinVelY.Ptr,
            BodyAngVelPtr = _soa.BodyAngVel.Ptr,
            BodyLocalCenterXPtr = _soa.BodyLocalCenterX.Ptr,
            BodyLocalCenterYPtr = _soa.BodyLocalCenterY.Ptr,
            BodyForceXPtr = _soa.BodyForceX.Ptr,
            BodyForceYPtr = _soa.BodyForceY.Ptr,
            BodyTorquePtr = _soa.BodyTorque.Ptr,
            BodyInvMassPtr = _soa.BodyInvMass.Ptr,
            BodyInvIPtr = _soa.BodyInvI.Ptr,
            BodyLinDampPtr = _soa.BodyLinDamp.Ptr,
            BodyAngDampPtr = _soa.BodyAngDamp.Ptr,
            BodySleepTimePtr = _soa.BodySleepTime.Ptr,
            BodyTypePtr = _soa.BodyType.Ptr,
            BodyFlagsPtr = _soa.BodyFlags.Ptr,
            OutSleepStatusPtr = _soa.OutSleepStatus.Ptr,

            BodyParentRotPtr = _soa.BodyParentRot.Ptr,
            BodyParentInvM11Ptr = _soa.BodyParentInvM11.Ptr,
            BodyParentInvM12Ptr = _soa.BodyParentInvM12.Ptr,
            BodyParentInvM21Ptr = _soa.BodyParentInvM21.Ptr,
            BodyParentInvM22Ptr = _soa.BodyParentInvM22.Ptr,
            BodyParentInvM31Ptr = _soa.BodyParentInvM31.Ptr,
            BodyParentInvM32Ptr = _soa.BodyParentInvM32.Ptr,
            BodyOrigLocalPosXPtr = _soa.BodyOrigLocalPosX.Ptr,
            BodyOrigLocalPosYPtr = _soa.BodyOrigLocalPosY.Ptr,
            BodyOrigLocalRotPtr = _soa.BodyOrigLocalRot.Ptr,
            BodyHasParentPtr = _soa.BodyHasParent.Ptr,
            OutSolvedPosXPtr = _soa.OutSolvedPosX.Ptr,
            OutSolvedPosYPtr = _soa.OutSolvedPosY.Ptr,
            OutSolvedAnglePtr = _soa.OutSolvedAngle.Ptr,

            CIndexAPtr = _soa.CIndexA.Ptr,
            CIndexBPtr = _soa.CIndexB.Ptr,
            CInvMassAPtr = _soa.CInvMassA.Ptr,
            CInvMassBPtr = _soa.CInvMassB.Ptr,
            CInvIAPtr = _soa.CInvIA.Ptr,
            CInvIBPtr = _soa.CInvIB.Ptr,
            CFrictionPtr = _soa.CFriction.Ptr,
            CRestitutionPtr = _soa.CRestitution.Ptr,
            CTangentSpeedPtr = _soa.CTangentSpeed.Ptr,
            CRadiusAPtr = _soa.CRadiusA.Ptr,
            CRadiusBPtr = _soa.CRadiusB.Ptr,
            CLocalNormalXPtr = _soa.CLocalNormalX.Ptr,
            CLocalNormalYPtr = _soa.CLocalNormalY.Ptr,
            CLocalPointXPtr = _soa.CLocalPointX.Ptr,
            CLocalPointYPtr = _soa.CLocalPointY.Ptr,
            CPoint0LocalXPtr = _soa.CPoint0LocalX.Ptr,
            CPoint0LocalYPtr = _soa.CPoint0LocalY.Ptr,
            CPoint1LocalXPtr = _soa.CPoint1LocalX.Ptr,
            CPoint1LocalYPtr = _soa.CPoint1LocalY.Ptr,
            CPoint0NormalImpulsePtr = _soa.CPoint0NormalImpulse.Ptr,
            CPoint0TangentImpulsePtr = _soa.CPoint0TangentImpulse.Ptr,
            CPoint1NormalImpulsePtr = _soa.CPoint1NormalImpulse.Ptr,
            CPoint1TangentImpulsePtr = _soa.CPoint1TangentImpulse.Ptr,
            CManifoldTypePtr = _soa.CManifoldType.Ptr,
            CPointCountPtr = _soa.CPointCount.Ptr,

            ScratchContactsPtr = 0,
            GravityX = settings.Gravity.X,
            GravityY = settings.Gravity.Y,
            FrameTime = settings.FrameTime,
            DtRatio = settings.DtRatio,
            InvDt = settings.InvDt,
            MaxLinearCorrection = settings.MaxLinearCorrection,
            MaxAngularCorrection = settings.MaxAngularCorrection,
            MaxTranslation = settings.MaxTranslation,
            MaxRotation = settings.MaxRotation,
            VelocityThreshold = settings.VelocityThreshold,
            Baumgarte = settings.Baumgarte,
            LinearSlop = settings.LinearSlop,
            LinearTolSqr = settings.LinearTolSqr,
            AngularTolSqr = settings.AngularTolSqr,
            TimeToSleep = settings.TimeToSleep,
            VelocityIterations = settings.VelocityIterations,
            PositionIterations = settings.PositionIterations,
            WarmStarting = settings.WarmStarting,
            SleepAllowed = settings.SleepAllowed,
            Prediction = settings.Prediction,
            DoFinalise = settings.DoFinalise,
            IslandStart = 0,
            IslandEnd = (uint) totalIslands,
            TotalIslands = (uint) totalIslands,
            TotalBodies = (uint) totalBodies,
            TotalContacts = (uint) totalContacts,
            ScratchContactCap = (uint) scratchCap,
            Pad0 = 0,
        };
    }

    private bool PrepareJointFreeIslands(
        int islandCount,
        out int packedIslandCount,
        out int packedBodyCount,
        out int packedContactCount,
        out int maxContactsPerIsland)
    {
        var islands = Islands;

        packedIslandCount = 0;
        packedBodyCount = 0;
        packedContactCount = 0;
        maxContactsPerIsland = 0;

        for (var i = 0; i < islandCount; i++)
        {
            var island = islands[i];
            if (island.Joints.Count > 0)
                continue;

            packedIslandCount++;
            packedBodyCount += island.Bodies.Count;
            var contactCount = island.Contacts.Count;
            packedContactCount += contactCount;
            if (contactCount > maxContactsPerIsland)
                maxContactsPerIsland = contactCount;
        }

        if (packedIslandCount == 0)
            return true;

        if (_packedIslandToIsland.Length < packedIslandCount)
            _packedIslandToIsland = new int[Math.Max(packedIslandCount, 16)];

        var islandCapacity = Math.Max(64, packedIslandCount + (packedIslandCount + 3) / 4);
        var bodyCapacity = Math.Max(256, packedBodyCount + (packedBodyCount + 3) / 4);
        var contactCapacity = Math.Max(128, packedContactCount + (packedContactCount + 3) / 4);
        var scratchCapacity = Math.Max(16, maxContactsPerIsland);
        _soa.EnsureCapacity(islandCapacity, bodyCapacity, contactCapacity, scratchCapacity);

        var bodyOffsets = _soa.IslandBodyOffsets.Items;
        var bodyCounts = _soa.IslandBodyCounts.Items;
        var contactOffsets = _soa.IslandContactOffsets.Items;
        var contactCounts = _soa.IslandContactCounts.Items;
        var islandFlags = _soa.IslandFlags.Items;

        var desc = 0;
        var bodyCursor = 0;
        var contactCursor = 0;
        for (var islandIndex = 0; islandIndex < islandCount; islandIndex++)
        {
            var island = islands[islandIndex];
            if (island.Joints.Count > 0)
                continue;

            _packedIslandToIsland[desc] = islandIndex;
            bodyOffsets[desc] = (uint) bodyCursor;
            bodyCounts[desc] = (uint) island.Bodies.Count;
            contactOffsets[desc] = (uint) contactCursor;
            contactCounts[desc] = (uint) island.Contacts.Count;
            islandFlags[desc] = island.LoneIsland ? PhysicsCoreAbi.IslandLone : 0u;
            bodyCursor += island.Bodies.Count;
            contactCursor += island.Contacts.Count;
            desc++;
        }

        return true;
    }

    private bool PackIslandRange(int startIndex, int endIndex, bool validate)
    {
        var islands = Islands;
        var bodyOffsets = _soa.IslandBodyOffsets.Items;
        var bodyCounts = _soa.IslandBodyCounts.Items;
        var contactOffsets = _soa.IslandContactOffsets.Items;
        var contactCounts = _soa.IslandContactCounts.Items;

        var bodyPosX = _soa.BodyPosX.Items;
        var bodyPosY = _soa.BodyPosY.Items;
        var bodyAngle = _soa.BodyAngle.Items;
        var bodyLinVelX = _soa.BodyLinVelX.Items;
        var bodyLinVelY = _soa.BodyLinVelY.Items;
        var bodyAngVel = _soa.BodyAngVel.Items;
        var bodyLocalCenterX = _soa.BodyLocalCenterX.Items;
        var bodyLocalCenterY = _soa.BodyLocalCenterY.Items;
        var bodyForceX = _soa.BodyForceX.Items;
        var bodyForceY = _soa.BodyForceY.Items;
        var bodyTorque = _soa.BodyTorque.Items;
        var bodyInvMass = _soa.BodyInvMass.Items;
        var bodyInvI = _soa.BodyInvI.Items;
        var bodyLinDamp = _soa.BodyLinDamp.Items;
        var bodyAngDamp = _soa.BodyAngDamp.Items;
        var bodySleepTime = _soa.BodySleepTime.Items;
        var bodyType = _soa.BodyType.Items;
        var bodyFlags = _soa.BodyFlags.Items;

        var bodyParentRot = _soa.BodyParentRot.Items;
        var bodyParentInvM11 = _soa.BodyParentInvM11.Items;
        var bodyParentInvM12 = _soa.BodyParentInvM12.Items;
        var bodyParentInvM21 = _soa.BodyParentInvM21.Items;
        var bodyParentInvM22 = _soa.BodyParentInvM22.Items;
        var bodyParentInvM31 = _soa.BodyParentInvM31.Items;
        var bodyParentInvM32 = _soa.BodyParentInvM32.Items;
        var bodyOrigLocalPosX = _soa.BodyOrigLocalPosX.Items;
        var bodyOrigLocalPosY = _soa.BodyOrigLocalPosY.Items;
        var bodyOrigLocalRot = _soa.BodyOrigLocalRot.Items;
        var bodyHasParent = _soa.BodyHasParent.Items;

        var cIndexA = _soa.CIndexA.Items;
        var cIndexB = _soa.CIndexB.Items;
        var cInvMassA = _soa.CInvMassA.Items;
        var cInvMassB = _soa.CInvMassB.Items;
        var cInvIA = _soa.CInvIA.Items;
        var cInvIB = _soa.CInvIB.Items;
        var cFriction = _soa.CFriction.Items;
        var cRestitution = _soa.CRestitution.Items;
        var cTangentSpeed = _soa.CTangentSpeed.Items;
        var cRadiusA = _soa.CRadiusA.Items;
        var cRadiusB = _soa.CRadiusB.Items;
        var cLocalNormalX = _soa.CLocalNormalX.Items;
        var cLocalNormalY = _soa.CLocalNormalY.Items;
        var cLocalPointX = _soa.CLocalPointX.Items;
        var cLocalPointY = _soa.CLocalPointY.Items;
        var cPoint0LocalX = _soa.CPoint0LocalX.Items;
        var cPoint0LocalY = _soa.CPoint0LocalY.Items;
        var cPoint1LocalX = _soa.CPoint1LocalX.Items;
        var cPoint1LocalY = _soa.CPoint1LocalY.Items;
        var cPoint0NormalImpulse = _soa.CPoint0NormalImpulse.Items;
        var cPoint0TangentImpulse = _soa.CPoint0TangentImpulse.Items;
        var cPoint1NormalImpulse = _soa.CPoint1NormalImpulse.Items;
        var cPoint1TangentImpulse = _soa.CPoint1TangentImpulse.Items;
        var cManifoldType = _soa.CManifoldType.Items;
        var cPointCount = _soa.CPointCount.Items;

        var transformSys = TransformSystem;

        EntityUid lastParentUid = EntityUid.Invalid;
        bool hasCachedParent = false;
        Vector2 cachedParentWorldPos = default;
        Angle cachedParentWorldRot = default;

        EntityUid lastFinaliseParentUid = EntityUid.Invalid;
        bool hasLastFinaliseParent = false;
        float lastFinaliseParentRot = 0f;
        Matrix3x2 lastFinaliseParentInv = default;

        for (var desc = startIndex; desc < endIndex; desc++)
        {
            var islandIndex = _packedIslandToIsland[desc];
            var island = islands[islandIndex];
            var bodyOffset = (int) bodyOffsets[desc];
            var bodyCount = (int) bodyCounts[desc];
            var contactOffset = (int) contactOffsets[desc];
            var contactCount = (int) contactCounts[desc];

            for (var bi = 0; bi < bodyCount; bi++)
            {
                var bodyEnt = island.Bodies[bi];
                var body = bodyEnt.Comp1;
                var xform = bodyEnt.Comp2;
                var g = bodyOffset + bi;

                Vector2 worldPos;
                Angle worldRot;
                var parentUid = xform.ParentUid;

                if (parentUid == xform.MapUid || !parentUid.IsValid())
                {
                    worldPos = xform._localPosition;
                    worldRot = xform._localRotation;
                }
                else
                {
                    if (parentUid != lastParentUid)
                    {
                        lastParentUid = parentUid;
                        if (TryComp(parentUid, out TransformComponent? parentXform) &&
                            (parentXform.ParentUid == parentXform.MapUid || !parentXform.ParentUid.IsValid()))
                        {
                            cachedParentWorldPos = parentXform._localPosition;
                            cachedParentWorldRot = parentXform._localRotation;
                            hasCachedParent = true;
                        }
                        else
                        {
                            hasCachedParent = false;
                        }
                    }

                    if (hasCachedParent)
                    {
                        worldPos = cachedParentWorldRot.RotateVec(xform._localPosition) + cachedParentWorldPos;
                        worldRot = xform._localRotation + cachedParentWorldRot;
                    }
                    else
                    {
                        (worldPos, worldRot) = transformSys.GetWorldPositionRotation(xform);
                    }
                }

                var transform = new Transform(worldPos, worldRot);
                var position = Robust.Shared.Physics.Transform.Mul(transform, body.LocalCenter);
                var angle = transform.Quaternion2D.Angle;

                var bodyTypeByte = (byte) body.BodyType;
                bodyPosX[g] = position.X;
                bodyPosY[g] = position.Y;
                bodyAngle[g] = angle;

                bodyLinVelX[g] = body.LinearVelocity.X;
                bodyLinVelY[g] = body.LinearVelocity.Y;
                bodyAngVel[g] = body.AngularVelocity;

                bodyLocalCenterX[g] = body.LocalCenter.X;
                bodyLocalCenterY[g] = body.LocalCenter.Y;
                bodyForceX[g] = body.Force.X;
                bodyForceY[g] = body.Force.Y;
                bodyTorque[g] = body.Torque;
                bodyInvMass[g] = body.InvMass;
                bodyInvI[g] = body.InvI;
                bodyLinDamp[g] = body.LinearDamping;
                bodyAngDamp[g] = body.AngularDamping;
                bodySleepTime[g] = body.SleepTime;
                bodyType[g] = bodyTypeByte;

                byte flags = 0;
                if (body.IgnoreGravity)
                    flags |= PhysicsCoreAbi.BodyFlagIgnoreGravity;
                if (body.SleepingAllowed)
                    flags |= PhysicsCoreAbi.BodyFlagSleepingAllowed;
                bodyFlags[g] = flags;

                bodyOrigLocalPosX[g] = xform.LocalPosition.X;
                bodyOrigLocalPosY[g] = xform.LocalPosition.Y;
                bodyOrigLocalRot[g] = (float) xform._localRotation;

                if (body.BodyType == BodyType.Static)
                {
                    bodyHasParent[g] = 0;
                    bodyParentRot[g] = 0f;
                    bodyParentInvM11[g] = 0f;
                    bodyParentInvM12[g] = 0f;
                    bodyParentInvM21[g] = 0f;
                    bodyParentInvM22[g] = 0f;
                    bodyParentInvM31[g] = 0f;
                    bodyParentInvM32[g] = 0f;
                }
                else
                {
                    var finaliseParentUid = xform.ParentUid;
                    if (finaliseParentUid != lastFinaliseParentUid)
                    {
                        lastFinaliseParentUid = finaliseParentUid;
                        if (TryComp(finaliseParentUid, out TransformComponent? parentTransform))
                        {
                            var (_, parentRot, parentInvMatrix) =
                                transformSys.GetWorldPositionRotationInvMatrix(parentTransform);
                            lastFinaliseParentRot = (float) parentRot;
                            lastFinaliseParentInv = parentInvMatrix;
                            hasLastFinaliseParent = true;
                        }
                        else
                        {
                            hasLastFinaliseParent = false;
                        }
                    }

                    if (hasLastFinaliseParent)
                    {
                        bodyHasParent[g] = 1;
                        bodyParentRot[g] = lastFinaliseParentRot;
                        bodyParentInvM11[g] = lastFinaliseParentInv.M11;
                        bodyParentInvM12[g] = lastFinaliseParentInv.M12;
                        bodyParentInvM21[g] = lastFinaliseParentInv.M21;
                        bodyParentInvM22[g] = lastFinaliseParentInv.M22;
                        bodyParentInvM31[g] = lastFinaliseParentInv.M31;
                        bodyParentInvM32[g] = lastFinaliseParentInv.M32;
                    }
                    else
                    {
                        bodyHasParent[g] = 0;
                        bodyParentRot[g] = 0f;
                        bodyParentInvM11[g] = 0f;
                        bodyParentInvM12[g] = 0f;
                        bodyParentInvM21[g] = 0f;
                        bodyParentInvM22[g] = 0f;
                        bodyParentInvM31[g] = 0f;
                        bodyParentInvM32[g] = 0f;
                    }
                }

                if (validate)
                {
                    if (bodyTypeByte != PhysicsCoreAbi.BodyTypeKinematic &&
                        bodyTypeByte != PhysicsCoreAbi.BodyTypeKinematicController &&
                        bodyTypeByte != PhysicsCoreAbi.BodyTypeStatic &&
                        bodyTypeByte != PhysicsCoreAbi.BodyTypeDynamic)
                    {
                        return false;
                    }

                    if (!float.IsFinite(bodyPosX[g]) ||
                        !float.IsFinite(bodyPosY[g]) ||
                        !float.IsFinite(bodyAngle[g]) ||
                        !float.IsFinite(bodyLinVelX[g]) ||
                        !float.IsFinite(bodyLinVelY[g]) ||
                        !float.IsFinite(bodyAngVel[g]) ||
                        !float.IsFinite(bodyLocalCenterX[g]) ||
                        !float.IsFinite(bodyLocalCenterY[g]) ||
                        !float.IsFinite(bodyForceX[g]) ||
                        !float.IsFinite(bodyForceY[g]) ||
                        !float.IsFinite(bodyTorque[g]) ||
                        !float.IsFinite(bodyInvMass[g]) ||
                        !float.IsFinite(bodyInvI[g]) ||
                        !float.IsFinite(bodyLinDamp[g]) ||
                        !float.IsFinite(bodyAngDamp[g]) ||
                        !float.IsFinite(bodySleepTime[g]))
                    {
                        return false;
                    }

                    if (bodyHasParent[g] != 0 &&
                        (!float.IsFinite(bodyParentRot[g]) ||
                         !float.IsFinite(bodyParentInvM11[g]) ||
                         !float.IsFinite(bodyParentInvM12[g]) ||
                         !float.IsFinite(bodyParentInvM21[g]) ||
                         !float.IsFinite(bodyParentInvM22[g]) ||
                         !float.IsFinite(bodyParentInvM31[g]) ||
                         !float.IsFinite(bodyParentInvM32[g]) ||
                         !float.IsFinite(bodyOrigLocalPosX[g]) ||
                         !float.IsFinite(bodyOrigLocalPosY[g]) ||
                         !float.IsFinite(bodyOrigLocalRot[g])))
                    {
                        return false;
                    }
                }
            }

            for (var ci = 0; ci < contactCount; ci++)
            {
                var contact = island.Contacts[ci];
                var fixtureA = contact.FixtureA!;
                var fixtureB = contact.FixtureB!;
                var shapeA = fixtureA.Shape;
                var shapeB = fixtureB.Shape;
                var bodyA = contact.BodyA!;
                var bodyB = contact.BodyB!;
                var manifold = contact.Manifold;
                var pointCount = manifold.PointCount;
                var (invMassA, invMassB) = GetInvMass(bodyA, bodyB);
                var cg = contactOffset + ci;
                var indexA = bodyA.IslandIndex[island.Index];
                var indexB = bodyB.IslandIndex[island.Index];

                cIndexA[cg] = (uint) indexA;
                cIndexB[cg] = (uint) indexB;
                cInvMassA[cg] = invMassA;
                cInvMassB[cg] = invMassB;
                cInvIA[cg] = bodyA.InvI;
                cInvIB[cg] = bodyB.InvI;
                cFriction[cg] = contact.Friction;
                cRestitution[cg] = contact.Restitution;
                cTangentSpeed[cg] = contact.TangentSpeed;
                cRadiusA[cg] = shapeA.Radius;
                cRadiusB[cg] = shapeB.Radius;
                cLocalNormalX[cg] = manifold.LocalNormal.X;
                cLocalNormalY[cg] = manifold.LocalNormal.Y;
                cLocalPointX[cg] = manifold.LocalPoint.X;
                cLocalPointY[cg] = manifold.LocalPoint.Y;

                var points = manifold.Points.AsSpan;
                cPoint0LocalX[cg] = points[0].LocalPoint.X;
                cPoint0LocalY[cg] = points[0].LocalPoint.Y;
                cPoint0NormalImpulse[cg] = points[0].NormalImpulse;
                cPoint0TangentImpulse[cg] = points[0].TangentImpulse;

                if (pointCount >= 2)
                {
                    cPoint1LocalX[cg] = points[1].LocalPoint.X;
                    cPoint1LocalY[cg] = points[1].LocalPoint.Y;
                    cPoint1NormalImpulse[cg] = points[1].NormalImpulse;
                    cPoint1TangentImpulse[cg] = points[1].TangentImpulse;
                }
                else
                {
                    cPoint1LocalX[cg] = 0f;
                    cPoint1LocalY[cg] = 0f;
                    cPoint1NormalImpulse[cg] = 0f;
                    cPoint1TangentImpulse[cg] = 0f;
                }

                var manifoldType = (byte) manifold.Type;
                cManifoldType[cg] = manifoldType;
                cPointCount[cg] = (byte) pointCount;

                if (validate)
                {
                    if (manifoldType != PhysicsCoreAbi.ManifoldTypeCircles &&
                        manifoldType != PhysicsCoreAbi.ManifoldTypeFaceA &&
                        manifoldType != PhysicsCoreAbi.ManifoldTypeFaceB)
                    {
                        return false;
                    }

                    if (pointCount != 1 && pointCount != 2)
                        return false;

                    if ((uint) indexA >= (uint) bodyCount || (uint) indexB >= (uint) bodyCount)
                        return false;

                    if (!float.IsFinite(cInvMassA[cg]) ||
                        !float.IsFinite(cInvMassB[cg]) ||
                        !float.IsFinite(cInvIA[cg]) ||
                        !float.IsFinite(cInvIB[cg]) ||
                        !float.IsFinite(cFriction[cg]) ||
                        !float.IsFinite(cRestitution[cg]) ||
                        !float.IsFinite(cTangentSpeed[cg]) ||
                        !float.IsFinite(cRadiusA[cg]) ||
                        !float.IsFinite(cRadiusB[cg]) ||
                        !float.IsFinite(cLocalNormalX[cg]) ||
                        !float.IsFinite(cLocalNormalY[cg]) ||
                        !float.IsFinite(cLocalPointX[cg]) ||
                        !float.IsFinite(cLocalPointY[cg]) ||
                        !float.IsFinite(cPoint0LocalX[cg]) ||
                        !float.IsFinite(cPoint0LocalY[cg]) ||
                        !float.IsFinite(cPoint0NormalImpulse[cg]) ||
                        !float.IsFinite(cPoint0TangentImpulse[cg]))
                    {
                        return false;
                    }

                    if (pointCount == 2 &&
                        (!float.IsFinite(cPoint1LocalX[cg]) ||
                         !float.IsFinite(cPoint1LocalY[cg]) ||
                         !float.IsFinite(cPoint1NormalImpulse[cg]) ||
                         !float.IsFinite(cPoint1TangentImpulse[cg])))
                    {
                        return false;
                    }
                }
            }
        }

        return true;
    }

    private bool RunSolverSlices(
        int mode,
        int packedIslandCount,
        int packedBodyCount,
        int packedContactCount,
        int maxContactsPerIsland,
        in SolveSettings settings,
        Vector2[] solvedPositions,
        float[] solvedAngles,
        Vector2[] linearVelocities,
        float[] angularVelocities,
        bool[] sleepStatus)
    {
        var scratchCap = Math.Max(16, maxContactsPerIsland);
        var parallelCount = Math.Max(1, _nativeParallel.ParallelProcessCount);
        var sliceSize = Math.Max(1, (packedIslandCount + parallelCount - 1) / parallelCount);
        var sliceCount = (packedIslandCount + sliceSize - 1) / sliceSize;

        while (_solverSlices.Count < sliceCount)
            _solverSlices.Add(new SolverSliceScratch());

        for (var i = 0; i < sliceCount; i++)
            _solverSlices[i].Contacts.EnsureCapacity(scratchCap);

        var job = _solverSliceJob;
        job.System = this;
        job.SliceSize = sliceSize;
        job.Mode = mode;
        job.Settings = settings;
        job.ScratchCap = scratchCap;
        job.Failed = 0;
        job.SolvedPositions = solvedPositions;
        job.SolvedAngles = solvedAngles;
        job.LinearVelocities = linearVelocities;
        job.AngularVelocities = angularVelocities;
        job.SleepStatus = sleepStatus;

        if (mode != 3)
        {
            job.BaseArgs = BuildBaseSolveArgs(in settings, packedIslandCount, packedBodyCount, packedContactCount, scratchCap);
        }
        else
        {
            job.BaseArgs = default;
        }

        _nativeParallel.ProcessNow(job, packedIslandCount);
        return Volatile.Read(ref job.Failed) == 0;
    }

    private void CopyBackIslandRange(
        int startIndex,
        int endIndex,
        Vector2[] solvedPositions,
        float[] solvedAngles,
        Vector2[] linearVelocities,
        float[] angularVelocities,
        bool[] sleepStatus)
    {
        var islands = Islands;
        var bodyOffsets = _soa.IslandBodyOffsets.Items;
        var bodyCounts = _soa.IslandBodyCounts.Items;
        var contactOffsets = _soa.IslandContactOffsets.Items;
        var contactCounts = _soa.IslandContactCounts.Items;
        var outIslandPosSolved = _soa.OutIslandPosSolved.Items;

        var bodyLinVelX = _soa.BodyLinVelX.Items;
        var bodyLinVelY = _soa.BodyLinVelY.Items;
        var bodyAngVel = _soa.BodyAngVel.Items;
        var bodySleepTime = _soa.BodySleepTime.Items;
        var outSleepStatus = _soa.OutSleepStatus.Items;
        var outSolvedPosX = _soa.OutSolvedPosX.Items;
        var outSolvedPosY = _soa.OutSolvedPosY.Items;
        var outSolvedAngle = _soa.OutSolvedAngle.Items;
        var bodyHasParent = _soa.BodyHasParent.Items;

        var cPoint0NormalImpulse = _soa.CPoint0NormalImpulse.Items;
        var cPoint0TangentImpulse = _soa.CPoint0TangentImpulse.Items;
        var cPoint1NormalImpulse = _soa.CPoint1NormalImpulse.Items;
        var cPoint1TangentImpulse = _soa.CPoint1TangentImpulse.Items;

        for (var desc = startIndex; desc < endIndex; desc++)
        {
            var islandIndex = _packedIslandToIsland[desc];
            var island = islands[islandIndex];
            var offset = island.Offset;
            var bodyOffset = (int) bodyOffsets[desc];
            var bodyCount = (int) bodyCounts[desc];
            var contactOffset = (int) contactOffsets[desc];
            var contactCount = (int) contactCounts[desc];

            island.PositionSolved = outIslandPosSolved[desc] != 0;
            islands[islandIndex] = island;

            for (var bi = 0; bi < bodyCount; bi++)
            {
                var g = bodyOffset + bi;
                var body = island.Bodies[bi].Comp1;
                linearVelocities[offset + bi] = new Vector2(bodyLinVelX[g], bodyLinVelY[g]);
                angularVelocities[offset + bi] = bodyAngVel[g];

                if (body.BodyType != BodyType.Static)
                {
                    body.SleepTime = bodySleepTime[g];
                    if (bodyHasParent[g] != 0)
                    {
                        solvedPositions[offset + bi] = new Vector2(outSolvedPosX[g], outSolvedPosY[g]);
                        solvedAngles[offset + bi] = outSolvedAngle[g];
                    }
                }

                sleepStatus[offset + bi] = outSleepStatus[g] != 0;
            }

            for (var ci = 0; ci < contactCount; ci++)
            {
                var contact = island.Contacts[ci];
                var cg = contactOffset + ci;
                ref var manifold = ref contact.Manifold;
                var pointCount = manifold.PointCount;
                var points = manifold.Points.AsSpan;

                if (pointCount >= 1)
                {
                    points[0].NormalImpulse = cPoint0NormalImpulse[cg];
                    points[0].TangentImpulse = cPoint0TangentImpulse[cg];
                }

                if (pointCount >= 2)
                {
                    points[1].NormalImpulse = cPoint1NormalImpulse[cg];
                    points[1].TangentImpulse = cPoint1TangentImpulse[cg];
                }
            }
        }
    }

    private void SolveJointIslands(
        int islandCount,
        in SolverData data,
        bool prediction,
        Vector2[] solvedPositions,
        float[] solvedAngles,
        Vector2[] linearVelocities,
        float[] angularVelocities,
        bool[] sleepStatus)
    {
        if (islandCount <= 0)
            return;

        var span = CollectionsMarshal.AsSpan(Islands);
        for (var i = 0; i < islandCount; i++)
        {
            ref var island = ref span[i];
            if (island.Joints.Count > 0)
            {
                SolveIsland(ref island, in data, prediction, solvedPositions, solvedAngles,
                    linearVelocities, angularVelocities, sleepStatus);
            }
        }
    }

    private void CompareShadowResults(
        int packedIslandCount,
        Vector2[] solvedPositions,
        float[] solvedAngles,
        Vector2[] linearVelocities,
        float[] angularVelocities,
        bool[] sleepStatus)
    {
        var islands = Islands;
        var bodyOffsets = _soa.IslandBodyOffsets.Items;
        var bodyCounts = _soa.IslandBodyCounts.Items;
        var contactOffsets = _soa.IslandContactOffsets.Items;
        var contactCounts = _soa.IslandContactCounts.Items;
        var outIslandPosSolved = _soa.OutIslandPosSolved.Items;

        var bodyLinVelX = _soa.BodyLinVelX.Items;
        var bodyLinVelY = _soa.BodyLinVelY.Items;
        var bodyAngVel = _soa.BodyAngVel.Items;
        var bodySleepTime = _soa.BodySleepTime.Items;
        var outSleepStatus = _soa.OutSleepStatus.Items;
        var outSolvedPosX = _soa.OutSolvedPosX.Items;
        var outSolvedPosY = _soa.OutSolvedPosY.Items;
        var outSolvedAngle = _soa.OutSolvedAngle.Items;
        var bodyHasParent = _soa.BodyHasParent.Items;

        var cPoint0NormalImpulse = _soa.CPoint0NormalImpulse.Items;
        var cPoint0TangentImpulse = _soa.CPoint0TangentImpulse.Items;
        var cPoint1NormalImpulse = _soa.CPoint1NormalImpulse.Items;
        var cPoint1TangentImpulse = _soa.CPoint1TangentImpulse.Items;

        for (var desc = 0; desc < packedIslandCount; desc++)
        {
            var islandIndex = _packedIslandToIsland[desc];
            var island = islands[islandIndex];
            var offset = island.Offset;
            var bodyOffset = (int) bodyOffsets[desc];
            var bodyCount = (int) bodyCounts[desc];
            var contactOffset = (int) contactOffsets[desc];
            var contactCount = (int) contactCounts[desc];

            var islandMismatch = island.PositionSolved != (outIslandPosSolved[desc] != 0);

            for (var bi = 0; bi < bodyCount; bi++)
            {
                var g = bodyOffset + bi;
                var body = island.Bodies[bi].Comp1;

                var velXd = MathF.Abs(linearVelocities[offset + bi].X - bodyLinVelX[g]);
                var velYd = MathF.Abs(linearVelocities[offset + bi].Y - bodyLinVelY[g]);
                var angVd = MathF.Abs(angularVelocities[offset + bi] - bodyAngVel[g]);
                var velDiff = MathF.Max(MathF.Max(velXd, velYd), angVd);
                UpdateMax(ref _solverMaxVelDiff, velDiff);
                if (velDiff > ShadowTolerance)
                    islandMismatch = true;

                if (body.BodyType != BodyType.Static)
                {
                    if (bodyHasParent[g] != 0)
                    {
                        var posXd = MathF.Abs(solvedPositions[offset + bi].X - outSolvedPosX[g]);
                        var posYd = MathF.Abs(solvedPositions[offset + bi].Y - outSolvedPosY[g]);
                        var posDiff = MathF.Max(posXd, posYd);
                        var angleDiff = MathF.Abs(solvedAngles[offset + bi] - outSolvedAngle[g]);
                        UpdateMax(ref _solverMaxPosDiff, posDiff);
                        UpdateMax(ref _solverMaxAngleDiff, angleDiff);
                        if (posDiff > ShadowTolerance || angleDiff > ShadowTolerance)
                            islandMismatch = true;
                    }

                    if (MathF.Abs(body.SleepTime - bodySleepTime[g]) > ShadowTolerance)
                        islandMismatch = true;
                }

                if (sleepStatus[offset + bi] != (outSleepStatus[g] != 0))
                    islandMismatch = true;
            }

            for (var ci = 0; ci < contactCount; ci++)
            {
                var contact = island.Contacts[ci];
                var cg = contactOffset + ci;
                var manifold = contact.Manifold;
                var pointCount = manifold.PointCount;
                var points = manifold.Points.AsSpan;

                if (pointCount >= 1)
                {
                    var diffN = MathF.Abs(points[0].NormalImpulse - cPoint0NormalImpulse[cg]);
                    var diffT = MathF.Abs(points[0].TangentImpulse - cPoint0TangentImpulse[cg]);
                    var diff = MathF.Max(diffN, diffT);
                    UpdateMax(ref _solverMaxImpulseDiff, diff);
                    if (diff > ShadowTolerance)
                        islandMismatch = true;
                }

                if (pointCount >= 2)
                {
                    var diffN = MathF.Abs(points[1].NormalImpulse - cPoint1NormalImpulse[cg]);
                    var diffT = MathF.Abs(points[1].TangentImpulse - cPoint1TangentImpulse[cg]);
                    var diff = MathF.Max(diffN, diffT);
                    UpdateMax(ref _solverMaxImpulseDiff, diff);
                    if (diff > ShadowTolerance)
                        islandMismatch = true;
                }
            }

            Interlocked.Increment(ref _solverShadowChecks);
            if (islandMismatch)
            {
                Interlocked.Increment(ref _solverShadowMismatches);
                if (!_solverShadowMismatchLogged)
                {
                    _solverShadowMismatchLogged = true;
                    Log.Warning($"Physics solver shadow mismatch on island {islandIndex}.");
                }
            }
        }
    }

    private static void UpdateMax(ref float target, float value)
    {
        if (value > target)
            target = value;
    }

    internal override bool TrySolveIslandsNative(
        float frameTime,
        float dtRatio,
        float invDt,
        bool prediction,
        in SolverData data,
        int islandCount,
        int totalBodies,
        Vector2[] solvedPositions,
        float[] solvedAngles,
        Vector2[] linearVelocities,
        float[] angularVelocities,
        bool[] sleepStatus)
    {
        var mode = _solverNativeMode;
        if (mode != 1 && mode != 2 && mode != 3)
            return false;
        if (islandCount <= 0)
            return false;

        if (mode == 1 || mode == 2)
        {
            if (!EnsureNativeLibrary())
            {
                Interlocked.Increment(ref _solverFallbacks);
                return false;
            }
        }

        if (!PrepareJointFreeIslands(islandCount, out var packedIslandCount, out var packedBodyCount,
                out var packedContactCount, out var maxContactsPerIsland))
        {
            return false;
        }

        if (packedIslandCount == 0)
            return false;

        var settings = new SolveSettings(in data, Gravity, prediction);

        if (mode == 1)
        {
            if (!PackIslandRange(0, packedIslandCount, validate: false))
            {
                Interlocked.Increment(ref _solverFallbacks);
                return true;
            }

            RunSolveIslandsBaselineJob(islandCount);

            if (!RunSolverSlices(mode, packedIslandCount, packedBodyCount, packedContactCount,
                    maxContactsPerIsland, in settings, solvedPositions, solvedAngles,
                    linearVelocities, angularVelocities, sleepStatus))
            {
                Interlocked.Increment(ref _solverFallbacks);
                return true;
            }

            CompareShadowResults(packedIslandCount, solvedPositions, solvedAngles,
                linearVelocities, angularVelocities, sleepStatus);
            Interlocked.Add(ref _solverSolvedIslands, packedIslandCount);
            Interlocked.Add(ref _solverNativeIslands, packedIslandCount);
            return true;
        }

        if (!RunSolverSlices(mode, packedIslandCount, packedBodyCount, packedContactCount,
                maxContactsPerIsland, in settings, solvedPositions, solvedAngles,
                linearVelocities, angularVelocities, sleepStatus))
        {
            Interlocked.Increment(ref _solverFallbacks);
            return false;
        }

        SolveJointIslands(islandCount, in data, prediction, solvedPositions, solvedAngles,
            linearVelocities, angularVelocities, sleepStatus);

        Interlocked.Add(ref _solverSolvedIslands, packedIslandCount);
        if (mode == 2)
            Interlocked.Add(ref _solverNativeIslands, packedIslandCount);
        else
            Interlocked.Add(ref _solverCSharpIslands, packedIslandCount);

        return true;
    }
}

internal sealed class PhysicsSoaBuffers : IDisposable
{
    public readonly PhysicsPinnedBuffer<uint> IslandBodyOffsets = new();
    public readonly PhysicsPinnedBuffer<uint> IslandBodyCounts = new();
    public readonly PhysicsPinnedBuffer<uint> IslandContactOffsets = new();
    public readonly PhysicsPinnedBuffer<uint> IslandContactCounts = new();
    public readonly PhysicsPinnedBuffer<uint> IslandFlags = new();
    public readonly PhysicsPinnedBuffer<byte> OutIslandPosSolved = new();

    public readonly PhysicsPinnedBuffer<float> BodyPosX = new();
    public readonly PhysicsPinnedBuffer<float> BodyPosY = new();
    public readonly PhysicsPinnedBuffer<float> BodyAngle = new();
    public readonly PhysicsPinnedBuffer<float> BodyLinVelX = new();
    public readonly PhysicsPinnedBuffer<float> BodyLinVelY = new();
    public readonly PhysicsPinnedBuffer<float> BodyAngVel = new();
    public readonly PhysicsPinnedBuffer<float> BodyLocalCenterX = new();
    public readonly PhysicsPinnedBuffer<float> BodyLocalCenterY = new();
    public readonly PhysicsPinnedBuffer<float> BodyForceX = new();
    public readonly PhysicsPinnedBuffer<float> BodyForceY = new();
    public readonly PhysicsPinnedBuffer<float> BodyTorque = new();
    public readonly PhysicsPinnedBuffer<float> BodyInvMass = new();
    public readonly PhysicsPinnedBuffer<float> BodyInvI = new();
    public readonly PhysicsPinnedBuffer<float> BodyLinDamp = new();
    public readonly PhysicsPinnedBuffer<float> BodyAngDamp = new();
    public readonly PhysicsPinnedBuffer<float> BodySleepTime = new();
    public readonly PhysicsPinnedBuffer<byte> BodyType = new();
    public readonly PhysicsPinnedBuffer<byte> BodyFlags = new();
    public readonly PhysicsPinnedBuffer<byte> OutSleepStatus = new();

    public readonly PhysicsPinnedBuffer<float> BodyParentRot = new();
    public readonly PhysicsPinnedBuffer<float> BodyParentInvM11 = new();
    public readonly PhysicsPinnedBuffer<float> BodyParentInvM12 = new();
    public readonly PhysicsPinnedBuffer<float> BodyParentInvM21 = new();
    public readonly PhysicsPinnedBuffer<float> BodyParentInvM22 = new();
    public readonly PhysicsPinnedBuffer<float> BodyParentInvM31 = new();
    public readonly PhysicsPinnedBuffer<float> BodyParentInvM32 = new();
    public readonly PhysicsPinnedBuffer<float> BodyOrigLocalPosX = new();
    public readonly PhysicsPinnedBuffer<float> BodyOrigLocalPosY = new();
    public readonly PhysicsPinnedBuffer<float> BodyOrigLocalRot = new();
    public readonly PhysicsPinnedBuffer<byte> BodyHasParent = new();
    public readonly PhysicsPinnedBuffer<float> OutSolvedPosX = new();
    public readonly PhysicsPinnedBuffer<float> OutSolvedPosY = new();
    public readonly PhysicsPinnedBuffer<float> OutSolvedAngle = new();

    public readonly PhysicsPinnedBuffer<uint> CIndexA = new();
    public readonly PhysicsPinnedBuffer<uint> CIndexB = new();
    public readonly PhysicsPinnedBuffer<float> CInvMassA = new();
    public readonly PhysicsPinnedBuffer<float> CInvMassB = new();
    public readonly PhysicsPinnedBuffer<float> CInvIA = new();
    public readonly PhysicsPinnedBuffer<float> CInvIB = new();
    public readonly PhysicsPinnedBuffer<float> CFriction = new();
    public readonly PhysicsPinnedBuffer<float> CRestitution = new();
    public readonly PhysicsPinnedBuffer<float> CTangentSpeed = new();
    public readonly PhysicsPinnedBuffer<float> CRadiusA = new();
    public readonly PhysicsPinnedBuffer<float> CRadiusB = new();
    public readonly PhysicsPinnedBuffer<float> CLocalNormalX = new();
    public readonly PhysicsPinnedBuffer<float> CLocalNormalY = new();
    public readonly PhysicsPinnedBuffer<float> CLocalPointX = new();
    public readonly PhysicsPinnedBuffer<float> CLocalPointY = new();
    public readonly PhysicsPinnedBuffer<float> CPoint0LocalX = new();
    public readonly PhysicsPinnedBuffer<float> CPoint0LocalY = new();
    public readonly PhysicsPinnedBuffer<float> CPoint1LocalX = new();
    public readonly PhysicsPinnedBuffer<float> CPoint1LocalY = new();
    public readonly PhysicsPinnedBuffer<float> CPoint0NormalImpulse = new();
    public readonly PhysicsPinnedBuffer<float> CPoint0TangentImpulse = new();
    public readonly PhysicsPinnedBuffer<float> CPoint1NormalImpulse = new();
    public readonly PhysicsPinnedBuffer<float> CPoint1TangentImpulse = new();
    public readonly PhysicsPinnedBuffer<byte> CManifoldType = new();
    public readonly PhysicsPinnedBuffer<byte> CPointCount = new();

    private readonly IDisposable[] _all;

    public PhysicsSoaBuffers()
    {
        _all = new IDisposable[]
        {
            IslandBodyOffsets, IslandBodyCounts, IslandContactOffsets, IslandContactCounts, IslandFlags, OutIslandPosSolved,
            BodyPosX, BodyPosY, BodyAngle, BodyLinVelX, BodyLinVelY, BodyAngVel, BodyLocalCenterX, BodyLocalCenterY,
            BodyForceX, BodyForceY, BodyTorque, BodyInvMass, BodyInvI, BodyLinDamp, BodyAngDamp, BodySleepTime,
            BodyType, BodyFlags, OutSleepStatus, BodyParentRot, BodyParentInvM11, BodyParentInvM12, BodyParentInvM21,
            BodyParentInvM22, BodyParentInvM31, BodyParentInvM32, BodyOrigLocalPosX, BodyOrigLocalPosY, BodyOrigLocalRot,
            BodyHasParent, OutSolvedPosX, OutSolvedPosY, OutSolvedAngle, CIndexA, CIndexB, CInvMassA, CInvMassB,
            CInvIA, CInvIB, CFriction, CRestitution, CTangentSpeed, CRadiusA, CRadiusB, CLocalNormalX, CLocalNormalY,
            CLocalPointX, CLocalPointY, CPoint0LocalX, CPoint0LocalY, CPoint1LocalX, CPoint1LocalY,
            CPoint0NormalImpulse, CPoint0TangentImpulse, CPoint1NormalImpulse, CPoint1TangentImpulse,
            CManifoldType, CPointCount,
        };
    }

    public void EnsureCapacity(int islandCount, int bodyCount, int contactCount, int scratchCap)
    {
        IslandBodyOffsets.EnsureCapacity(islandCount);
        IslandBodyCounts.EnsureCapacity(islandCount);
        IslandContactOffsets.EnsureCapacity(islandCount);
        IslandContactCounts.EnsureCapacity(islandCount);
        IslandFlags.EnsureCapacity(islandCount);
        OutIslandPosSolved.EnsureCapacity(islandCount);

        BodyPosX.EnsureCapacity(bodyCount);
        BodyPosY.EnsureCapacity(bodyCount);
        BodyAngle.EnsureCapacity(bodyCount);
        BodyLinVelX.EnsureCapacity(bodyCount);
        BodyLinVelY.EnsureCapacity(bodyCount);
        BodyAngVel.EnsureCapacity(bodyCount);
        BodyLocalCenterX.EnsureCapacity(bodyCount);
        BodyLocalCenterY.EnsureCapacity(bodyCount);
        BodyForceX.EnsureCapacity(bodyCount);
        BodyForceY.EnsureCapacity(bodyCount);
        BodyTorque.EnsureCapacity(bodyCount);
        BodyInvMass.EnsureCapacity(bodyCount);
        BodyInvI.EnsureCapacity(bodyCount);
        BodyLinDamp.EnsureCapacity(bodyCount);
        BodyAngDamp.EnsureCapacity(bodyCount);
        BodySleepTime.EnsureCapacity(bodyCount);
        BodyType.EnsureCapacity(bodyCount);
        BodyFlags.EnsureCapacity(bodyCount);
        OutSleepStatus.EnsureCapacity(bodyCount);

        BodyParentRot.EnsureCapacity(bodyCount);
        BodyParentInvM11.EnsureCapacity(bodyCount);
        BodyParentInvM12.EnsureCapacity(bodyCount);
        BodyParentInvM21.EnsureCapacity(bodyCount);
        BodyParentInvM22.EnsureCapacity(bodyCount);
        BodyParentInvM31.EnsureCapacity(bodyCount);
        BodyParentInvM32.EnsureCapacity(bodyCount);
        BodyOrigLocalPosX.EnsureCapacity(bodyCount);
        BodyOrigLocalPosY.EnsureCapacity(bodyCount);
        BodyOrigLocalRot.EnsureCapacity(bodyCount);
        BodyHasParent.EnsureCapacity(bodyCount);
        OutSolvedPosX.EnsureCapacity(bodyCount);
        OutSolvedPosY.EnsureCapacity(bodyCount);
        OutSolvedAngle.EnsureCapacity(bodyCount);

        CIndexA.EnsureCapacity(contactCount);
        CIndexB.EnsureCapacity(contactCount);
        CInvMassA.EnsureCapacity(contactCount);
        CInvMassB.EnsureCapacity(contactCount);
        CInvIA.EnsureCapacity(contactCount);
        CInvIB.EnsureCapacity(contactCount);
        CFriction.EnsureCapacity(contactCount);
        CRestitution.EnsureCapacity(contactCount);
        CTangentSpeed.EnsureCapacity(contactCount);
        CRadiusA.EnsureCapacity(contactCount);
        CRadiusB.EnsureCapacity(contactCount);
        CLocalNormalX.EnsureCapacity(contactCount);
        CLocalNormalY.EnsureCapacity(contactCount);
        CLocalPointX.EnsureCapacity(contactCount);
        CLocalPointY.EnsureCapacity(contactCount);
        CPoint0LocalX.EnsureCapacity(contactCount);
        CPoint0LocalY.EnsureCapacity(contactCount);
        CPoint1LocalX.EnsureCapacity(contactCount);
        CPoint1LocalY.EnsureCapacity(contactCount);
        CPoint0NormalImpulse.EnsureCapacity(contactCount);
        CPoint0TangentImpulse.EnsureCapacity(contactCount);
        CPoint1NormalImpulse.EnsureCapacity(contactCount);
        CPoint1TangentImpulse.EnsureCapacity(contactCount);
        CManifoldType.EnsureCapacity(contactCount);
        CPointCount.EnsureCapacity(contactCount);
    }

    public void Dispose()
    {
        for (var i = 0; i < _all.Length; i++)
            _all[i].Dispose();
    }
}

internal static class PhysicsSoaSolver
{
    private readonly struct Pv2
    {
        public readonly float X;
        public readonly float Y;

        public Pv2(float x, float y)
        {
            X = x;
            Y = y;
        }
    }

    private readonly struct Pxf
    {
        public readonly float PosX;
        public readonly float PosY;
        public readonly float C;
        public readonly float S;

        public Pxf(float posX, float posY, float c, float s)
        {
            PosX = posX;
            PosY = posY;
            C = c;
            S = s;
        }
    }

    private static float AbsF(float x) => x < 0.0f ? -x : x;

    private static float MinF(float a, float b) => a < b ? a : b;

    private static float MaxF(float a, float b) => a > b ? a : b;

    private static float ClampF(float x, float lo, float hi)
    {
        if (x < lo)
            return lo;
        if (x > hi)
            return hi;
        return x;
    }

    private static Pv2 VAdd(Pv2 a, Pv2 b) => new(a.X + b.X, a.Y + b.Y);

    private static Pv2 VSub(Pv2 a, Pv2 b) => new(a.X - b.X, a.Y - b.Y);

    private static Pv2 VMul(Pv2 a, float s) => new(a.X * s, a.Y * s);

    private static Pv2 VNeg(Pv2 a) => new(0.0f - a.X, 0.0f - a.Y);

    private static float VDot(Pv2 a, Pv2 b) => a.X * b.X + a.Y * b.Y;

    private static float CrossVv(Pv2 a, Pv2 b) => a.X * b.Y - a.Y * b.X;

    private static Pv2 CrossSv(float s, Pv2 a) => new((0.0f - s) * a.Y, s * a.X);

    private static Pv2 CrossVs(Pv2 a, float s) => new(s * a.Y, (0.0f - s) * a.X);

    private static Pv2 RotateVec(float c, float s, Pv2 v) => new(c * v.X - s * v.Y, s * v.X + c * v.Y);

    private static Pv2 XfMulPoint(Pxf xf, Pv2 v) =>
        new((xf.C * v.X - xf.S * v.Y) + xf.PosX, (xf.S * v.X + xf.C * v.Y) + xf.PosY);

    private static Pv2 MatMul(float mx, float my, float mz, float mw, Pv2 v) =>
        new(mx * v.X + my * v.Y, mz * v.X + mw * v.Y);

    private static bool CloseToPercent(float a, float b)
    {
        var aa = AbsF(a);
        var bb = AbsF(b);
        var m = aa > bb ? aa : bb;
        var scaled = (double) m * 0.00001;
        var eps = scaled > 0.00001 ? scaled : 0.00001;
        var diff = (double) AbsF(a - b);
        return diff <= eps;
    }

    private static void SetSleepTime(float[] sleepTime, int idx, float value)
    {
        var old = sleepTime[idx];
        if (!CloseToPercent(value, old))
            sleepTime[idx] = value;
    }

    private static void InitializeManifold(
        byte manifoldType,
        uint pointCount,
        Pxf xfA,
        Pxf xfB,
        float radiusA,
        float radiusB,
        Pv2 localNormal,
        Pv2 localPoint,
        Pv2 localPoint0,
        Pv2 localPoint1,
        out Pv2 normal,
        out Pv2 p0,
        out Pv2 p1)
    {
        normal = new Pv2(0.0f, 0.0f);
        p0 = new Pv2(0.0f, 0.0f);
        p1 = new Pv2(0.0f, 0.0f);
        if (pointCount == 0)
            return;

        if (manifoldType == PhysicsCoreAbi.ManifoldTypeCircles)
        {
            normal = new Pv2(1.0f, 0.0f);
            var pointA = XfMulPoint(xfA, localPoint);
            var pointB = XfMulPoint(xfB, localPoint0);
            var diff = VSub(pointB, pointA);
            var lenSq = diff.X * diff.X + diff.Y * diff.Y;
            if (lenSq > 0.0f)
            {
                var length = MathF.Sqrt(lenSq);
                normal = new Pv2(diff.X / length, diff.Y / length);
            }

            var cA = VAdd(pointA, VMul(normal, radiusA));
            var cB = VSub(pointB, VMul(normal, radiusB));
            p0 = VMul(VAdd(cA, cB), 0.5f);
        }
        else if (manifoldType == PhysicsCoreAbi.ManifoldTypeFaceA)
        {
            normal = RotateVec(xfA.C, xfA.S, localNormal);
            var planePoint = XfMulPoint(xfA, localPoint);
            var clip0 = XfMulPoint(xfB, localPoint0);
            var cA0 = VAdd(clip0, VMul(normal, radiusA - VDot(VSub(clip0, planePoint), normal)));
            var cB0 = VSub(clip0, VMul(normal, radiusB));
            p0 = VMul(VAdd(cA0, cB0), 0.5f);
            if (pointCount >= 2)
            {
                var clip1 = XfMulPoint(xfB, localPoint1);
                var cA1 = VAdd(clip1, VMul(normal, radiusA - VDot(VSub(clip1, planePoint), normal)));
                var cB1 = VSub(clip1, VMul(normal, radiusB));
                p1 = VMul(VAdd(cA1, cB1), 0.5f);
            }
        }
        else if (manifoldType == PhysicsCoreAbi.ManifoldTypeFaceB)
        {
            normal = RotateVec(xfB.C, xfB.S, localNormal);
            var planePoint = XfMulPoint(xfB, localPoint);
            var clip0 = XfMulPoint(xfA, localPoint0);
            var cB0 = VAdd(clip0, VMul(normal, radiusB - VDot(VSub(clip0, planePoint), normal)));
            var cA0 = VSub(clip0, VMul(normal, radiusA));
            p0 = VMul(VAdd(cA0, cB0), 0.5f);
            if (pointCount >= 2)
            {
                var clip1 = XfMulPoint(xfA, localPoint1);
                var cB1 = VAdd(clip1, VMul(normal, radiusB - VDot(VSub(clip1, planePoint), normal)));
                var cA1 = VSub(clip1, VMul(normal, radiusA));
                p1 = VMul(VAdd(cA1, cB1), 0.5f);
            }

            normal = VNeg(normal);
        }
    }

    private static void PositionSolverManifoldInit(
        byte manifoldType,
        uint index,
        Pxf xfA,
        Pxf xfB,
        float radiusA,
        float radiusB,
        Pv2 localNormal,
        Pv2 localPoint,
        Pv2 localPoint0,
        Pv2 localPoint1,
        out Pv2 normal,
        out Pv2 point,
        out float separation)
    {
        normal = new Pv2(0.0f, 0.0f);
        point = new Pv2(0.0f, 0.0f);
        separation = 0.0f;

        if (manifoldType == PhysicsCoreAbi.ManifoldTypeCircles)
        {
            var pointA = XfMulPoint(xfA, localPoint);
            var pointB = XfMulPoint(xfB, localPoint0);
            var diff = VSub(pointB, pointA);
            normal = diff;
            if (normal.X != 0.0f || normal.Y != 0.0f)
            {
                var length = MathF.Sqrt(normal.X * normal.X + normal.Y * normal.Y);
                normal = new Pv2(normal.X / length, normal.Y / length);
            }

            point = VMul(VAdd(pointA, pointB), 0.5f);
            separation = VDot(diff, normal) - radiusA - radiusB;
        }
        else if (manifoldType == PhysicsCoreAbi.ManifoldTypeFaceA)
        {
            normal = RotateVec(xfA.C, xfA.S, localNormal);
            var planePoint = XfMulPoint(xfA, localPoint);
            var clipPoint = index == 0 ? XfMulPoint(xfB, localPoint0) : XfMulPoint(xfB, localPoint1);
            separation = VDot(VSub(clipPoint, planePoint), normal) - radiusA - radiusB;
            point = clipPoint;
        }
        else if (manifoldType == PhysicsCoreAbi.ManifoldTypeFaceB)
        {
            normal = RotateVec(xfB.C, xfB.S, localNormal);
            var planePoint = XfMulPoint(xfB, localPoint);
            var clipPoint = index == 0 ? XfMulPoint(xfA, localPoint0) : XfMulPoint(xfA, localPoint1);
            separation = VDot(VSub(clipPoint, planePoint), normal) - radiusA - radiusB;
            point = clipPoint;
            normal = VNeg(normal);
        }
    }

    private static void SolveTangentPoint(
        Pv2 vA,
        float wA,
        Pv2 vB,
        float wB,
        float mA,
        float iA,
        float mB,
        float iB,
        Pv2 tangent,
        float friction,
        float tangentSpeed,
        Pv2 relA,
        Pv2 relB,
        float normalImpulse,
        float tangentMass,
        float tangentImpulse,
        out Pv2 outVA,
        out float outWA,
        out Pv2 outVB,
        out float outWB,
        out float outTangentImpulse)
    {
        var dv = VSub(VSub(VAdd(vB, CrossSv(wB, relB)), vA), CrossSv(wA, relA));
        var vt = VDot(dv, tangent) - tangentSpeed;
        var lambda0 = tangentMass * (0.0f - vt);
        var maxFriction = friction * normalImpulse;
        var newImpulse = ClampF(tangentImpulse + lambda0, 0.0f - maxFriction, maxFriction);
        var lambda = newImpulse - tangentImpulse;
        var p = VMul(tangent, lambda);
        outVA = VSub(vA, VMul(p, mA));
        outWA = wA - iA * CrossVv(relA, p);
        outVB = VAdd(vB, VMul(p, mB));
        outWB = wB + iB * CrossVv(relB, p);
        outTangentImpulse = newImpulse;
    }

    private static void SolveNormalPoint(
        Pv2 vA,
        float wA,
        Pv2 vB,
        float wB,
        float mA,
        float iA,
        float mB,
        float iB,
        Pv2 normal,
        Pv2 relA,
        Pv2 relB,
        float normalMass,
        float velocityBias,
        float normalImpulse,
        out Pv2 outVA,
        out float outWA,
        out Pv2 outVB,
        out float outWB,
        out float outNormalImpulse)
    {
        var dv = VSub(VSub(VAdd(vB, CrossSv(wB, relB)), vA), CrossSv(wA, relA));
        var vn = VDot(dv, normal);
        var lambda0 = (0.0f - normalMass) * (vn - velocityBias);
        var candidate = normalImpulse + lambda0;
        var newImpulse = candidate > 0.0f ? candidate : 0.0f;
        var lambda = newImpulse - normalImpulse;
        var p = VMul(normal, lambda);
        outVA = VSub(vA, VMul(p, mA));
        outWA = wA - iA * CrossVv(relA, p);
        outVB = VAdd(vB, VMul(p, mB));
        outWB = wB + iB * CrossVv(relB, p);
        outNormalImpulse = newImpulse;
    }

    private static bool SolvePositionConstraints(
        PhysicsSoaBuffers b,
        in PhysicsSystem.SolveSettings s,
        uint bodyOffset,
        uint contactOffset,
        uint contactCount)
    {
        var bodyPosX = b.BodyPosX.Items;
        var bodyPosY = b.BodyPosY.Items;
        var bodyAngle = b.BodyAngle.Items;
        var bodyLocalCenterX = b.BodyLocalCenterX.Items;
        var bodyLocalCenterY = b.BodyLocalCenterY.Items;

        var cIndexA = b.CIndexA.Items;
        var cIndexB = b.CIndexB.Items;
        var cInvMassA = b.CInvMassA.Items;
        var cInvMassB = b.CInvMassB.Items;
        var cInvIA = b.CInvIA.Items;
        var cInvIB = b.CInvIB.Items;
        var cRadiusA = b.CRadiusA.Items;
        var cRadiusB = b.CRadiusB.Items;
        var cLocalNormalX = b.CLocalNormalX.Items;
        var cLocalNormalY = b.CLocalNormalY.Items;
        var cLocalPointX = b.CLocalPointX.Items;
        var cLocalPointY = b.CLocalPointY.Items;
        var cPoint0LocalX = b.CPoint0LocalX.Items;
        var cPoint0LocalY = b.CPoint0LocalY.Items;
        var cPoint1LocalX = b.CPoint1LocalX.Items;
        var cPoint1LocalY = b.CPoint1LocalY.Items;
        var cManifoldType = b.CManifoldType.Items;
        var cPointCount = b.CPointCount.Items;

        var minSeparation = 0.0f;
        for (uint ci = 0; ci < contactCount; ci++)
        {
            var cg = contactOffset + ci;
            var idxA = cIndexA[cg];
            var idxB = cIndexB[cg];
            var gA = bodyOffset + idxA;
            var gB = bodyOffset + idxB;
            var localCenterA = new Pv2(bodyLocalCenterX[gA], bodyLocalCenterY[gA]);
            var localCenterB = new Pv2(bodyLocalCenterX[gB], bodyLocalCenterY[gB]);
            var mA = cInvMassA[cg];
            var iA = cInvIA[cg];
            var mB = cInvMassB[cg];
            var iB = cInvIB[cg];
            var pointCount = cPointCount[cg];
            var radiusA = cRadiusA[cg];
            var radiusB = cRadiusB[cg];
            var manifoldType = cManifoldType[cg];
            var localNormal = new Pv2(cLocalNormalX[cg], cLocalNormalY[cg]);
            var localPoint = new Pv2(cLocalPointX[cg], cLocalPointY[cg]);
            var localPoint0 = new Pv2(cPoint0LocalX[cg], cPoint0LocalY[cg]);
            var localPoint1 = new Pv2(cPoint1LocalX[cg], cPoint1LocalY[cg]);

            var centerAX = bodyPosX[gA];
            var centerAY = bodyPosY[gA];
            var angleA = bodyAngle[gA];
            var centerBX = bodyPosX[gB];
            var centerBY = bodyPosY[gB];
            var angleB = bodyAngle[gB];

            for (uint j = 0; j < pointCount; j++)
            {
                var qaC = MathF.Cos(angleA);
                var qaS = MathF.Sin(angleA);
                var lcRotA = RotateVec(qaC, qaS, localCenterA);
                var xfA = new Pxf(centerAX - lcRotA.X, centerAY - lcRotA.Y, qaC, qaS);

                var qbC = MathF.Cos(angleB);
                var qbS = MathF.Sin(angleB);
                var lcRotB = RotateVec(qbC, qbS, localCenterB);
                var xfB = new Pxf(centerBX - lcRotB.X, centerBY - lcRotB.Y, qbC, qbS);

                PositionSolverManifoldInit(manifoldType, j, xfA, xfB, radiusA, radiusB,
                    localNormal, localPoint, localPoint0, localPoint1,
                    out var normal, out var point, out var separation);

                var rA = VSub(point, new Pv2(centerAX, centerAY));
                var rB = VSub(point, new Pv2(centerBX, centerBY));
                minSeparation = MinF(minSeparation, separation);
                var cVal = ClampF(s.Baumgarte * (separation + s.LinearSlop),
                    0.0f - s.MaxLinearCorrection, 0.0f);
                var rnA = CrossVv(rA, normal);
                var rnB = CrossVv(rB, normal);
                var kVal = mA + mB + iA * rnA * rnA + iB * rnB * rnB;
                var impulse = kVal > 0.0f ? (0.0f - cVal) / kVal : 0.0f;
                var p = VMul(normal, impulse);
                centerAX = centerAX - p.X * mA;
                centerAY = centerAY - p.Y * mA;
                angleA = angleA - iA * CrossVv(rA, p);
                centerBX = centerBX + p.X * mB;
                centerBY = centerBY + p.Y * mB;
                angleB = angleB + iB * CrossVv(rB, p);
            }

            bodyPosX[gA] = centerAX;
            bodyPosY[gA] = centerAY;
            bodyAngle[gA] = angleA;
            bodyPosX[gB] = centerBX;
            bodyPosY[gB] = centerBY;
            bodyAngle[gB] = angleB;
        }

        return minSeparation >= 0.0f - (3.0f * s.LinearSlop);
    }

    private static void SolveIsland(
        PhysicsSoaBuffers b,
        in PhysicsSystem.SolveSettings s,
        int isl,
        uint bodyOffset,
        uint bodyCount,
        uint contactOffset,
        uint contactCount,
        uint islandFlags,
        RawContactScratch[] scratch)
    {
        var bodyPosX = b.BodyPosX.Items;
        var bodyPosY = b.BodyPosY.Items;
        var bodyAngle = b.BodyAngle.Items;
        var bodyLinVelX = b.BodyLinVelX.Items;
        var bodyLinVelY = b.BodyLinVelY.Items;
        var bodyAngVel = b.BodyAngVel.Items;
        var bodyLocalCenterX = b.BodyLocalCenterX.Items;
        var bodyLocalCenterY = b.BodyLocalCenterY.Items;
        var bodyForceX = b.BodyForceX.Items;
        var bodyForceY = b.BodyForceY.Items;
        var bodyTorque = b.BodyTorque.Items;
        var bodyInvMass = b.BodyInvMass.Items;
        var bodyInvI = b.BodyInvI.Items;
        var bodyLinDamp = b.BodyLinDamp.Items;
        var bodyAngDamp = b.BodyAngDamp.Items;
        var bodySleepTime = b.BodySleepTime.Items;
        var bodyType = b.BodyType.Items;
        var bodyFlags = b.BodyFlags.Items;
        var outSleepStatus = b.OutSleepStatus.Items;

        var cIndexA = b.CIndexA.Items;
        var cIndexB = b.CIndexB.Items;
        var cInvMassA = b.CInvMassA.Items;
        var cInvMassB = b.CInvMassB.Items;
        var cInvIA = b.CInvIA.Items;
        var cInvIB = b.CInvIB.Items;
        var cFriction = b.CFriction.Items;
        var cRestitution = b.CRestitution.Items;
        var cTangentSpeed = b.CTangentSpeed.Items;
        var cRadiusA = b.CRadiusA.Items;
        var cRadiusB = b.CRadiusB.Items;
        var cLocalNormalX = b.CLocalNormalX.Items;
        var cLocalNormalY = b.CLocalNormalY.Items;
        var cLocalPointX = b.CLocalPointX.Items;
        var cLocalPointY = b.CLocalPointY.Items;
        var cPoint0LocalX = b.CPoint0LocalX.Items;
        var cPoint0LocalY = b.CPoint0LocalY.Items;
        var cPoint1LocalX = b.CPoint1LocalX.Items;
        var cPoint1LocalY = b.CPoint1LocalY.Items;
        var cPoint0NormalImpulse = b.CPoint0NormalImpulse.Items;
        var cPoint0TangentImpulse = b.CPoint0TangentImpulse.Items;
        var cPoint1NormalImpulse = b.CPoint1NormalImpulse.Items;
        var cPoint1TangentImpulse = b.CPoint1TangentImpulse.Items;
        var cManifoldType = b.CManifoldType.Items;
        var cPointCount = b.CPointCount.Items;

        var sleepActive = s.SleepAllowed != 0 && s.Prediction == 0;

        // Stage 1: body preparation, velocity integration, damping, sleep predicate.
        for (uint bi = 0; bi < bodyCount; bi++)
        {
            var g = bodyOffset + bi;
            outSleepStatus[g] = 0;
            var btype = bodyType[g];
            var lvx = bodyLinVelX[g];
            var lvy = bodyLinVelY[g];
            var angv = bodyAngVel[g];
            if (sleepActive && btype != PhysicsCoreAbi.BodyTypeStatic)
            {
                var flags = bodyFlags[g];
                var allowed = (flags & PhysicsCoreAbi.BodyFlagSleepingAllowed) != 0;
                var angSq = angv * angv;
                var linSq = lvx * lvx + lvy * lvy;
                var mustReset = !allowed || angSq > s.AngularTolSqr || linSq > s.LinearTolSqr;
                outSleepStatus[g] = mustReset ? (byte) 1 : (byte) 0;
            }

            if (btype == PhysicsCoreAbi.BodyTypeDynamic)
            {
                var invm = bodyInvMass[g];
                var fx = bodyForceX[g];
                var fy = bodyForceY[g];
                var ft = s.FrameTime;
                float newLvx;
                float newLvy;
                if ((bodyFlags[g] & PhysicsCoreAbi.BodyFlagIgnoreGravity) != 0)
                {
                    newLvx = lvx + (fx * ft) * invm;
                    newLvy = lvy + (fy * ft) * invm;
                }
                else
                {
                    newLvx = lvx + (s.Gravity.X + fx * invm) * ft;
                    newLvy = lvy + (s.Gravity.Y + fy * invm) * ft;
                }

                var invi = bodyInvI[g];
                var torque = bodyTorque[g];
                var newAngv = angv + (invi * torque) * ft;
                var lind = bodyLinDamp[g];
                var angd = bodyAngDamp[g];
                var lfac = ClampF(1.0f - ft * lind, 0.0f, 1.0f);
                var afac = ClampF(1.0f - ft * angd, 0.0f, 1.0f);
                bodyLinVelX[g] = newLvx * lfac;
                bodyLinVelY[g] = newLvy * lfac;
                bodyAngVel[g] = newAngv * afac;
            }
        }

        // Stage 2: contact constraints init, warm start, velocity iterations, store impulses.
        if (contactCount > 0)
        {
            for (uint ci = 0; ci < contactCount; ci++)
            {
                var cg = contactOffset + ci;
                var idxA = cIndexA[cg];
                var idxB = cIndexB[cg];
                var invMa = cInvMassA[cg];
                var invMb = cInvMassB[cg];
                var invIa = cInvIA[cg];
                var invIb = cInvIB[cg];
                var friction = cFriction[cg];
                var restitution = cRestitution[cg];
                var tangentSpeed = cTangentSpeed[cg];
                var radiusA = cRadiusA[cg];
                var radiusB = cRadiusB[cg];
                var manifoldType = cManifoldType[cg];
                var pointCount = (uint) cPointCount[cg];
                var localNormal = new Pv2(cLocalNormalX[cg], cLocalNormalY[cg]);
                var localPoint = new Pv2(cLocalPointX[cg], cLocalPointY[cg]);
                var localPoint0 = new Pv2(cPoint0LocalX[cg], cPoint0LocalY[cg]);
                var localPoint1 = new Pv2(cPoint1LocalX[cg], cPoint1LocalY[cg]);

                var sc = new RawContactScratch
                {
                    Friction = friction,
                    TangentSpeed = tangentSpeed,
                    InvMassA = invMa,
                    InvMassB = invMb,
                    InvIA = invIa,
                    InvIB = invIb,
                    IndexA = idxA,
                    IndexB = idxB,
                    EffectivePointCount = pointCount,
                };

                if (s.WarmStarting != 0)
                {
                    sc.Point0NormalImpulse = s.DtRatio * cPoint0NormalImpulse[cg];
                    sc.Point0TangentImpulse = s.DtRatio * cPoint0TangentImpulse[cg];
                    if (pointCount == 2)
                    {
                        sc.Point1NormalImpulse = s.DtRatio * cPoint1NormalImpulse[cg];
                        sc.Point1TangentImpulse = s.DtRatio * cPoint1TangentImpulse[cg];
                    }
                }

                var gA = bodyOffset + idxA;
                var gB = bodyOffset + idxB;
                var centerA = new Pv2(bodyPosX[gA], bodyPosY[gA]);
                var centerB = new Pv2(bodyPosX[gB], bodyPosY[gB]);
                var angleA = bodyAngle[gA];
                var angleB = bodyAngle[gB];
                var linA = new Pv2(bodyLinVelX[gA], bodyLinVelY[gA]);
                var linB = new Pv2(bodyLinVelX[gB], bodyLinVelY[gB]);
                var angVelA = bodyAngVel[gA];
                var angVelB = bodyAngVel[gB];
                var lcA = new Pv2(bodyLocalCenterX[gA], bodyLocalCenterY[gA]);
                var lcB = new Pv2(bodyLocalCenterX[gB], bodyLocalCenterY[gB]);

                var qaC = MathF.Cos(angleA);
                var qaS = MathF.Sin(angleA);
                var lcRotA = RotateVec(qaC, qaS, lcA);
                var xfA = new Pxf(centerA.X - lcRotA.X, centerA.Y - lcRotA.Y, qaC, qaS);

                var qbC = MathF.Cos(angleB);
                var qbS = MathF.Sin(angleB);
                var lcRotB = RotateVec(qbC, qbS, lcB);
                var xfB = new Pxf(centerB.X - lcRotB.X, centerB.Y - lcRotB.Y, qbC, qbS);

                InitializeManifold(manifoldType, pointCount, xfA, xfB, radiusA, radiusB,
                    localNormal, localPoint, localPoint0, localPoint1,
                    out var normal, out var point0, out var point1);

                sc.NormalX = normal.X;
                sc.NormalY = normal.Y;
                var tangent = CrossVs(normal, 1.0f);

                var relA0 = VSub(point0, centerA);
                var relB0 = VSub(point0, centerB);
                sc.Point0RelAX = relA0.X;
                sc.Point0RelAY = relA0.Y;
                sc.Point0RelBX = relB0.X;
                sc.Point0RelBY = relB0.Y;
                var rn0A = CrossVv(relA0, normal);
                var rn0B = CrossVv(relB0, normal);
                var kN0 = invMa + invMb + invIa * rn0A * rn0A + invIb * rn0B * rn0B;
                sc.Point0NormalMass = kN0 > 0.0f ? 1.0f / kN0 : 0.0f;
                var rt0A = CrossVv(relA0, tangent);
                var rt0B = CrossVv(relB0, tangent);
                var kT0 = invMa + invMb + invIa * rt0A * rt0A + invIb * rt0B * rt0B;
                sc.Point0TangentMass = kT0 > 0.0f ? 1.0f / kT0 : 0.0f;
                sc.Point0VelocityBias = 0.0f;
                var dv0Tail = VSub(VSub(VAdd(linB, CrossSv(angVelB, relB0)), linA), CrossSv(angVelA, relA0));
                var vRel0 = VDot(normal, dv0Tail);
                if (vRel0 < 0.0f - s.VelocityThreshold)
                    sc.Point0VelocityBias = (0.0f - restitution) * vRel0;

                if (pointCount == 2)
                {
                    var relA1 = VSub(point1, centerA);
                    var relB1 = VSub(point1, centerB);
                    sc.Point1RelAX = relA1.X;
                    sc.Point1RelAY = relA1.Y;
                    sc.Point1RelBX = relB1.X;
                    sc.Point1RelBY = relB1.Y;
                    var rn1A = CrossVv(relA1, normal);
                    var rn1B = CrossVv(relB1, normal);
                    var kN1 = invMa + invMb + invIa * rn1A * rn1A + invIb * rn1B * rn1B;
                    sc.Point1NormalMass = kN1 > 0.0f ? 1.0f / kN1 : 0.0f;
                    var rt1A = CrossVv(relA1, tangent);
                    var rt1B = CrossVv(relB1, tangent);
                    var kT1 = invMa + invMb + invIa * rt1A * rt1A + invIb * rt1B * rt1B;
                    sc.Point1TangentMass = kT1 > 0.0f ? 1.0f / kT1 : 0.0f;
                    sc.Point1VelocityBias = 0.0f;
                    var dv1Tail = VSub(VSub(VAdd(linB, CrossSv(angVelB, relB1)), linA), CrossSv(angVelA, relA1));
                    var vRel1 = VDot(normal, dv1Tail);
                    if (vRel1 < 0.0f - s.VelocityThreshold)
                        sc.Point1VelocityBias = (0.0f - restitution) * vRel1;

                    var k11 = invMa + invMb + invIa * rn0A * rn0A + invIb * rn0B * rn0B;
                    var k22 = invMa + invMb + invIa * rn1A * rn1A + invIb * rn1B * rn1B;
                    var k12 = invMa + invMb + invIa * rn0A * rn1A + invIb * rn0B * rn1B;
                    if (k11 * k11 < PhysicsCoreAbi.KMaxConditionNumber * (k11 * k22 - k12 * k12))
                    {
                        sc.KX = k11;
                        sc.KY = k12;
                        sc.KZ = k12;
                        sc.KW = k22;
                        var det0 = k11 * k22 - k12 * k12;
                        var det = det0 != 0.0f ? 1.0f / det0 : det0;
                        sc.NormalMassX = det * k22;
                        sc.NormalMassY = (0.0f - det) * k12;
                        sc.NormalMassZ = (0.0f - det) * k12;
                        sc.NormalMassW = det * k11;
                    }
                    else
                    {
                        sc.EffectivePointCount = 1;
                    }
                }

                scratch[ci] = sc;
            }

            if (s.WarmStarting != 0)
            {
                for (uint wi = 0; wi < contactCount; wi++)
                {
                    var sc = scratch[wi];
                    var gA = bodyOffset + sc.IndexA;
                    var gB = bodyOffset + sc.IndexB;
                    var mutVa = new Pv2(bodyLinVelX[gA], bodyLinVelY[gA]);
                    var mutWa = bodyAngVel[gA];
                    var mutVb = new Pv2(bodyLinVelX[gB], bodyLinVelY[gB]);
                    var mutWb = bodyAngVel[gB];
                    var normal = new Pv2(sc.NormalX, sc.NormalY);
                    var tangent = CrossVs(normal, 1.0f);
                    var pointCount = sc.EffectivePointCount;
                    for (uint j = 0; j < pointCount; j++)
                    {
                        var relA = j == 0
                            ? new Pv2(sc.Point0RelAX, sc.Point0RelAY)
                            : new Pv2(sc.Point1RelAX, sc.Point1RelAY);
                        var relB = j == 0
                            ? new Pv2(sc.Point0RelBX, sc.Point0RelBY)
                            : new Pv2(sc.Point1RelBX, sc.Point1RelBY);
                        var nImp = j == 0 ? sc.Point0NormalImpulse : sc.Point1NormalImpulse;
                        var tImp = j == 0 ? sc.Point0TangentImpulse : sc.Point1TangentImpulse;
                        var p = VAdd(VMul(normal, nImp), VMul(tangent, tImp));
                        mutWa = mutWa - sc.InvIA * CrossVv(relA, p);
                        mutVa = VSub(mutVa, VMul(p, sc.InvMassA));
                        mutWb = mutWb + sc.InvIB * CrossVv(relB, p);
                        mutVb = VAdd(mutVb, VMul(p, sc.InvMassB));
                    }

                    bodyLinVelX[gA] = mutVa.X;
                    bodyLinVelY[gA] = mutVa.Y;
                    bodyAngVel[gA] = mutWa;
                    bodyLinVelX[gB] = mutVb.X;
                    bodyLinVelY[gB] = mutVb.Y;
                    bodyAngVel[gB] = mutWb;
                }
            }

            for (uint vi = 0; vi < s.VelocityIterations; vi++)
            {
                for (uint ci2 = 0; ci2 < contactCount; ci2++)
                {
                    var mutSc = scratch[ci2];
                    var gA = bodyOffset + mutSc.IndexA;
                    var gB = bodyOffset + mutSc.IndexB;
                    var mutVa = new Pv2(bodyLinVelX[gA], bodyLinVelY[gA]);
                    var mutWa = bodyAngVel[gA];
                    var mutVb = new Pv2(bodyLinVelX[gB], bodyLinVelY[gB]);
                    var mutWb = bodyAngVel[gB];
                    var mA = mutSc.InvMassA;
                    var iA = mutSc.InvIA;
                    var mB = mutSc.InvMassB;
                    var iB = mutSc.InvIB;
                    var normal = new Pv2(mutSc.NormalX, mutSc.NormalY);
                    var tangent = CrossVs(normal, 1.0f);
                    var friction = mutSc.Friction;
                    var tangentSpeed = mutSc.TangentSpeed;
                    var effCount = mutSc.EffectivePointCount;

                    if (effCount >= 1)
                    {
                        var relA0 = new Pv2(mutSc.Point0RelAX, mutSc.Point0RelAY);
                        var relB0 = new Pv2(mutSc.Point0RelBX, mutSc.Point0RelBY);
                        SolveTangentPoint(mutVa, mutWa, mutVb, mutWb, mA, iA, mB, iB,
                            tangent, friction, tangentSpeed, relA0, relB0,
                            mutSc.Point0NormalImpulse, mutSc.Point0TangentMass, mutSc.Point0TangentImpulse,
                            out var nVa, out var nWa, out var nVb, out var nWb, out var newT0);
                        mutVa = nVa;
                        mutWa = nWa;
                        mutVb = nVb;
                        mutWb = nWb;
                        mutSc.Point0TangentImpulse = newT0;
                    }

                    if (effCount >= 2)
                    {
                        var relA1 = new Pv2(mutSc.Point1RelAX, mutSc.Point1RelAY);
                        var relB1 = new Pv2(mutSc.Point1RelBX, mutSc.Point1RelBY);
                        SolveTangentPoint(mutVa, mutWa, mutVb, mutWb, mA, iA, mB, iB,
                            tangent, friction, tangentSpeed, relA1, relB1,
                            mutSc.Point1NormalImpulse, mutSc.Point1TangentMass, mutSc.Point1TangentImpulse,
                            out var nVa, out var nWa, out var nVb, out var nWb, out var newT1);
                        mutVa = nVa;
                        mutWa = nWa;
                        mutVb = nVb;
                        mutWb = nWb;
                        mutSc.Point1TangentImpulse = newT1;
                    }

                    if (effCount == 1)
                    {
                        var relA0 = new Pv2(mutSc.Point0RelAX, mutSc.Point0RelAY);
                        var relB0 = new Pv2(mutSc.Point0RelBX, mutSc.Point0RelBY);
                        SolveNormalPoint(mutVa, mutWa, mutVb, mutWb, mA, iA, mB, iB,
                            normal, relA0, relB0, mutSc.Point0NormalMass, mutSc.Point0VelocityBias,
                            mutSc.Point0NormalImpulse,
                            out var nVa, out var nWa, out var nVb, out var nWb, out var newN0);
                        mutVa = nVa;
                        mutWa = nWa;
                        mutVb = nVb;
                        mutWb = nWb;
                        mutSc.Point0NormalImpulse = newN0;
                    }
                    else
                    {
                        var relA0 = new Pv2(mutSc.Point0RelAX, mutSc.Point0RelAY);
                        var relB0 = new Pv2(mutSc.Point0RelBX, mutSc.Point0RelBY);
                        var relA1 = new Pv2(mutSc.Point1RelAX, mutSc.Point1RelAY);
                        var relB1 = new Pv2(mutSc.Point1RelBX, mutSc.Point1RelBY);
                        var a0 = new Pv2(mutSc.Point0NormalImpulse, mutSc.Point1NormalImpulse);
                        var dv1 = VSub(VSub(VAdd(mutVb, CrossSv(mutWb, relB0)), mutVa), CrossSv(mutWa, relA0));
                        var dv2 = VSub(VSub(VAdd(mutVb, CrossSv(mutWb, relB1)), mutVa), CrossSv(mutWa, relA1));
                        var vn1 = VDot(dv1, normal);
                        var vn2 = VDot(dv2, normal);
                        var mutBv = new Pv2(vn1 - mutSc.Point0VelocityBias, vn2 - mutSc.Point1VelocityBias);
                        var ka = MatMul(mutSc.KX, mutSc.KY, mutSc.KZ, mutSc.KW, a0);
                        mutBv = VSub(mutBv, ka);

                        var mutX = new Pv2(0.0f, 0.0f);
                        var applyBlock = false;

                        var xCase1 = VNeg(MatMul(mutSc.NormalMassX, mutSc.NormalMassY,
                            mutSc.NormalMassZ, mutSc.NormalMassW, mutBv));
                        if (xCase1.X >= 0.0f && xCase1.Y >= 0.0f)
                        {
                            mutX = xCase1;
                            applyBlock = true;
                        }
                        else
                        {
                            var x2X = (0.0f - mutSc.Point0NormalMass) * mutBv.X;
                            var x2Y = 0.0f;
                            var vn2Case2 = mutSc.KY * x2X + mutBv.Y;
                            if (x2X >= 0.0f && vn2Case2 >= 0.0f)
                            {
                                mutX = new Pv2(x2X, x2Y);
                                applyBlock = true;
                            }
                            else
                            {
                                var x3X = 0.0f;
                                var x3Y = (0.0f - mutSc.Point1NormalMass) * mutBv.Y;
                                var vn1Case3 = mutSc.KZ * x3Y + mutBv.X;
                                if (x3Y >= 0.0f && vn1Case3 >= 0.0f)
                                {
                                    mutX = new Pv2(x3X, x3Y);
                                    applyBlock = true;
                                }
                                else if (mutBv.X >= 0.0f && mutBv.Y >= 0.0f)
                                {
                                    mutX = new Pv2(0.0f, 0.0f);
                                    applyBlock = true;
                                }
                            }
                        }

                        if (applyBlock)
                        {
                            var d = VSub(mutX, a0);
                            var p1 = VMul(normal, d.X);
                            var p2 = VMul(normal, d.Y);
                            mutVa = VSub(mutVa, VMul(VAdd(p1, p2), mA));
                            mutWa = mutWa - iA * (CrossVv(relA0, p1) + CrossVv(relA1, p2));
                            mutVb = VAdd(mutVb, VMul(VAdd(p1, p2), mB));
                            mutWb = mutWb + iB * (CrossVv(relB0, p1) + CrossVv(relB1, p2));
                            mutSc.Point0NormalImpulse = mutX.X;
                            mutSc.Point1NormalImpulse = mutX.Y;
                        }
                    }

                    bodyLinVelX[gA] = mutVa.X;
                    bodyLinVelY[gA] = mutVa.Y;
                    bodyAngVel[gA] = mutWa;
                    bodyLinVelX[gB] = mutVb.X;
                    bodyLinVelY[gB] = mutVb.Y;
                    bodyAngVel[gB] = mutWb;
                    scratch[ci2] = mutSc;
                }
            }

            // StoreImpulses.
            for (uint si = 0; si < contactCount; si++)
            {
                var cg = contactOffset + si;
                var sc = scratch[si];
                if (sc.EffectivePointCount >= 1)
                {
                    cPoint0NormalImpulse[cg] = sc.Point0NormalImpulse;
                    cPoint0TangentImpulse[cg] = sc.Point0TangentImpulse;
                }

                if (sc.EffectivePointCount >= 2)
                {
                    cPoint1NormalImpulse[cg] = sc.Point1NormalImpulse;
                    cPoint1TangentImpulse[cg] = sc.Point1TangentImpulse;
                }
            }
        }

        // Stage 3: integrate positions with clamping.
        var maxVel = s.MaxTranslation / s.FrameTime;
        var maxVelSq = maxVel * maxVel;
        var maxAngVel = s.MaxRotation / s.FrameTime;
        var maxAngVelSq = maxAngVel * maxAngVel;
        for (uint pi = 0; pi < bodyCount; pi++)
        {
            var g = bodyOffset + pi;
            var btype = bodyType[g];
            if (btype != PhysicsCoreAbi.BodyTypeStatic)
            {
                var mutLv = new Pv2(bodyLinVelX[g], bodyLinVelY[g]);
                var mutW = bodyAngVel[g];
                var velSq = mutLv.X * mutLv.X + mutLv.Y * mutLv.Y;
                if (velSq > maxVelSq)
                {
                    var factor = maxVel / MathF.Sqrt(velSq);
                    mutLv = new Pv2(mutLv.X * factor, mutLv.Y * factor);
                }

                if (mutW * mutW > maxAngVelSq)
                    mutW = mutW * (maxAngVel / AbsF(mutW));

                bodyLinVelX[g] = mutLv.X;
                bodyLinVelY[g] = mutLv.Y;
                bodyAngVel[g] = mutW;
                bodyPosX[g] = bodyPosX[g] + mutLv.X * s.FrameTime;
                bodyPosY[g] = bodyPosY[g] + mutLv.Y * s.FrameTime;
                bodyAngle[g] = bodyAngle[g] + mutW * s.FrameTime;
            }
        }

        // Stage 4: position constraints.
        var positionSolved = false;
        if (contactCount > 0)
        {
            for (uint iter = 0; iter < s.PositionIterations; iter++)
            {
                var contactsOkay = SolvePositionConstraints(b, in s, bodyOffset, contactOffset, contactCount);
                if (contactsOkay)
                {
                    positionSolved = true;
                    break;
                }
            }
        }
        else if (s.PositionIterations > 0)
        {
            positionSolved = true;
        }

        b.OutIslandPosSolved.Items[isl] = positionSolved ? (byte) 1 : (byte) 0;

        // Stage 6: optional FinalisePositions.
        if (s.DoFinalise != 0)
        {
            var bodyParentRot = b.BodyParentRot.Items;
            var bodyParentInvM11 = b.BodyParentInvM11.Items;
            var bodyParentInvM12 = b.BodyParentInvM12.Items;
            var bodyParentInvM21 = b.BodyParentInvM21.Items;
            var bodyParentInvM22 = b.BodyParentInvM22.Items;
            var bodyParentInvM31 = b.BodyParentInvM31.Items;
            var bodyParentInvM32 = b.BodyParentInvM32.Items;
            var bodyOrigLocalPosX = b.BodyOrigLocalPosX.Items;
            var bodyOrigLocalPosY = b.BodyOrigLocalPosY.Items;
            var bodyOrigLocalRot = b.BodyOrigLocalRot.Items;
            var bodyHasParent = b.BodyHasParent.Items;
            var outSolvedPosX = b.OutSolvedPosX.Items;
            var outSolvedPosY = b.OutSolvedPosY.Items;
            var outSolvedAngle = b.OutSolvedAngle.Items;

            for (uint fi = 0; fi < bodyCount; fi++)
            {
                var g = bodyOffset + fi;
                var btype = bodyType[g];
                if (btype != PhysicsCoreAbi.BodyTypeStatic && bodyHasParent[g] != 0)
                {
                    var worldRot = (float) ((double) bodyParentRot[g] + (double) bodyOrigLocalRot[g]);
                    var angle = bodyAngle[g];
                    var qC = MathF.Cos(angle);
                    var qS = MathF.Sin(angle);
                    var lc = new Pv2(bodyLocalCenterX[g], bodyLocalCenterY[g]);
                    var rotLc = RotateVec(qC, qS, lc);
                    var pos = new Pv2(bodyPosX[g], bodyPosY[g]);
                    var adjusted = VSub(pos, rotLc);
                    var m11 = bodyParentInvM11[g];
                    var m12 = bodyParentInvM12[g];
                    var m21 = bodyParentInvM21[g];
                    var m22 = bodyParentInvM22[g];
                    var m31 = bodyParentInvM31[g];
                    var m32 = bodyParentInvM32[g];
                    var solvedX = (adjusted.X * m11 + adjusted.Y * m21) + m31;
                    var solvedY = (adjusted.X * m12 + adjusted.Y * m22) + m32;
                    outSolvedPosX[g] = solvedX - bodyOrigLocalPosX[g];
                    outSolvedPosY[g] = solvedY - bodyOrigLocalPosY[g];
                    outSolvedAngle[g] = angle - worldRot;
                }
            }
        }

        // Stage 5: sleep update.
        if (sleepActive)
        {
            if ((islandFlags & PhysicsCoreAbi.IslandLone) != 0)
            {
                for (uint li = 0; li < bodyCount; li++)
                {
                    var g = bodyOffset + li;
                    var btype = bodyType[g];
                    if (btype != PhysicsCoreAbi.BodyTypeStatic)
                    {
                        var predicate = outSleepStatus[g] != 0;
                        var oldTime = bodySleepTime[g];
                        if (predicate)
                            SetSleepTime(bodySleepTime, (int) g, 0.0f);
                        else
                            SetSleepTime(bodySleepTime, (int) g, oldTime + s.FrameTime);
                        var nowTime = bodySleepTime[g];
                        var trigger = nowTime >= s.TimeToSleep && positionSolved;
                        outSleepStatus[g] = trigger ? (byte) 1 : (byte) 0;
                    }
                }
            }
            else
            {
                var minSleepTime = float.MaxValue;
                for (uint di = 0; di < bodyCount; di++)
                {
                    var g = bodyOffset + di;
                    var btype = bodyType[g];
                    if (btype != PhysicsCoreAbi.BodyTypeStatic)
                    {
                        var predicate = outSleepStatus[g] != 0;
                        var oldTime = bodySleepTime[g];
                        if (predicate)
                        {
                            SetSleepTime(bodySleepTime, (int) g, 0.0f);
                            minSleepTime = 0.0f;
                        }
                        else
                        {
                            SetSleepTime(bodySleepTime, (int) g, oldTime + s.FrameTime);
                            var nowTime = bodySleepTime[g];
                            minSleepTime = MinF(minSleepTime, nowTime);
                        }
                    }
                }

                if (minSleepTime >= s.TimeToSleep && positionSolved)
                {
                    for (uint si2 = 0; si2 < bodyCount; si2++)
                        outSleepStatus[bodyOffset + si2] = 1;
                }
                else
                {
                    for (uint si3 = 0; si3 < bodyCount; si3++)
                        outSleepStatus[bodyOffset + si3] = 0;
                }
            }
        }
    }

    internal static void SolveRange(
        PhysicsSoaBuffers b,
        in PhysicsSystem.SolveSettings s,
        int islandStart,
        int islandEnd,
        RawContactScratch[] scratch)
    {
        var islandBodyOffsets = b.IslandBodyOffsets.Items;
        var islandBodyCounts = b.IslandBodyCounts.Items;
        var islandContactOffsets = b.IslandContactOffsets.Items;
        var islandContactCounts = b.IslandContactCounts.Items;
        var islandFlags = b.IslandFlags.Items;

        for (var isl = islandStart; isl < islandEnd; isl++)
        {
            var bodyOffset = islandBodyOffsets[isl];
            var bodyCount = islandBodyCounts[isl];
            var contactOffset = islandContactOffsets[isl];
            var contactCount = islandContactCounts[isl];
            var flags = islandFlags[isl];
            SolveIsland(b, in s, isl, bodyOffset, bodyCount, contactOffset, contactCount, flags, scratch);
        }
    }
}
