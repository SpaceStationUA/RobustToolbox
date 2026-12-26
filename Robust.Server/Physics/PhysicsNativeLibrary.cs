using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using Robust.Shared.Configuration;

namespace Robust.Server.Physics;

internal static class PhysicsCoreAbi
{
    public const uint AbiVersion = 1;

    public const int StatusOk = 0;
    public const int StatusOverflow = 1;
    public const int StatusFallback = 2;
    public const int StatusInvalidArgs = -1;

    public const uint TagLeaf = 1;
    public const uint TagHasHard = 2;

    public const uint FilterNone = 0;
    public const uint FilterShouldCollide = 1;
    public const uint FilterHardOnly = 2;

    public const byte LeafFlagHard = 1;

    public const byte BodyTypeKinematic = 0;
    public const byte BodyTypeKinematicController = 2;
    public const byte BodyTypeStatic = 4;
    public const byte BodyTypeDynamic = 8;

    public const byte BodyFlagIgnoreGravity = 1;
    public const byte BodyFlagSleepingAllowed = 2;

    public const uint IslandLone = 1;

    public const byte ManifoldTypeInvalid = 0;
    public const byte ManifoldTypeCircles = 1;
    public const byte ManifoldTypeFaceA = 2;
    public const byte ManifoldTypeFaceB = 3;

