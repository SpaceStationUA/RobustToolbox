using Robust.Server.GameObjects;
using Robust.Shared.Configuration;
using Robust.Shared.GameObjects;
using Robust.Shared.IoC;
using Robust.Shared.Physics;
using Robust.Shared.Physics.Systems;
using Robust.Shared.Threading;
using Robust.Shared.Timing;

namespace Robust.Server.Physics
{
    internal sealed partial class BroadPhaseSystem : SharedBroadphaseSystem
    {
        [Dependency] private IConfigurationManager _nativeCfg = default!;
        [Dependency] private IParallelManager _nativeParallel = default!;
        [Dependency] private IGameTiming _nativeTiming = default!;
        [Dependency] private EntityLookupSystem _nativeLookup = default!;

        private PhysicsNativeBroadphase? _nativeBroadphase;

        public override void Initialize()
        {
            base.Initialize();
            UpdatesBefore.Add(typeof(PhysicsSystem));

            _nativeBroadphase = new PhysicsNativeBroadphase(_nativeCfg, _nativeParallel, _nativeTiming, Log);
            NativeBroadphase = _nativeBroadphase;
            _nativeLookup.NativeBroadphase = _nativeBroadphase;
        }

        public override void Shutdown()
        {
            if (_nativeBroadphase != null)
            {
                _nativeBroadphase.Dispose();
                _nativeBroadphase = null;
            }

            NativeBroadphase = null;
            _nativeLookup.NativeBroadphase = null;
            base.Shutdown();
        }
    }
}
