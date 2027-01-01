using Robust.Shared.Configuration;

namespace Robust.Server.GameStates;

// Server-only CVars for the experimental native (Blood) PVS integration.
// Kept in Robust.Server so the shared/client engine assemblies stay untouched.
[CVarDefs]
public abstract class PvsNativeCVars
{
    /// <summary>
    /// Experimental native (Blood) PVS planner integration. 0 = off, 1 = shadow (compare only), 2 = cutover.
    /// </summary>
    public static readonly CVarDef<int> NetPvsNative =
        CVarDef.Create("net.pvs_native", 0, CVar.SERVERONLY);

    /// <summary>
    /// Path to libpvs_core. When empty, checks PVS_CORE_LIB, native/, beside the assembly, and Tools/native/pvs-core/.
    /// </summary>
    public static readonly CVarDef<string> NetPvsNativeLib =
        CVarDef.Create("net.pvs_native_lib", "", CVar.SERVERONLY);

    /// <summary>
    /// Maximum number of sessions shadow-checked per tick in mode 1. The sampled sessions
    /// rotate over ticks; 0 checks every session.
    /// </summary>
    public static readonly CVarDef<int> NetPvsNativeShadowSessions =
        CVarDef.Create("net.pvs_native_shadow_sessions", 4, CVar.SERVERONLY);

    /// <summary>
    /// Diagnostic control only: baseline C# planner with the same shared EntityState cache
    /// as the native cutover. Used to isolate planner gains from state-building gains.
    /// </summary>
    public static readonly CVarDef<bool> NetPvsCSharpSharedCache =
        CVarDef.Create("net.pvs_csharp_shared_cache", false, CVar.SERVERONLY);

    /// <summary>
    /// In native cutover mode (2), pre-serialize unique EntityStates once and assemble
    /// per-session GameState wire bytes via Blood pvs_core_assemble_direct.
    /// </summary>
    public static readonly CVarDef<bool> NetPvsNativeWire =
        CVarDef.Create("net.pvs_native_wire", true, CVar.SERVERONLY);
}
