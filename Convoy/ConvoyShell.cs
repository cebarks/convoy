#if NET10_0_OR_GREATER
using BepInEx;
using BepInEx.Unity.IL2CPP;
using UnityEngine;

namespace Convoy
{
    /// <summary>
    /// SPT5 entry point. BepInEx 6 IL2CPP has no BaseUnityPlugin; plugins derive from
    /// BasePlugin and attach a MonoBehaviour component (injected by Il2CppInterop) to get
    /// Unity callbacks — the same pattern BepInEx's own ConfigurationManager uses here.
    /// </summary>
    [BepInPlugin("io.cebarks.convoy", "Convoy", VersionInfo.Version)]
    public class ConvoyPlugin : BasePlugin
    {
        public override void Load()
        {
            AddComponent<ConvoyBehaviour>().Logic = new ConvoyLogic(Config);
        }
    }

    internal class ConvoyBehaviour : MonoBehaviour
    {
        // Set by the plugin right after AddComponent; Unity runs Start() on the next frame,
        // but guard every callback anyway in case one fires before the plugin wired us up.
        internal ConvoyLogic? Logic;

        private void Start() => Logic?.Awake();
        private void Update() => Logic?.Update();
        private void OnGUI() => Logic?.OnGUI();
    }
}
#else
using BepInEx;

namespace Convoy
{
    /// <summary>SPT 3.x entry point: BepInEx 5 BaseUnityPlugin forwards the Unity lifecycle.</summary>
    [BepInPlugin("io.cebarks.convoy", "Convoy", VersionInfo.Version)]
    public class ConvoyPlugin : BaseUnityPlugin
    {
        private ConvoyLogic? _logic;

        private void Awake() { _logic ??= new ConvoyLogic(Config); _logic.Awake(); }
        private void Update() => _logic?.Update();
        private void OnGUI() => _logic?.OnGUI();
    }
}
#endif
