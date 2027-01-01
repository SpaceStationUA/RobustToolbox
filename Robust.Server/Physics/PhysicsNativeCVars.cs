using Robust.Shared.Configuration;

namespace Robust.Server.Physics;

// Server-only CVars for the experimental native (Blood) physics-core integration.
[CVarDefs]
public abstract class PhysicsNativeCVars
{
    /// <summary>
    /// Static broadphase backend. 0 = C# B2DynamicTree baseline, 1 = shadow exact-set parity check,
    /// 2 = Blood 32-byte flat BVH cutover, 3 = fair C# 32-byte flat BVH control.
    /// </summary>
    public static readonly CVarDef<int> BroadphaseNative =
        CVarDef.Create("physics.broadphase_native", 0, CVar.SERVERONLY);

    /// <summary>
    /// Island solver backend. 0 = C# baseline, 1 = shadow parity check, 2 = Blood SoA island solver cutover,
    /// 3 = fair C# SoA island solver control.
    /// </summary>
    public static readonly CVarDef<int> SolverNative =
        CVarDef.Create("physics.solver_native", 0, CVar.SERVERONLY);

    /// <summary>
    /// Path to libphysics_core. When empty, checks PHYSICS_CORE_LIB, native/, beside the assembly, and Tools/native/physics-core/.
    /// </summary>
    public static readonly CVarDef<string> NativeLib =
        CVarDef.Create("physics.native_lib", "", CVar.SERVERONLY);

    /// <summary>
    /// Minimum ProxyCount for a StaticTree or StaticSundriesTree to be treated as a large grid
    /// subject to multi-tick stability and cooldown rebuild deferral.
    /// </summary>
    public static readonly CVarDef<int> BroadphaseRebuildLargeLeaves =
        CVarDef.Create("physics.broadphase_rebuild_large_leaves", 512, CVar.SERVERONLY);

    /// <summary>
    /// Consecutive unmutated ticks required before rebuilding a dirty large static tree.
    /// Values &lt; 0 disable dirty rebuilds for large trees entirely (staying on incremental B2DynamicTree).
    /// Values &gt;= 0 are clamped to at least 1 tick.
    /// </summary>
    public static readonly CVarDef<int> BroadphaseRebuildStableTicks =
        CVarDef.Create("physics.broadphase_rebuild_stable_ticks", 150, CVar.SERVERONLY);

    /// <summary>
    /// Minimum ticks between consecutive rebuilds of the same large static tree.
    /// Values &lt;= 0 disable the cooldown floor.
    /// </summary>
    public static readonly CVarDef<int> BroadphaseRebuildCooldownTicks =
        CVarDef.Create("physics.broadphase_rebuild_cooldown_ticks", 450, CVar.SERVERONLY);
}