    public const float LinearSlop = 0.005f;
    public const float KMaxConditionNumber = 1000.0f;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BvhNode
{
    public float MinX;
    public float MinY;
    public float MaxX;
    public float MaxY;
    public uint RightOrLeaf;
    public uint Tag;
    public uint Layer;
    public uint Mask;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RawContactScratch
{
    public float NormalX;
    public float NormalY;
    public float Friction;
    public float TangentSpeed;
    public float InvMassA;
    public float InvMassB;
    public float InvIA;
    public float InvIB;
    public float Point0RelAX;
    public float Point0RelAY;
    public float Point0RelBX;
    public float Point0RelBY;
    public float Point0NormalMass;
    public float Point0TangentMass;
    public float Point0VelocityBias;
    public float Point0NormalImpulse;
    public float Point0TangentImpulse;
    public float Point1RelAX;
    public float Point1RelAY;
    public float Point1RelBX;
    public float Point1RelBY;
    public float Point1NormalMass;
    public float Point1TangentMass;
    public float Point1VelocityBias;
    public float Point1NormalImpulse;
    public float Point1TangentImpulse;
    public float KX;
    public float KY;
    public float KZ;
    public float KW;
    public float NormalMassX;
    public float NormalMassY;
    public float NormalMassZ;
    public float NormalMassW;
    public uint IndexA;
    public uint IndexB;
    public uint EffectivePointCount;
    public uint Pad0;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RawBvhBuildArgs
{
    public ulong LeafMinXPtr;
    public ulong LeafMinYPtr;
    public ulong LeafMaxXPtr;
    public ulong LeafMaxYPtr;
    public ulong LeafPayloadIdsPtr;
    public ulong LeafLayersPtr;
    public ulong LeafMasksPtr;
    public ulong LeafFlagsPtr;
    public ulong ScratchIndicesPtr;
    public ulong ScratchCentroidsXPtr;
    public ulong ScratchCentroidsYPtr;
    public ulong OutNodesPtr;
    public ulong OutNodeCountPtr;
    public uint LeafCount;
    public uint NodeCap;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RawBvhQueryArgs
{
    public ulong NodesPtr;
    public ulong LeafEntityIdsPtr;
    public ulong OutPayloadIdsPtr;
    public ulong OutCountPtr;
    public float QMinX;
    public float QMinY;
    public float QMaxX;
    public float QMaxY;
    public uint QLayer;
    public uint QMask;
    public uint QEntityId;
    public uint FilterMode;
    public uint NodeCount;
    public uint OutCap;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RawBvhBatchQueryArgs
{
    public ulong NodesPtr;
    public ulong LeafEntityIdsPtr;
    public ulong QMinXPtr;
    public ulong QMinYPtr;
    public ulong QMaxXPtr;
    public ulong QMaxYPtr;
    public ulong QLayersPtr;
    public ulong QMasksPtr;
    public ulong QEntityIdsPtr;
    public ulong OutQueryIndicesPtr;
    public ulong OutPayloadIdsPtr;
    public ulong OutPairCountPtr;
    public uint QueryCount;
    public uint QueryStart;
    public uint QueryEnd;
    public uint NodeCount;
    public uint FilterMode;
    public uint OutCap;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RawIslandSolveArgs
{
    public ulong IslandBodyOffsetsPtr;
    public ulong IslandBodyCountsPtr;
    public ulong IslandContactOffsetsPtr;
    public ulong IslandContactCountsPtr;
    public ulong IslandFlagsPtr;
    public ulong OutIslandPosSolvedPtr;

    public ulong BodyPosXPtr;
    public ulong BodyPosYPtr;
    public ulong BodyAnglePtr;
    public ulong BodyLinVelXPtr;
    public ulong BodyLinVelYPtr;
    public ulong BodyAngVelPtr;
    public ulong BodyLocalCenterXPtr;
    public ulong BodyLocalCenterYPtr;
    public ulong BodyForceXPtr;
    public ulong BodyForceYPtr;
    public ulong BodyTorquePtr;
    public ulong BodyInvMassPtr;
    public ulong BodyInvIPtr;
    public ulong BodyLinDampPtr;
    public ulong BodyAngDampPtr;
    public ulong BodySleepTimePtr;
    public ulong BodyTypePtr;
    public ulong BodyFlagsPtr;
    public ulong OutSleepStatusPtr;

    public ulong BodyParentRotPtr;
    public ulong BodyParentInvM11Ptr;
    public ulong BodyParentInvM12Ptr;
    public ulong BodyParentInvM21Ptr;
    public ulong BodyParentInvM22Ptr;
    public ulong BodyParentInvM31Ptr;
    public ulong BodyParentInvM32Ptr;
    public ulong BodyOrigLocalPosXPtr;
    public ulong BodyOrigLocalPosYPtr;
    public ulong BodyOrigLocalRotPtr;
    public ulong BodyHasParentPtr;
    public ulong OutSolvedPosXPtr;
    public ulong OutSolvedPosYPtr;
    public ulong OutSolvedAnglePtr;

    public ulong CIndexAPtr;
    public ulong CIndexBPtr;
    public ulong CInvMassAPtr;
    public ulong CInvMassBPtr;
    public ulong CInvIAPtr;
    public ulong CInvIBPtr;
    public ulong CFrictionPtr;
    public ulong CRestitutionPtr;
    public ulong CTangentSpeedPtr;
    public ulong CRadiusAPtr;
    public ulong CRadiusBPtr;
    public ulong CLocalNormalXPtr;
    public ulong CLocalNormalYPtr;
    public ulong CLocalPointXPtr;
    public ulong CLocalPointYPtr;
    public ulong CPoint0LocalXPtr;
    public ulong CPoint0LocalYPtr;
    public ulong CPoint1LocalXPtr;
    public ulong CPoint1LocalYPtr;
    public ulong CPoint0NormalImpulsePtr;
    public ulong CPoint0TangentImpulsePtr;
    public ulong CPoint1NormalImpulsePtr;
    public ulong CPoint1TangentImpulsePtr;
    public ulong CManifoldTypePtr;
    public ulong CPointCountPtr;

    public ulong ScratchContactsPtr;

    public float GravityX;
    public float GravityY;
    public float FrameTime;
    public float DtRatio;
    public float InvDt;
    public float MaxLinearCorrection;
    public float MaxAngularCorrection;
    public float MaxTranslation;
    public float MaxRotation;
    public float VelocityThreshold;
    public float Baumgarte;
    public float LinearSlop;
    public float LinearTolSqr;
    public float AngularTolSqr;
    public float TimeToSleep;

    public uint VelocityIterations;
    public uint PositionIterations;
    public uint WarmStarting;
    public uint SleepAllowed;
    public uint Prediction;
    public uint DoFinalise;
    public uint IslandStart;
    public uint IslandEnd;
    public uint TotalIslands;
    public uint TotalBodies;
    public uint TotalContacts;
    public uint ScratchContactCap;
    public uint Pad0;
}

internal sealed class PhysicsPinnedBuffer<T> : IDisposable
{
    private GCHandle _handle;

    public T[] Items { get; private set; } = Array.Empty<T>();
    public ulong Ptr { get; private set; }
    public int Capacity => Items.Length;

    public void EnsureCapacity(int needed)
    {
        if (needed <= 0)
        {
            if (_handle.IsAllocated)
                Ptr = (ulong) _handle.AddrOfPinnedObject();
            return;
        }

        if (Items.Length >= needed && _handle.IsAllocated)
        {
            return;
        }

        if (Items.Length >= needed)
        {
            PinExisting();
            return;
        }

        var newLength = Items.Length == 0 ? Math.Max(needed, 16) : Items.Length;
        while (newLength < needed)
            newLength = Math.Max(newLength * 2, needed);

        Free();
        Items = new T[newLength];
        _handle = GCHandle.Alloc(Items, GCHandleType.Pinned);
        Ptr = (ulong) _handle.AddrOfPinnedObject();
    }

    private void PinExisting()
    {
        Free();
        _handle = GCHandle.Alloc(Items, GCHandleType.Pinned);
        Ptr = (ulong) _handle.AddrOfPinnedObject();
    }

    private void Free()
    {
        if (_handle.IsAllocated)
        {
            _handle.Free();
            _handle = default;
        }
        Ptr = 0;
    }

    public void Dispose()
    {
        Free();
        Items = Array.Empty<T>();
    }
}

internal sealed class PhysicsNativeLibrary : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint AbiVersionDelegate();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BvhBuildDelegate(ref RawBvhBuildArgs args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BvhQueryAabbDelegate(ref RawBvhQueryArgs args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int BvhQueryBatchDelegate(ref RawBvhBatchQueryArgs args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int SolveIslandsDelegate(ref RawIslandSolveArgs args);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int ThreadEnterDelegate();

    [ThreadStatic]
    private static bool _bloodThreadEntered;

    [ThreadStatic]
    private static long _bloodThreadEnteredEpoch;

    [ThreadStatic]
    private static nint _bloodThreadEnteredHandle;

    private static readonly object RegistryLock = new();
    private static readonly Dictionary<nint, int> HandleRefs = new();
    private static long _libraryEpoch;

    private long _epoch;
    private bool _disposed;

    private nint _handle;
    private BvhBuildDelegate? _bvhBuild;
    private BvhQueryAabbDelegate? _bvhQueryAabb;
    private BvhQueryBatchDelegate? _bvhQueryBatch;
    private SolveIslandsDelegate? _solveIslands;
    private ThreadEnterDelegate? _threadEnter;

    public bool IsLoaded => _handle != 0;

    internal static string ResolveLibraryPath(IConfigurationManager cfg)
    {
        var configured = cfg.GetCVar(PhysicsNativeCVars.NativeLib);
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;

        var env = Environment.GetEnvironmentVariable("PHYSICS_CORE_LIB");
        if (!string.IsNullOrWhiteSpace(env))
            return env;

        var fileName = OperatingSystem.IsMacOS()
            ? "libphysics_core.dylib"
            : OperatingSystem.IsWindows()
                ? "physics_core.dll"
                : "libphysics_core.so";

        var inNativeDir = Path.Combine(AppContext.BaseDirectory, "native", fileName);
        if (File.Exists(inNativeDir))
            return inNativeDir;

        var besideAssembly = Path.Combine(AppContext.BaseDirectory, fileName);
        if (File.Exists(besideAssembly))
            return besideAssembly;

        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (var i = 0; i < 6 && dir != null; i++)
        {
            var candidate = Path.Combine(dir.FullName, "Tools", "native", "physics-core", fileName);
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }

        return string.Empty;
    }

    public static bool TryLoad(string? path, out PhysicsNativeLibrary? library, out string? error)
    {
        library = null;
        error = null;

        if (string.IsNullOrWhiteSpace(path))
        {
            error = "No native physics library path configured (physics.native_lib / PHYSICS_CORE_LIB / native/).";
            return false;
        }

        nint handle = 0;
        try
        {
            if (!NativeLibrary.TryLoad(path, out handle))
            {
                error = $"Failed to load native physics library from '{path}'.";
                return false;
            }

            if (Marshal.SizeOf<BvhNode>() != 32 ||
                Marshal.SizeOf<RawContactScratch>() != 152 ||
                Marshal.SizeOf<RawBvhBuildArgs>() != 112 ||
                Marshal.SizeOf<RawBvhQueryArgs>() != 72 ||
                Marshal.SizeOf<RawBvhBatchQueryArgs>() != 120 ||
                Marshal.SizeOf<RawIslandSolveArgs>() != 632)
            {
                error = "Native physics ABI struct layout mismatch.";
                FreeQuietly(handle);
                return false;
            }

            if (!NativeLibrary.TryGetExport(handle, "physics_core_abi_version", out var versionPtr) ||
                !NativeLibrary.TryGetExport(handle, "physics_core_bvh_build", out var buildPtr) ||
                !NativeLibrary.TryGetExport(handle, "physics_core_bvh_query_aabb", out var queryAabbPtr) ||
                !NativeLibrary.TryGetExport(handle, "physics_core_bvh_query_batch", out var queryBatchPtr) ||
                !NativeLibrary.TryGetExport(handle, "physics_core_solve_islands", out var solvePtr) ||
                !NativeLibrary.TryGetExport(handle, "blood_thread_enter", out var enterPtr) ||
                !NativeLibrary.TryGetExport(handle, "blood_thread_leave", out _))
            {
                error = $"Native physics library '{path}' is missing required exports.";
                FreeQuietly(handle);
                return false;
            }

            var abiVersion = Marshal.GetDelegateForFunctionPointer<AbiVersionDelegate>(versionPtr);
            var version = abiVersion();
            if (version != PhysicsCoreAbi.AbiVersion)
            {
                error = $"Native physics library '{path}' has unsupported ABI version {version} (expected {PhysicsCoreAbi.AbiVersion}).";
                FreeQuietly(handle);
                return false;
            }

            long epoch;
            lock (RegistryLock)
            {
                if (HandleRefs.TryGetValue(handle, out var refs))
                    HandleRefs[handle] = refs + 1;
                else
                    HandleRefs[handle] = 1;
                epoch = _libraryEpoch;
            }

            var lib = new PhysicsNativeLibrary
            {
                _handle = handle,
                _epoch = epoch,
                _bvhBuild = Marshal.GetDelegateForFunctionPointer<BvhBuildDelegate>(buildPtr),
                _bvhQueryAabb = Marshal.GetDelegateForFunctionPointer<BvhQueryAabbDelegate>(queryAabbPtr),
                _bvhQueryBatch = Marshal.GetDelegateForFunctionPointer<BvhQueryBatchDelegate>(queryBatchPtr),
                _solveIslands = Marshal.GetDelegateForFunctionPointer<SolveIslandsDelegate>(solvePtr),
                _threadEnter = Marshal.GetDelegateForFunctionPointer<ThreadEnterDelegate>(enterPtr),
            };

            library = lib;
            return true;
        }
        catch (Exception ex)
        {
            FreeQuietly(handle);
            error = $"Native physics library load failed for '{path}': {ex.Message}";
            return false;
        }
    }

    private static void FreeQuietly(nint handle)
    {
        if (handle == 0)
            return;
        try
        {
            NativeLibrary.Free(handle);
        }
        catch
        {
            // Ignore unload failures.
        }
    }

    public bool EnsureThreadEntered()
    {
        if (_bloodThreadEntered &&
            _bloodThreadEnteredHandle == _handle &&
            _bloodThreadEnteredEpoch == _epoch)
        {
            return true;
        }

        var enter = _threadEnter;
        if (enter == null)
            return false;

        try
        {
            if (enter() != 0)
                return false;
        }
        catch
        {
            return false;
        }

        _bloodThreadEntered = true;
        _bloodThreadEnteredHandle = _handle;
        _bloodThreadEnteredEpoch = _epoch;
        return true;
    }

    public int BvhBuild(ref RawBvhBuildArgs args)
    {
        var fn = _bvhBuild;
        if (fn == null || !EnsureThreadEntered())
            return PhysicsCoreAbi.StatusInvalidArgs;
        return fn(ref args);
    }

    public int BvhQueryAabb(ref RawBvhQueryArgs args)
    {
        var fn = _bvhQueryAabb;
        if (fn == null || !EnsureThreadEntered())
            return PhysicsCoreAbi.StatusInvalidArgs;
        return fn(ref args);
    }

    public int BvhQueryBatch(ref RawBvhBatchQueryArgs args)
    {
        var fn = _bvhQueryBatch;
        if (fn == null || !EnsureThreadEntered())
            return PhysicsCoreAbi.StatusInvalidArgs;
        return fn(ref args);
    }

    public int SolveIslands(ref RawIslandSolveArgs args)
    {
        var fn = _solveIslands;
        if (fn == null || !EnsureThreadEntered())
            return PhysicsCoreAbi.StatusInvalidArgs;
        return fn(ref args);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;

        var handle = _handle;
        _handle = 0;
        _bvhBuild = null;
        _bvhQueryAabb = null;
        _bvhQueryBatch = null;
        _solveIslands = null;
        _threadEnter = null;

        if (handle != 0)
        {
            try
            {
                lock (RegistryLock)
                {
                    if (HandleRefs.TryGetValue(handle, out var refs))
                    {
                        if (refs <= 1)
                        {
                            HandleRefs.Remove(handle);
                            _libraryEpoch++;
                        }
                        else
                        {
                            HandleRefs[handle] = refs - 1;
                        }
                    }
                }
            }
            catch
            {
                // Ignore registry bookkeeping failures.
            }
        }

        FreeQuietly(handle);
    }
}
