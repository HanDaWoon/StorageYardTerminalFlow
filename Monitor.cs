using System;
using System.IO;
using Game;
using Game.SceneFlow;
using Game.Simulation;
using Colossal.Serialization.Entities;
using UnityEngine;

namespace StorageYardTerminalFlow
{
    public sealed partial class Monitor : GameSystemBase
    {
        private readonly Survey survey = new Survey();
        private SimulationSystem simulation;
        private Flow flow;
        private bool active, fault, passMode;
        private int level;
        internal static string Folder => Path.Combine(Application.persistentDataPath, "ModsData", "StorageYardTerminalFlow");
        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            flow = World.GetOrCreateSystemManaged<Flow>();
        }
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            Stop();
            fault = false;
            base.OnGamePreload(purpose,mode);
        }
        protected override void OnDestroy() { Stop(); base.OnDestroy(); }
        private void Stop() { if (active) survey.Reset(); active = false; }
        protected override void OnUpdate()
        {
            flow.RestoreGroups();
            if (!Mod.Diagnostics || !GameManager.instance.gameMode.IsGame())
            {
                Stop();
                fault = false;
                return;
            }
            if (fault) return;
            try
            {
                if (active && (level != Mod.Level || passMode != Mod.IgnoreInternalCollisions)) Stop();
                if ((simulation.frameIndex & 15) != 0) return;
                if (!active)
                {
                    Directory.CreateDirectory(Folder);
                    active = true;
                    level = Mod.Level;
                    passMode = Mod.IgnoreInternalCollisions;
                    Debug.Log($"[StorageYardTerminalFlow.measure] start={simulation.frameIndex} selectedSpeed={simulation.selectedSpeed} level={level}");
                }
                survey.Sample(EntityManager, simulation.frameIndex, Mod.Enabled, Folder);
            }
            catch (Exception ex)
            {
                fault = true;
                Debug.LogWarning("[StorageYardTerminalFlow] Measurement stopped. " + ex);
                Stop();
            }
        }
    }
}
