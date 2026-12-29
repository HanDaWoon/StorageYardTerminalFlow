using System.Reflection;
using Colossal.IO.AssetDatabase;
using Colossal.Localization;
using Game;
using Game.Modding;
using Game.SceneFlow;
using Game.Simulation;
using UnityEngine;


[assembly: AssemblyVersion("1.6.1.0")]

namespace StorageYardTerminalFlow
{
    public sealed class Mod : IMod
    {
        private static Settings settings;
        private Locale english;
        private Locale korean;
        private LocalizationManager localization;

        internal static int? TestLevel => null;
        // Predict a conflict within the next movement on private lanes only.
        internal static int Profile => 11;
        internal static bool Improved => Profile >= 11;
        internal static bool Enabled => Level > 0;
        internal static bool IgnoreInternalCollisions => Level == 3 &&
            (TestLevel.HasValue ? (Profile == 10 || Profile == 11) : settings?.IgnoreInternalCollisions == true);
        // 1 = original endpoints, 2 = historical zone trial, 3 = coordinated docks.
        internal static int Level => TestLevel ?? (settings?.Optimize == true ? (settings.MultiTruck ? 3 : 1) : 0);
        internal static bool Diagnostics => TestLevel.HasValue || settings?.Measure == true;
        public void OnLoad(UpdateSystem updates)
        {
            var defaults = new Settings(this);
            settings = new Settings(this);
            settings.RegisterInOptionsUI();
            localization = GameManager.instance.localizationManager;
            english = new Locale(settings, false);
            korean = new Locale(settings, true);
            localization.AddSource("en-US", english);
            localization.AddSource("ko-KR", korean);
            AssetDatabase.global.LoadSettings(nameof(StorageYardTerminalFlow), settings, defaults);

            updates.UpdateBefore<InternalPass, CarNavigationSystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateAfter<RestorePass, CarNavigationSystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateBefore<Flow, DeliveryTruckAISystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateAfter<Monitor, DeliveryTruckAISystem>(SystemUpdatePhase.GameSimulation);
            updates.UpdateBefore<YieldControl, CarMoveSystem>(SystemUpdatePhase.GameSimulation);
            Debug.Log("[StorageYardTerminalFlow] Loaded v1.6.1.");
        }

        public void OnDispose()
        {
            if (localization != null)
            {
                localization.RemoveSource("en-US", english);
                localization.RemoveSource("ko-KR", korean);
            }
            settings?.UnregisterInOptionsUI();
            settings = null;
        }
    }
}
