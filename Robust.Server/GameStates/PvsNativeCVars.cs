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
    /// Path to libpvs_core. If empty, the PVS_CORE_LIB environment variable is used.
    /// </summary>
    public static readonly CVarDef<string> NetPvsNativeLib =
        CVarDef.Create("net.pvs_native_lib", "", CVar.SERVERONLY);
}
