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
}
